"""随机森林回归插件。

采用 sklearn RandomForestRegressor，用自助采样 + 特征随机化降低方差，
无需精细调参即可得到稳定的基线结果；相对梯度提升更抗噪声，但外推能力弱。

预处理、切分、缩放、指标与结果登记全部由 Python/common/regression.py 统一完成，
本文件只声明估计器本身及其参数。
"""

from __future__ import annotations

from sklearn.ensemble import RandomForestRegressor

from common.regression import positive_int, run_regression


def _build_estimator(parameters: dict) -> RandomForestRegressor:
    depth = positive_int(parameters, "max_depth", 0, minimum=0)
    return RandomForestRegressor(
        random_state=42,
        n_estimators=positive_int(parameters, "n_estimators", 300, minimum=10),
        # max_depth=0 在界面上表示“不限制深度”，sklearn 用 None 表达。
        max_depth=depth or None,
        min_samples_leaf=positive_int(parameters, "min_samples_leaf", 1, minimum=1),
        n_jobs=-1,
    )


def run(context, inputs: dict, parameters: dict) -> dict:
    return run_regression(
        context=context,
        inputs=inputs,
        parameters=parameters,
        build_estimator=_build_estimator,
        model_label="随机森林回归",
        model_description="RandomForestRegressor，可用 joblib 加载",
    )
