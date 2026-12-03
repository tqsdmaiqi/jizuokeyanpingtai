"""LSTM 回归器的公共实现（PyTorch），供曲线重构类插件复用。

沿用旧平台 Legacy/PythonAlgorithms/CurveReconstructionUtil.py 的 TorchLSTMNetwork：
多层 nn.LSTM（batch_first=True）→ 取最后时间步 → Dropout → Linear(hidden, 1)。

与 common/torch_cnn.py 同理，放在 common 下而不是插件目录里，
这样 joblib 保存的模型在平台之外也能按「模块名 + 类名」重新导入。

输入约定：平台的滑窗骨架送入的是**展平后**的二维矩阵 (样本数, look_back × 特征数)，
本类在 fit/predict 内部按 look_back 还原成 (样本数, look_back, 特征数) 的三维张量。
"""

from __future__ import annotations

import numpy as np


class TorchLSTMRegressor:
    """把 LSTM 包装成 sklearn 风格的回归器（只实现 fit / predict / get_params）。"""

    def __init__(
        self,
        look_back: int = 5,
        n_features: int = 1,
        hidden_sizes: tuple[int, ...] = (64, 32),
        dropout: float = 0.2,
        epochs: int = 100,
        batch_size: int = 32,
        learning_rate: float = 0.001,
        random_state: int = 42,
        log=None,
        check_cancelled=None,
    ):
        self.look_back = int(look_back)
        self.n_features = int(n_features)
        self.hidden_sizes = tuple(int(size) for size in hidden_sizes)
        self.dropout = float(dropout)
        self.epochs = int(epochs)
        self.batch_size = int(batch_size)
        self.learning_rate = float(learning_rate)
        self.random_state = int(random_state)
        # 进度回调不参与序列化，仅用于训练时把日志与取消信号接到平台 context。
        self._log = log
        self._check_cancelled = check_cancelled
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

        class _LSTMNetwork(nn.Module):
            def __init__(self, input_size, hidden_sizes, dropout):
                super().__init__()
                layers = []
                current = input_size
                for hidden in hidden_sizes:
                    layers.append(nn.LSTM(current, hidden, batch_first=True))
                    current = hidden
                self.layers = nn.ModuleList(layers)
                self.dropout = nn.Dropout(dropout)
                self.output = nn.Linear(current, 1)

            def forward(self, x):
                for layer in self.layers:
                    x, _ = layer(x)
                # 只取最后时间步的隐状态：滑窗输出的就是「当前行」的目标值。
                return self.output(self.dropout(x[:, -1, :]))

        return _LSTMNetwork(self.n_features, self.hidden_sizes, self.dropout).to(
            self._ensure_device()
        )

    def _to_tensor(self, features):
        array = np.asarray(features, dtype=np.float32)
        if array.ndim == 2:
            # 平台送来的是展平窗口，这里还原成 (样本, 时间步, 特征) 的三维形状。
            array = array.reshape(len(array), self.look_back, self.n_features)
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
            "look_back": self.look_back,
            "n_features": self.n_features,
            "hidden_sizes": self.hidden_sizes,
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
                    f"LSTM 第 {epoch + 1}/{self.epochs} 轮，"
                    f"训练损失 {self.train_loss_history_[-1]:.6f}"
                )
            if self._check_cancelled is not None:
                self._check_cancelled()
        return self

    def predict(self, features):
        if self.module is None:
            raise RuntimeError("LSTM 模型尚未训练或加载，无法预测")
        torch = self.torch
        self.module.eval()
        with torch.no_grad():
            output = self.module(self._to_tensor(features))
        return output.cpu().numpy().reshape(-1)
