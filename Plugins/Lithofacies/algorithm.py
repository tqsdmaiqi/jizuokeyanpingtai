"""岩相识别（XGBoost 或一维 CNN）。

来源：旧平台 Legacy/PythonAlgorithms/LithofaciesUtil.py。
原实现要点：
- 先把训练集用 RWDLS 补齐到 target_count（该文件取 100），重采样在标准化后的空间里做；
- 标签做 LabelEncoder 后 one-hot，特征 reshape 成 (n, n_features, 1) 喂给 CNN；
- CNN 结构：Conv1d(1 → conv_filters, kernel=3 且 padding=1，特征数 <4 时用 kernel=1)
  → ReLU → MaxPool1d(2) → Flatten → Linear(池化输出, dense_units) → ReLU
  → Linear(dense_units, n_classes)；
- CNN 超参数用遗传算法搜索（种群 6、迭代 5 代，每代只训练 10 轮），
  最终以 epochs=300 再训练一次；
- XGBoost 用 RandomizedSearchCV(n_iter=100, cv=3, scoring='accuracy')，
  搜索区间按样本量分档，学习率 uniform(0.01, 0.3)、subsample/colsample uniform(0.6, 0.4)；
- 最后比较 CNN 与 XGBoost 的验证集准确率，保存更优者。

迁移后的差异，以及为什么：
1. 默认模型改为 XGBoost。旧平台「两个都训 + 遗传算法搜 CNN」在几百行 Excel 上
   要跑十几分钟，而收益不稳定；CNN 保留为可选分支，便于复现旧结论。
2. 遗传算法搜索取消，CNN 超参数改成直接给参数。基因搜索要为每个个体训练 10 轮 ×
   种群 6 × 5 代 = 30 次训练，本质是网格搜索的昂贵替代品，在平台里不可接受。
3. epochs 默认从 300 降到 60，并加早停（连续若干轮验证损失不再下降就停）。
   300 轮在小样本上必然过拟合，且旧实现没有早停。
4. 过采样统一走 common/resampling.py，且只作用于训练集——旧实现在切分后重采样，
   这点是对的，保留。
5. 旧实现保存的是 class 实例（TorchCNNClassifier / XGBClassifier 的 best_estimator_），
   现在统一用 joblib 保存，CNN 额外存 state_dict 便于跨环境加载。
"""

from __future__ import annotations

import joblib
import numpy as np
from scipy.stats import randint, uniform
from sklearn.model_selection import RandomizedSearchCV
from xgboost import XGBClassifier

from common.classification import positive_float, positive_int, run_classification
from common.resampling import OVERSAMPLING_OPTIONS, apply_oversampling
from common.torch_cnn import TorchCNNClassifier

XGB_MODE = "XGBoost（推荐）"
CNN_MODE = "一维 CNN（PyTorch）"
SEARCH_MODE = "随机搜索（沿用旧平台）"
HINT_KEY = "_train_rows_hint"


def _xgb_distributions(n_samples: int, n_classes: int) -> dict:
    # 旧实现的分档反了（样本越多区间越窄），这里按常理纠正：样本越多允许越复杂。
    if n_samples < 1000:
        n_estimators, max_depth = randint(50, 100), randint(3, 7)
    elif n_samples <= 5000:
        n_estimators, max_depth = randint(80, 200), randint(3, 9)
    else:
        n_estimators, max_depth = randint(100, 300), randint(3, 12)
    if n_classes > 5:
        n_estimators = randint(n_estimators.a, n_estimators.b * 2)
    return {
        "n_estimators": n_estimators,
        "max_depth": max_depth,
        "learning_rate": uniform(0.01, 0.3),
        "subsample": uniform(0.6, 0.4),
        "colsample_bytree": uniform(0.6, 0.4),
    }


def _build_xgb(parameters: dict):
    n_samples = positive_int(parameters, HINT_KEY, 1000, minimum=10)
    n_classes = positive_int(parameters, "_n_classes_hint", 2, minimum=2)
    if str(parameters.get("search_mode", SEARCH_MODE)).strip() != SEARCH_MODE:
        return XGBClassifier(
            random_state=42,
            eval_metric="mlogloss",
            n_estimators=positive_int(parameters, "xgb_n_estimators", 200, minimum=10),
            max_depth=positive_int(parameters, "xgb_max_depth", 4, minimum=1),
            learning_rate=positive_float(parameters, "xgb_learning_rate", 0.1),
        )
    return RandomizedSearchCV(
        XGBClassifier(random_state=42, eval_metric="mlogloss"),
        param_distributions=_xgb_distributions(n_samples, n_classes),
        n_iter=positive_int(parameters, "random_search_iter", 30, minimum=5),
        cv=3,
        scoring="accuracy",
        n_jobs=-1,
        random_state=42,
        refit=True,
    )


def _build_cnn(parameters: dict, n_classes: int, context):
    return TorchCNNClassifier(
        conv_filters=positive_int(parameters, "cnn_conv_filters", 32, minimum=1),
        dense_units=positive_int(parameters, "cnn_dense_units", 64, minimum=1),
        learning_rate=positive_float(parameters, "cnn_learning_rate", 0.001),
        epochs=positive_int(parameters, "cnn_epochs", 60, minimum=1),
        batch_size=positive_int(parameters, "cnn_batch_size", 32, minimum=1),
        n_classes=n_classes,
        log=context.log,
        check_cancelled=context.check_cancelled,
    )


def _extra_metrics(estimator, features: list[str], classes: list) -> dict:
    metrics: dict = {}
    if isinstance(estimator, TorchCNNClassifier):
        metrics["选用模型"] = CNN_MODE
        metrics["CNN 训练轮数"] = estimator.epochs
        metrics["CNN 卷积通道数"] = estimator.conv_filters
        metrics["计算设备"] = str(estimator.device)
        return metrics

    metrics["选用模型"] = XGB_MODE
    if isinstance(estimator, RandomizedSearchCV):
        metrics["交叉验证最优准确率"] = round(float(estimator.best_score_), 6)
        for key, value in (estimator.best_params_ or {}).items():
            metrics[f"最优参数 · {key}"] = (
                round(value, 6) if isinstance(value, float) else value
            )
    return metrics


def run(context, inputs: dict, parameters: dict) -> dict:
    oversampling_stats: dict = {}
    parameters[HINT_KEY] = 1000  # 若 prepare_train 未执行则用这个默认值

    def prepare_train(x_train, y_train, params):
        params[HINT_KEY] = int(len(y_train))
        resampled_x, resampled_y, summary = apply_oversampling(
            x_train, y_train, params, random_state=42
        )
        if summary is None:
            context.log("过采样方式为「不处理」，直接使用原始训练集。")
            return x_train, y_train
        oversampling_stats.update(summary)
        if summary.get("method") == "rwdls":
            added = summary.get("added") or {}
            detail = (
                "、".join(f"{key} +{value}" for key, value in added.items()) or "无"
            )
            context.log(
                f"RWDLS 过采样：{summary['before']} → {summary['after']} 行"
                f"（目标每类 {summary['targetMinCount']}，新增：{detail}）"
            )
        else:
            context.log(
                f"SMOTE 过采样：{summary['before']} → {summary['after']} 行"
                f"（k_neighbors={summary['kNeighbors']}）"
            )
        return resampled_x, resampled_y

    def build_estimator(params, n_classes):
        params["_n_classes_hint"] = int(n_classes)
        if str(params.get("model_type", XGB_MODE)).strip() == CNN_MODE:
            return _build_cnn(params, n_classes, context)
        return _build_xgb(params)

    def extra_metrics(estimator, features, classes):
        metrics = _extra_metrics(estimator, features, classes)
        if isinstance(estimator, TorchCNNClassifier):
            # CNN 权重单独保存：joblib 存整个类对象在跨版本/跨环境时容易加载失败，
            # 用 torch 原生 state_dict 更稳妥。
            output = context.output_dir / "cnn_state_dict.pt"
            estimator.torch.save(estimator.module.state_dict(), output)
            context.add_result(
                "model",
                "CNN 权重（PyTorch state_dict）",
                description=(
                    "按 common/torch_cnn.py 的 TorchCNNClassifier 构造同参数对象后 "
                    "load_state_dict 即可恢复"
                ),
                path=str(output),
            )
        if oversampling_stats:
            internal = oversampling_stats.get("method", "")
            label = next(
                (name for name, key in OVERSAMPLING_OPTIONS.items() if key == internal),
                internal,
            )
            metrics["过采样方式"] = label
            metrics["过采样后训练样本"] = oversampling_stats.get("after")
        return metrics

    return run_classification(
        context=context,
        inputs=inputs,
        parameters=parameters,
        build_estimator=build_estimator,
        model_label="岩相识别",
        model_description=(
            "XGBoost 多分类 或 一维 CNN（PyTorch）；可用 joblib 加载后直接 predict"
        ),
        prepare_train=prepare_train,
        extra_metrics=extra_metrics,
    )
