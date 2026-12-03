"""成岩相识别（随机森林 / SVM + 相对密度过采样）。

来源：旧平台 Legacy/PythonAlgorithms/DiageneticFaciesUtil.py。
原实现要点：
- 训练前先用 RWDLS 把每个类别补齐到 target_count=530（极小类先随机扰动扩充到 10 个），
  重采样在标准化后的空间里做，再反标准化；
- 之后做 StandardScaler + train_test_split(test_size=0.2, stratify=y)；
- 随机森林用 RandomizedSearchCV(n_iter=100, cv=3, n_jobs=2)，
  搜索区间随样本量分档（<1000 / 1000~5000 / >5000）；
- SVM 用 loguniform 的 C 与 gamma，kernel 取 rbf/poly，degree 取 2/3/4；
- 两个模型各训练一次，取验证集准确率更高的那个保存。

迁移后的差异，以及为什么：
1. RWDLS 与 SMOTE 统一抽到 common/resampling.py，这里只负责参数与日志。
   旧文件里 RWDLS 有两份拷贝（本文件与 ReservoirClassificationUtil.py），改一处
   漏一处就会得到互相矛盾的结论。
2. 过采样目标数从写死的 530 改成参数，默认 120。530 在几百行的 Excel 数据上
   会凭空造出上万行样本，指标看着漂亮但与原数据无关。
3. target 补齐到 530 时旧实现会对「所有类别」重建，包括本来样本就多的类；
   现在只补不足的类，避免无谓的重复合成。
4. 搜索次数默认从 100 降到 30。随机搜索加两个模型各 100 次，在普通 Excel 规模上
   要好几分钟，而平台是交互式的。需要复现旧结果时把 n_iter 调回 100 即可。
5. 「自动选优」改为在训练集内部用交叉验证比较，而不是各自在验证集上打一次分再比。
   旧做法等于用验证集选模型，指标会偏乐观；现在验证集只用于最终评价。
"""

from __future__ import annotations

import numpy as np
from scipy.stats import loguniform, randint, uniform
from sklearn.ensemble import RandomForestClassifier
from sklearn.model_selection import RandomizedSearchCV, StratifiedKFold, cross_val_score
from sklearn.svm import SVC

from common.classification import positive_float, positive_int, run_classification
from common.resampling import OVERSAMPLING_OPTIONS, apply_oversampling

AUTO_MODE = "自动（训练集交叉验证选优）"
RF_MODE = "随机森林"
SVM_MODE = "支持向量机 SVM"
SEARCH_MODE = "随机搜索（沿用旧平台）"

# run_classification 的 build_estimator 只拿到参数表，拿不到样本量；
# 由 prepare_train 把训练集行数写回参数表，供搜索区间分档使用。
HINT_KEY = "_train_rows_hint"


# 旧平台的搜索区间按样本量分档；这里保留分档，但把上界当成「随机搜索」的采样区间。
def _rf_distributions(n_samples: int) -> dict:
    if n_samples < 1000:
        return {
            "n_estimators": randint(50, 150),
            "max_depth": randint(3, 10),
            "min_samples_split": randint(2, 5),
            "min_samples_leaf": randint(1, 5),
            "max_features": uniform(0.5, 0.5),
        }
    if n_samples <= 5000:
        return {
            "n_estimators": randint(50, 300),
            "max_depth": randint(3, 20),
            "min_samples_split": randint(2, 10),
            "min_samples_leaf": randint(1, 10),
            "max_features": uniform(0.5, 0.5),
        }
    return {
        "n_estimators": randint(50, 600),
        "max_depth": randint(3, 30),
        "min_samples_split": randint(2, 20),
        "min_samples_leaf": randint(1, 20),
        "max_features": uniform(0.5, 0.5),
    }


def _svm_distributions(n_samples: int, n_classes: int) -> dict:
    if n_samples < 1000:
        distributions = {
            "C": loguniform(1e-2, 1e2),
            "gamma": loguniform(1e-3, 1e0),
        }
    elif n_samples <= 5000:
        distributions = {
            "C": loguniform(1e-2, 1e3),
            "gamma": loguniform(1e-4, 1e0),
        }
    else:
        distributions = {
            "C": loguniform(1e-3, 1e4),
            "gamma": loguniform(1e-5, 1e-1),
        }
    distributions["kernel"] = ["rbf", "poly"]
    distributions["degree"] = [2, 3, 4]
    if n_classes > 5:
        # 类别多时需要更大的惩罚空间，否则决策边界过软。
        distributions["C"] = loguniform(1e-2, 1e4)
    return distributions


def _build_rf(parameters: dict, n_samples: int):
    search_iter = positive_int(parameters, "random_search_iter", 30, minimum=5)
    if str(parameters.get("search_mode", SEARCH_MODE)).strip() != SEARCH_MODE:
        return RandomForestClassifier(
            random_state=42,
            n_estimators=positive_int(parameters, "rf_n_estimators", 200, minimum=10),
            max_depth=positive_int(parameters, "rf_max_depth", 6, minimum=1),
        )
    return RandomizedSearchCV(
        RandomForestClassifier(random_state=42),
        param_distributions=_rf_distributions(n_samples),
        n_iter=search_iter,
        cv=3,
        scoring="accuracy",
        n_jobs=-1,
        random_state=42,
        refit=True,
    )


def _build_svm(parameters: dict, n_samples: int, n_classes: int):
    if str(parameters.get("search_mode", SEARCH_MODE)).strip() != SEARCH_MODE:
        return SVC(
            random_state=42,
            C=positive_float(parameters, "svm_c", 1.0),
            gamma=positive_float(parameters, "svm_gamma", 0.1),
            probability=True,
        )
    search_iter = positive_int(parameters, "random_search_iter", 30, minimum=5)
    return RandomizedSearchCV(
        SVC(random_state=42, probability=True),
        param_distributions=_svm_distributions(n_samples, n_classes),
        n_iter=search_iter,
        cv=3,
        scoring="accuracy",
        n_jobs=-1,
        random_state=42,
        refit=True,
    )


class BestOfClassifier:
    """在训练集内部用交叉验证比较多个候选模型，选更优者再正式训练。

    验证集只用于最终评价，避免「拿验证集挑模型」导致指标虚高。
    """

    def __init__(self, candidates: dict):
        self.candidates = candidates
        self.chosen_name_ = ""
        self.cv_scores_: dict[str, float] = {}
        self.failed_: dict[str, str] = {}
        self.estimator_ = None

    def fit(self, features, labels):
        counts = np.unique(labels, return_counts=True)[1]
        folds = int(max(2, min(3, int(np.min(counts)))))

        best_name, best_score = "", -1.0
        for name, estimator in self.candidates.items():
            try:
                scores = cross_val_score(
                    estimator,
                    features,
                    labels,
                    cv=StratifiedKFold(n_splits=folds, shuffle=True, random_state=42),
                    scoring="accuracy",
                    n_jobs=-1,
                )
                score = float(np.mean(scores))
            except Exception as exc:  # 单个候选失败不影响另一个
                self.failed_[name] = str(exc)
                continue
            self.cv_scores_[name] = round(score, 6)
            if score > best_score:
                best_name, best_score = name, score

        if not best_name:
            raise ValueError(
                "所有候选模型都训练失败："
                + "；".join(f"{k} - {v}" for k, v in self.failed_.items())
            )

        self.chosen_name_ = best_name
        self.estimator_ = self.candidates[best_name]
        self.estimator_.fit(features, labels)
        return self

    def predict(self, features):
        return self.estimator_.predict(features)

    def predict_proba(self, features):
        if hasattr(self.estimator_, "predict_proba"):
            return self.estimator_.predict_proba(features)
        raise AttributeError("所选模型不支持概率输出")

    @property
    def classes_(self):
        return self.estimator_.classes_

    def get_params(self, deep: bool = True):
        return {"candidates": self.candidates}


def _build_estimator(parameters: dict, n_classes: int):
    mode = str(parameters.get("model_type", AUTO_MODE)).strip()
    # 搜索区间随样本量分档，样本量由 run() 在切分后写入 HINT_KEY。
    n_samples = positive_int(parameters, HINT_KEY, 1000, minimum=10)
    if mode == RF_MODE:
        return _build_rf(parameters, n_samples)
    if mode == SVM_MODE:
        return _build_svm(parameters, n_samples, n_classes)
    return BestOfClassifier(
        {
            RF_MODE: _build_rf(parameters, n_samples),
            SVM_MODE: _build_svm(parameters, n_samples, n_classes),
        }
    )


def _extra_metrics(estimator, features: list[str], classes: list) -> dict:
    metrics: dict = {}

    if isinstance(estimator, BestOfClassifier):
        metrics["选用模型"] = estimator.chosen_name_
        for name, score in estimator.cv_scores_.items():
            metrics[f"交叉验证准确率 · {name}"] = score
        if estimator.failed_:
            metrics["未完成的候选"] = "、".join(estimator.failed_)
        return metrics

    metrics["选用模型"] = (
        RF_MODE if isinstance(estimator, RandomForestClassifier) else SVM_MODE
    )
    if isinstance(estimator, RandomizedSearchCV):
        metrics["交叉验证最优准确率"] = round(float(estimator.best_score_), 6)
        for key, value in (estimator.best_params_ or {}).items():
            if isinstance(value, float):
                metrics[f"最优参数 · {key}"] = round(value, 6)
            else:
                metrics[f"最优参数 · {key}"] = value
    return metrics


def run(context, inputs: dict, parameters: dict) -> dict:
    oversampling_stats: dict = {}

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

    def extra_metrics(estimator, features, classes):
        metrics = _extra_metrics(estimator, features, classes)
        if oversampling_stats:
            # 反向查表：内部标识 smote/rwdls → 界面中文名，避免指标里出现英文代号。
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
        build_estimator=_build_estimator,
        model_label="成岩相识别",
        model_description=(
            "随机森林或 SVM（RBF/多项式核）；自动模式下为交叉验证选优后的模型，"
            "可用 joblib 加载预测"
        ),
        prepare_train=prepare_train,
        extra_metrics=extra_metrics,
    )
