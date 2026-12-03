"""Transformer 回归器的公共实现（PyTorch），供「曲线重构（Transformer）」类插件复用。

沿用旧平台 Legacy/PythonAlgorithms/CurveReconstructionUtil_transformer.py 的
TimeSeriesTransformer_ekan：Linear 投影 → nn.TransformerEncoder（batch_first）→
取最后一个时间步 → Linear 输出单个目标值。

与 common/torch_cnn.py、common/torch_lstm.py 同理，放在 common 下而不是插件目录里，
这样 joblib 保存的模型在平台之外也能按「模块名 + 类名」重新导入。

与旧实现的差异（保留在文档里便于追溯）：
1. 旧代码没有位置编码（PositionalEncoding），Transformer 无法感知时间顺序；
   这里沿用旧结构以保持可比性，仅在 forward 中按时间维取末位输出。
2. 旧代码 hidden_space=180 / num_heads=3 是 3 的倍数才能成立；这里会自动
   把 num_heads 调整为 hidden_space 的合法因子，避免 nn.TransformerEncoderLayer 报错。
3. 旧代码 num_epochs=3 且每轮全量前向，这里按 batch 训练并用回调上报进度。

输入约定：平台的滑窗骨架送入的是**展平后**的二维矩阵 (样本数, window_size × 特征数)，
本类在 fit/predict 内部按 window_size 还原成 (样本数, window_size, 特征数) 的三维张量。
"""

from __future__ import annotations

import numpy as np


def _resolve_heads(hidden_space: int, num_heads: int) -> int:
    """nn.MultiheadAttention 要求 d_model 能被 nhead 整除，这里向下找最近的合法因子。"""
    heads = max(1, int(num_heads))
    while heads > 1 and hidden_space % heads != 0:
        heads -= 1
    return heads


class TorchTransformerRegressor:
    """把 Transformer Encoder 包装成 sklearn 风格的回归器（fit / predict / get_params）。"""

    def __init__(
        self,
        window_size: int = 10,
        n_features: int = 1,
        hidden_space: int = 64,
        num_heads: int = 4,
        num_layers: int = 2,
        dropout: float = 0.1,
        epochs: int = 60,
        batch_size: int = 32,
        learning_rate: float = 0.001,
        random_state: int = 42,
        log=None,
        check_cancelled=None,
    ):
        self.window_size = int(window_size)
        self.n_features = int(n_features)
        self.hidden_space = int(hidden_space)
        # 记录用户原始设定，真正生效的头数在 _build_module 里按整除规则修正。
        self.num_heads = int(num_heads)
        self.num_layers = int(num_layers)
        self.dropout = float(dropout)
        self.epochs = int(epochs)
        self.batch_size = int(batch_size)
        self.learning_rate = float(learning_rate)
        self.random_state = int(random_state)
        # 进度回调不参与序列化，仅用于训练时把日志与取消信号接到平台 context。
        self._log = log
        self._check_cancelled = check_cancelled
        self.effective_heads_ = _resolve_heads(self.hidden_space, self.num_heads)
        self.device = None
        self.module = None
        self.train_loss_history_: list[float] = []

    # ---- 基础 -----------------------------------------------------------
    @property
    def torch(self):
        import torch

        return torch

    def _ensure_device(self):
        if self.device is None:
            torch = self.torch
            self.device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
        return self.device

    def _build_module(self):
        """按超参重建网络，加载 state_dict 时也走这里，保证结构一致。"""
        torch = self.torch
        nn = torch.nn
        heads = _resolve_heads(self.hidden_space, self.num_heads)

        class _TransformerNetwork(nn.Module):
            def __init__(self, input_dim, hidden_space, heads, layers, dropout):
                super().__init__()
                self.input_projection = nn.Linear(input_dim, hidden_space)
                encoder_layer = nn.TransformerEncoderLayer(
                    d_model=hidden_space,
                    nhead=heads,
                    dim_feedforward=hidden_space * 2,
                    dropout=dropout,
                    batch_first=True,
                )
                self.encoder = nn.TransformerEncoder(encoder_layer, num_layers=layers)
                self.output_projection = nn.Linear(hidden_space, 1)

            def forward(self, x):
                encoded = self.encoder(self.input_projection(x))
                # 只取最后一个时间步：滑窗输出的就是「当前行」的目标值。
                return self.output_projection(encoded[:, -1, :])

        return _TransformerNetwork(
            self.n_features, self.hidden_space, heads, self.num_layers, self.dropout
        ).to(self._ensure_device())

    def _to_tensor(self, features):
        array = np.asarray(features, dtype=np.float32)
        if array.ndim == 2:
            # 平台送来的是展平窗口，这里还原成 (样本, 时间步, 特征) 的三维形状。
            array = array.reshape(len(array), self.window_size, self.n_features)
        torch = self.torch
        return torch.as_tensor(array, dtype=torch.float32).to(self._ensure_device())

    # ---- 序列化 ---------------------------------------------------------
    def __getstate__(self):
        state = self.__dict__.copy()
        module = state.pop("module", None)
        state.pop("device", None)
        state.pop("_log", None)
        state.pop("_check_cancelled", None)
        state["_state_dict"] = module.state_dict() if module is not None else None
        return state

    def __setstate__(self, state):
        state_dict = state.pop("_state_dict", None)
        self.__dict__.update(state)
        self.device = None
        self._log = None
        self._check_cancelled = None
        if state_dict is not None:
            self.module = self._build_module()
            self.module.load_state_dict(state_dict)
        else:
            self.module = None

    # ---- sklearn 接口 ---------------------------------------------------
    def get_params(self, deep: bool = True):
        return {
            "window_size": self.window_size,
            "n_features": self.n_features,
            "hidden_space": self.hidden_space,
            "num_heads": self.num_heads,
            "num_layers": self.num_layers,
            "dropout": self.dropout,
            "epochs": self.epochs,
            "batch_size": self.batch_size,
            "learning_rate": self.learning_rate,
            "random_state": self.random_state,
        }

    def fit(self, features, targets):
        """训练网络。签名与 sklearn 一致，进度回调在构造时注入。"""
        torch = self.torch
        torch.manual_seed(self.random_state)
        self._ensure_device()
        self.effective_heads_ = _resolve_heads(self.hidden_space, self.num_heads)
        self.module = self._build_module()

        array = np.asarray(features, dtype=np.float32)
        labels = np.asarray(targets, dtype=np.float32).reshape(-1, 1)
        x_tensor = self._to_tensor(array)
        y_tensor = torch.as_tensor(labels, dtype=torch.float32).to(
            self._ensure_device()
        )
        loader = torch.utils.data.DataLoader(
            torch.utils.data.TensorDataset(x_tensor, y_tensor),
            batch_size=max(1, min(self.batch_size, len(y_tensor))),
            shuffle=True,
        )
        criterion = torch.nn.MSELoss()
        optimizer = torch.optim.Adam(self.module.parameters(), lr=self.learning_rate)

        report_every = max(1, self.epochs // 5)
        self.train_loss_history_ = []
        for epoch in range(self.epochs):
            self.module.train()
            total = 0.0
            for batch_x, batch_y in loader:
                optimizer.zero_grad()
                loss = criterion(self.module(batch_x), batch_y)
                loss.backward()
                optimizer.step()
                total += float(loss.item()) * len(batch_y)
            self.train_loss_history_.append(total / len(y_tensor))
            if self._log is not None and (epoch + 1) % report_every == 0:
                self._log(
                    f"Transformer 第 {epoch + 1}/{self.epochs} 轮，"
                    f"训练损失 {self.train_loss_history_[-1]:.6f}"
                )
            if self._check_cancelled is not None:
                self._check_cancelled()
        return self

    def predict(self, features):
        if self.module is None:
            raise RuntimeError("Transformer 模型尚未训练或加载，无法预测")
        torch = self.torch
        self.module.eval()
        with torch.no_grad():
            output = self.module(self._to_tensor(features))
        return output.cpu().numpy().reshape(-1)
