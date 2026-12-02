"""支持向量回归（SVR）插件。

RBF 核 SVR 通过 epsilon 不敏感带忽略小残差，用 C 控制惩罚强度，
在样本量小、特征维数中等的非线性回归任务上表现稳定。

关于目标值缩放：SVR 的 epsilon 与 C 都对标签量级敏感。砂体厚度这类目标
量级在几十到几百之间，若直接拟合，等价于把不敏感带缩得极小，模型几乎输出常数。
因此这里在插件内部对标签做一次 MinMax 缩放，预测时反变换回原量纲，
对使用者完全透明，也不影响平台的统一指标口径。

预处理、切分、特征缩放、指标与结果登记全部由 Python/common/regression.py
统一完成，本文件只声明估计器本身及其参数。
"""

from __future__ import annotations

import numpy as np
from sklearn.preprocessing import MinMaxScaler
from sklearn.svm import SVR

from common.regression import positive_float, run_regression


class _ScaledTargetSVR:
    """在内部对标签做 MinMax 缩放的 SVR 包装器。

    对外保持 sklearn 估计器的 fit / predict 契约，
    因此平台层不需要为任何插件写特例分支。
    """

    def __init__(self, C: float, gamma: float, epsilon: float) -> None:
        self._C = C
        self._gamma = gamma
        self._epsilon = epsilon
        self._target_scaler = MinMaxScaler()
        self._model = SVR(kernel="rbf", C=C, gamma=gamma, epsilon=epsilon)

    def fit(self, x, y):  # noqa: ANN001 - 与 sklearn 签名保持一致
        y_scaled = self._target_scaler.fit_transform(
            np.asarray(y, dtype=float).reshape(-1, 1)
        )
        self._model.fit(x, y_scaled.ravel())
        return self

    def predict(self, x):  # noqa: ANN001
        scaled = self._model.predict(x).reshape(-1, 1)
        return self._target_scaler.inverse_transform(scaled).ravel()


def _build_estimator(parameters: dict) -> _ScaledTargetSVR:
    return _ScaledTargetSVR(
        C=positive_float(parameters, "C", 10.0),
        gamma=positive_float(parameters, "gamma", 0.1),
        epsilon=float(parameters.get("epsilon", 0.05)),
    )


def run(context, inputs: dict, parameters: dict) -> dict:
    return run_regression(
        context=context,
        inputs=inputs,
        parameters=parameters,
        build_estimator=_build_estimator,
        model_label="SVR",
        model_description="SVR（RBF 核，内部对标签做 MinMax 缩放），可用 joblib 加载",
    )
