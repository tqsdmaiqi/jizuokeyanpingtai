"""储层砂体厚度预测插件（梯度提升树）。

计算口径沿用旧项目 Algorithm/model/ReservoirSandThicknessUtil.py：
- 前 train_ratio 行训练，后段验证；
- MinMaxScaler 只在训练集 fit；
- GradientBoostingRegressor(random_state=42, n_estimators=200, learning_rate=0.01, max_depth=2)；
- MAPE = 验证集 MAE / 验证集标签均值（旧工具命名，并非百分比误差）。

读表、字段校验、预处理、切分、缩放与结果登记都由 Python/common/regression.py
统一完成，本文件只声明本算法自己的估计器与数学口径。
"""

from __future__ import annotations

from sklearn.ensemble import GradientBoostingRegressor

from common.regression import positive_float, positive_int, run_regression


def _build_estimator(parameters: dict) -> GradientBoostingRegressor:
    return GradientBoostingRegressor(
        random_state=42,
        n_estimators=positive_int(parameters, "n_estimators", 200, minimum=10),
        learning_rate=positive_float(parameters, "learning_rate", 0.01),
        max_depth=positive_int(parameters, "max_depth", 2, minimum=1),
    )


def run(context, inputs: dict, parameters: dict) -> dict:
    return run_regression(
        context=context,
        inputs=inputs,
        parameters=parameters,
        build_estimator=_build_estimator,
        model_label="梯度提升树",
        model_description="GradientBoostingRegressor，可用 joblib 加载",
    )
