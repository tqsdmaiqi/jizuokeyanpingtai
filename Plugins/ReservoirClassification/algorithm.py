"""储层分类（多分类）。

来源：旧平台 Legacy/PythonAlgorithms/ReservoirClassificationUtil.py。
原实现要点：
- 特征取「第 1 列之后、最后一列之前」的所有列，最后一列作为标签；
- 缺失值用列均值填充（fillna(mean)）；
- train_test_split(test_size=0.2, random_state=42, stratify=y) 分层切分；
- StandardScaler 只在训练集 fit；
- GradientBoostingClassifier(random_state=42) +
  GridSearchCV(param_grid={'n_estimators':[50,100,200],
                           'learning_rate':[0.01,0.1,0.2],
                           'max_depth':[3,5,7]},
               cv=5, scoring='accuracy', n_jobs=-1)；
- 报告训练/测试准确率 + classification_report(digits=4)；
- 预测结果表 = 原始特征 + 真实标签 + 预测标签 + 是否正确(0/1)；
- 保存 scaler 与 best_model。

迁移后的差异，以及为什么：
1. 特征/标签不再靠列位置推断，改由用户在界面上明确选择。位置推断在列顺序
   变化时会静默出错，而且无法表达「不是最后一列」的情况。
2. 评价补齐了混淆矩阵与逐类别指标：旧实现只打印 classification_report，
   表格里没有结构化数据，无法与其它插件横向对比。
3. 切分默认比例改为 0.8（对应旧的 test_size=0.2），并强制分层——
   与旧实现一致，因为分类任务缺类别会让指标失真。
4. 网格搜索做成开关，原因同 ReservoirProperties：32→27 组 × 5 折在小样本上很慢，
   而平台的最小样本门槛只有 10 行。这里把 cv 降到 3 以适配小样本。
"""

from __future__ import annotations

from sklearn.ensemble import GradientBoostingClassifier
from sklearn.model_selection import GridSearchCV

from common.classification import positive_float, positive_int, run_classification

SEARCH_MODE = "网格搜索（沿用旧平台）"

# 旧平台的搜索网格，未做改动，保证结果可与历史结论对照。
SEARCH_GRID = {
    "n_estimators": [50, 100, 200],
    "learning_rate": [0.01, 0.1, 0.2],
    "max_depth": [3, 5, 7],
}


def _build_estimator(parameters: dict, n_classes: int):
    base = dict(random_state=42)
    mode = str(parameters.get("search_mode", SEARCH_MODE)).strip()
    if mode != SEARCH_MODE:
        return GradientBoostingClassifier(
            random_state=42,
            n_estimators=positive_int(parameters, "n_estimators", 100, minimum=10),
            learning_rate=positive_float(parameters, "learning_rate", 0.1),
            max_depth=positive_int(parameters, "max_depth", 3, minimum=1),
        )

    # cv=3：平台允许 10 行数据，5 折时每折仅 2 行且可能缺类别，分层会直接报错。
    return GridSearchCV(
        GradientBoostingClassifier(**base),
        param_grid=SEARCH_GRID,
        scoring="accuracy",
        cv=3,
        n_jobs=-1,
        refit=True,
    )


def _extra_metrics(estimator, features: list[str], classes: list) -> dict:
    best = getattr(estimator, "best_params_", None)
    if not best:
        return {}
    return {
        "最优树数量": int(best.get("n_estimators", 0)),
        "最优学习率": float(best.get("learning_rate", 0.0)),
        "最优最大深度": int(best.get("max_depth", 0)),
        "交叉验证最优准确率": round(float(estimator.best_score_), 6),
    }


def run(context, inputs: dict, parameters: dict) -> dict:
    return run_classification(
        context=context,
        inputs=inputs,
        parameters=parameters,
        build_estimator=_build_estimator,
        model_label="储层分类（GBDT）",
        model_description=(
            "GradientBoostingClassifier + StandardScaler；"
            "网格搜索模式下已 refit 最优参数，可用 joblib 加载预测"
        ),
        extra_metrics=_extra_metrics,
    )
