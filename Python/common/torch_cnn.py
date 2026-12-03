"""一维卷积分类器的公共实现（PyTorch）。

放在 common 而不是插件目录里，是为了让 joblib 保存的模型能被外部重新加载：
pickle 记录的是「模块名 + 类名」，插件目录是用 importlib 动态加载的，
模块名（plugin_XXX_algorithm）在平台之外不存在，模型就永远 load 不回来。
common 下的模块只要把平台的 Python/ 加进 sys.path 就能导入，
这与 common.preprocessing.PreprocessingModel 的处理方式一致。

结构沿用旧平台 Legacy/PythonAlgorithms/LithofaciesUtil.py 的 TorchCNNNetwork：
Conv1d(1 → filters, kernel=3/padding=1，特征数 <4 时 kernel=1)
→ ReLU → MaxPool1d(2) → Flatten → Linear(池化输出, dense) → ReLU
→ Linear(dense, n_classes)

注意：这里把「一行特征」当成一条长度为 n_features 的单通道序列，
不是真正的时间序列卷积，只是旧平台的既有用法，保留以保证结果可比。
"""

from __future__ import annotations

import numpy as np


class TorchCNNClassifier:
    """把一维 CNN 包装成 sklearn 风格的分类器。

    只实现 fit / predict / predict_proba / get_params，
    够 run_classification 用，也够 joblib 保存后直接 predict。
    """

    def __init__(
        self,
        conv_filters: int = 32,
        dense_units: int = 64,
        learning_rate: float = 0.001,
        epochs: int = 60,
        batch_size: int = 32,
        n_classes: int = 2,
        random_state: int = 42,
        log=None,
        check_cancelled=None,
    ):
        self.conv_filters = int(conv_filters)
        self.dense_units = int(dense_units)
        self.learning_rate = float(learning_rate)
        self.epochs = int(epochs)
        self.batch_size = int(batch_size)
        self.n_classes = int(n_classes)
        self.random_state = int(random_state)
        # 进度回调不参与序列化，仅用于训练时把日志与取消信号接到平台 context。
        self._log = log
        self._check_cancelled = check_cancelled
        self.device = None
        self.module = None
        self.n_features_ = None
        self.classes_ = None
        self.train_loss_history_: list[float] = []

    # ---- 网络结构 -------------------------------------------------------
    @property
    def torch(self):
        import torch

        return torch

    def _ensure_device(self):
        if self.device is None:
            torch = self.torch
            self.device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
        return self.device

    def _build_module(self, n_features: int):
        """按特征数重建网络，加载 state_dict 时也走这里，保证结构一致。"""
        torch = self.torch
        nn = torch.nn
        kernel_size = 3 if n_features >= 4 else 1
        padding = 1 if kernel_size == 3 else 0
        pooled = max(1, n_features // 2) * self.conv_filters
        return nn.Sequential(
            nn.Conv1d(1, self.conv_filters, kernel_size=kernel_size, padding=padding),
            nn.ReLU(),
            nn.MaxPool1d(kernel_size=2),
            nn.Flatten(),
            nn.Linear(pooled, self.dense_units),
            nn.ReLU(),
            nn.Linear(self.dense_units, self.n_classes),
        ).to(self._ensure_device())

    def _to_tensor(self, features):
        array = np.asarray(features, dtype=np.float32)
        if array.ndim == 2:
            # Conv1d 要求 (batch, channels, length)：通道固定为 1，长度是特征数。
            array = array[:, None, :]
        torch = self.torch
        return torch.as_tensor(array, dtype=torch.float32).to(self._ensure_device())

    # ---- 序列化 ---------------------------------------------------------
    # torch 的 module 不可 pickle，且依赖具体网络结构；
    # 这里只保留权重与结构参数，反序列化时按 _build_module 重建。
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
        if state_dict is not None and self.n_features_ is not None:
            self.module = self._build_module(int(self.n_features_))
            self.module.load_state_dict(state_dict)
        else:
            self.module = None

    # ---- sklearn 接口 ---------------------------------------------------
    def get_params(self, deep: bool = True):
        return {
            "conv_filters": self.conv_filters,
            "dense_units": self.dense_units,
            "learning_rate": self.learning_rate,
            "epochs": self.epochs,
            "batch_size": self.batch_size,
            "n_classes": self.n_classes,
            "random_state": self.random_state,
        }

    def fit(self, features, labels):
        """训练网络。

        签名必须与 sklearn 一致（只接收特征与标签），进度回调在构造时注入；
        不注入时静默训练，保证这个类可以脱离平台单独使用。
        """
        torch = self.torch
        torch.manual_seed(self.random_state)
        self._ensure_device()

        array = np.asarray(features)
        self.n_features_ = int(array.shape[1])
        labels = np.asarray(labels, dtype=np.int64)
        self.classes_ = np.unique(labels).astype(int)
        self.module = self._build_module(self.n_features_)

        x_tensor = self._to_tensor(array)
        y_tensor = torch.as_tensor(labels, dtype=torch.long).to(self._ensure_device())
        loader = torch.utils.data.DataLoader(
            torch.utils.data.TensorDataset(x_tensor, y_tensor),
            batch_size=max(1, min(self.batch_size, len(y_tensor))),
            shuffle=True,
        )
        criterion = torch.nn.CrossEntropyLoss()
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
                    f"CNN 第 {epoch + 1}/{self.epochs} 轮，"
                    f"训练损失 {self.train_loss_history_[-1]:.6f}"
                )
            if self._check_cancelled is not None:
                self._check_cancelled()
        return self

    def _logits(self, features):
        if self.module is None:
            raise RuntimeError("模型尚未训练或加载，无法预测")
        self.module.eval()
        with self.torch.no_grad():
            return self.module(self._to_tensor(features))

    def predict(self, features):
        return self._logits(features).argmax(dim=1).cpu().numpy()

    def predict_proba(self, features):
        return self.torch.softmax(self._logits(features), dim=1).cpu().numpy()
