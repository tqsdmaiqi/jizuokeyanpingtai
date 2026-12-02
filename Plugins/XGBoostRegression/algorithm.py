"""XGBoost 回归插件。

XGBoost 在损失函数上加了二阶导与显式正则项（reg_lambda），
并用行/列采样抑制小样本过拟合，因此在小样本表格回归上通常优于普通梯度提升。

预处理、切分、缩放、指标与结果登记全部由 Python/common/regression.py 统一完成，
本文件只声明估计器本身及其参数。
"""

from __future__ import annotations

from xgboost import XGBRegressor

from common.regression import positive_float, positive_int, run_regression


def _build_estimator(parameters: dict) -> XGBRegressor:
    return XGBRegressor(
        random_state=42,
        n_estimators=positive_int(parameters, "n_estimators", 300, minimum=10),
        learning_rate=positive_float(parameters, "learning_rate", 0.05),
        max_depth=positive_int(parameters, "max_depth", 3, minimum=1),
        subsample=positive_float(parameters, "subsample", 0.8),
        colsample_bytree=positive_float(parameters, "colsample_bytree", 0.8),
        reg_lambda=float(parameters.get("reg_lambda", 1.0)),
        objective="reg:squarederror",
        n_jobs=-1,
        tree_method="hist",
    )


def run(context, inputs: dict, parameters: dict) -> dict:
    return run_regression(
        context=context,
        inputs=inputs,
        parameters=parameters,
        build_estimator=_build_estimator,
        model_label="XGBoost 回归",
        model_description="XGBRegressor，可用 joblib 加载",
    )
