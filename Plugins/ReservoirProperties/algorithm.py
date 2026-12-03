"""储层物性预测（回归）。

来源：旧平台 Legacy/PythonAlgorithms/ReservoirPropertiesUtil.py。
原实现：MinMaxScaler 归一化 + GradientBoostingRegressor(max_features='sqrt')，
配合 GridSearchCV(scoring='r2', cv=5) 在下列网格上搜参——
    n_estimators    : [200, 400]      （旧代码注释里还有 [200,400,600,800]）
    learning_rate   : [0.01, 0.03]    （注释里还有 [0.01,0.03,0.05,0.1]）
    max_depth       : [2, 3]          （注释里还有 [2,3,4]）
    subsample       : [0.6, 0.8]
    min_samples_leaf: [3, 5]
评价指标：旧工具称之为 MAPE，实际实现是「验证集 MAE ÷ 验证集标签均值」，
平台沿用这个口径并在指标名上标注「旧口径」，避免与经典 MAPE 混淆。

迁移到插件层后的三点调整，以及为什么：
1. 网格搜索在数据量较大时非常慢（2×2×2×2×2 = 32 组 × 5 折 = 160 次训练）。
   因此做成「超参数策略」开关：默认保留旧平台的网格搜索口径以保证结果可比，
   需要快速跑通或数据量很大时可切到手动参数。
2. 平台在 common/regression.py 里统一切分、缩放、指标与产物命名，
   网格搜索只是 estimator 的构造方式，因此这里的数学全部集中在 _build_estimator。
3. 搜索用到的折数、随机种子固定，保证同一份数据重复运行结果一致。
"""

from __future__ import annotations

from sklearn.ensemble import GradientBoostingRegressor
from sklearn.model_selection import GridSearchCV

from common.regression import positive_float, positive_int, run_regression

# 沿用旧平台的搜索网格；改进方向见文件头注释。
SEARCH_GRID = {
    "n_estimators": [200, 400],
    "learning_rate": [0.01, 0.03],
    "max_depth": [2, 3],
    "subsample": [0.6, 0.8],
    "min_samples_leaf": [3, 5],
}

SEARCH_MODE = "网格搜索（沿用旧平台）"


def _build_estimator(parameters: dict):
    """返回待训练的估计器；网格搜索模式返回 GridSearchCV 包装。"""
    manual = {
        "random_state": 42,
        "max_features": "sqrt",
        "n_estimators": positive_int(parameters, "n_estimators", 400, minimum=10),
        "learning_rate": positive_float(parameters, "learning_rate", 0.03),
        "max_depth": positive_int(parameters, "max_depth", 3, minimum=1),
        "subsample": positive_float(parameters, "subsample", 0.8),
        "min_samples_leaf": positive_int(parameters, "min_samples_leaf", 5, minimum=1),
    }
    mode = str(parameters.get("search_mode", SEARCH_MODE)).strip()
    if mode != SEARCH_MODE:
        return GradientBoostingRegressor(**manual)

    # cv=3 而不是旧平台的 5：平台的最小样本门槛只有 10 行，
    # 5 折时每折仅 2 行，拟合会直接失败；3 折是能在小样本下稳定跑通的下限。
    # 样本充足时的影响有限，因为这份网格本身就只有一个数量级的跨度。
    return GridSearchCV(
        GradientBoostingRegressor(random_state=42, max_features="sqrt"),
        param_grid=SEARCH_GRID,
        scoring="r2",
        cv=3,
        n_jobs=-1,
        refit=True,
    )


def _extra_metrics(estimator, features: list[str]) -> dict:
    """补充网格搜索命中的最优参数，便于复核与写报告。"""
    best = getattr(estimator, "best_params_", None)
    if not best:
        return {}
    return {
        "最优树数量": int(best.get("n_estimators", 0)),
        "最优学习率": float(best.get("learning_rate", 0.0)),
        "最优最大深度": int(best.get("max_depth", 0)),
        "最优子采样比例": float(best.get("subsample", 0.0)),
        "最优叶节点最小样本数": int(best.get("min_samples_leaf", 0)),
        "交叉验证最优 R²": round(float(estimator.best_score_), 6),
    }


def run(context, inputs: dict, parameters: dict) -> dict:
    return run_regression(
        context=context,
        inputs=inputs,
        parameters=parameters,
        build_estimator=_build_estimator,
        model_label="储层物性预测（GBRT）",
        model_description=(
            "GradientBoostingRegressor + MinMaxScaler；"
            "网格搜索模式下已 refit 最优参数，可用 joblib 直接加载预测"
        ),
        extra_metrics=_extra_metrics,
    )
