"""分类类插件的公共执行骨架。

为什么要有这一层：
- 岩相识别、成岩相识别、储层分类这三个旧算法的数学模型不同，
  但「读表 → 字段校验 → 缺失值处理 → 标签编码 → 分层切分 → 缩放 → 训练 →
  验证 → 全量预测 → 结果登记」的口径必须完全一致，
  否则同一个「分类识别」功能下，不同算法的指标含义会互相打架。
- 因此把非数学的部分收在这里，插件 algorithm.py 只给出自己的分类器。

与回归骨架（common/regression.py）的差异，以及为什么不同：
1. 目标列是**类别**而不是连续值，因此先做标签编码（字符串 → 整数），
   预测完成后再反解回原始标签，界面看到的永远是原始类别名。
2. 切分必须**分层**：分类任务的训练集一旦缺少某个类别，模型永远预测不出它，
   指标会失真。分层失败（样本太少）时才回退到顺序切分，并在报告里写明。
3. 额外输出混淆矩阵与逐类别精确率/召回率/F1，
   因为多分类任务只看 accuracy 会被多数类掩盖。

契约：
- 不修改传入的原始数据表，也不修改磁盘上的原始文件。
- 预处理一律走 common.preprocessing，策略由参数或 plugin.json 声明。
- 结果统一登记 metric / table / model / file 结果项，界面按 type 通用渲染。
"""

from __future__ import annotations

import importlib.util
import json
from pathlib import Path
from typing import Callable

import joblib
import numpy as np
import pandas as pd
from sklearn.metrics import (
    accuracy_score,
    confusion_matrix,
    f1_score,
    precision_recall_fscore_support,
)
from sklearn.model_selection import train_test_split
from sklearn.preprocessing import LabelEncoder, MinMaxScaler, StandardScaler

from common.preprocessing import PreprocessingError, fit_transform

# 少于这个行数就无法切分出可靠的训练/验证集（与回归骨架口径一致）。
MIN_ROWS = 10
# 至少要有两个类别，否则不是分类问题。
MIN_CLASSES = 2

# 界面中文缩放方式 → sklearn 缩放器。
SCALER_OPTIONS = {
    "标准化（StandardScaler）": "standard",
    "归一化（MinMaxScaler）": "minmax",
    "不缩放": "none",
}


def read_table(path: Path) -> pd.DataFrame:
    """读取 CSV / Excel，不做任何清洗。"""
    suffix = path.suffix.lower()
    if suffix == ".csv":
        return pd.read_csv(path)
    if suffix == ".xls":
        # 旧版 .xls 依赖 xlrd，环境里通常只装了 openpyxl；提前给出可操作的提示。
        if importlib.util.find_spec("xlrd") is None:
            raise ValueError(
                "读取 .xls 需要 xlrd（当前环境未安装）。请在 Excel 里另存为 .xlsx 或 .csv 后重试。"
            )
        return pd.read_excel(path)
    if suffix == ".xlsx":
        return pd.read_excel(path)
    raise ValueError(f"不支持的数据格式：{suffix}")


def resolve_fields(inputs: dict) -> tuple[Path, str, list[str]]:
    """校验并取出 数据路径 / 目标列 / 特征列。"""
    data_input = (inputs or {}).get("data") or {}
    path_text = str(data_input.get("path") or "").strip()
    if not path_text:
        raise ValueError("缺少输入数据文件")
    path = Path(path_text)
    if not path.is_file():
        raise FileNotFoundError(f"数据文件不存在：{path}")

    fields = data_input.get("fields") or {}
    target = str(fields.get("target") or "").strip()
    features = [
        str(item).strip()
        for item in (fields.get("features") or [])
        if str(item).strip()
    ]
    if not target:
        raise ValueError("请选择目标列")
    if not features:
        raise ValueError("请至少选择一个特征列")
    if target in features:
        raise ValueError("目标列不能同时作为特征列")
    if len(set(features)) != len(features):
        raise ValueError("特征列存在重复")
    return path, target, features


def positive_float(parameters: dict, name: str, default: float) -> float:
    value = float(parameters.get(name, default))
    if not np.isfinite(value) or value <= 0:
        raise ValueError(f"参数 {name} 必须是正数")
    return value


def positive_int(parameters: dict, name: str, default: int, minimum: int = 1) -> int:
    value = int(float(parameters.get(name, default)))
    if value < minimum:
        raise ValueError(f"参数 {name} 不能小于 {minimum}")
    return value


def resolve_scaler(parameters: dict, default: str = "标准化（StandardScaler）") -> str:
    """把界面上的中文缩放选项翻译成内部标识。"""
    name = str(parameters.get("feature_scaling", default)).strip()
    if name not in SCALER_OPTIONS:
        raise ValueError(
            f"特征缩放方式不受支持：{name}，可选：{'、'.join(SCALER_OPTIONS)}"
        )
    return SCALER_OPTIONS[name]


def _build_scaler(kind: str):
    if kind == "standard":
        return StandardScaler()
    if kind == "minmax":
        return MinMaxScaler()
    return None


def _round(value) -> float | str:
    return round(float(value), 6) if np.isfinite(value) else "NA"


def _label(value):
    """把类别标签转成 JSON 友好值：整数保持整数，字符串保持字符串。"""
    if isinstance(value, (np.integer, np.floating, np.bool_)):
        return value.item()
    return value


def _cell(value):
    """表格单元格统一成 JSON 友好值，NaN 输出空串。"""
    if value is None or (isinstance(value, float) and not np.isfinite(value)):
        return ""
    if isinstance(value, (np.floating, np.integer)):
        return value.item()
    if isinstance(value, float):
        return round(value, 6)
    return str(value)


def _preview_rows(frame: pd.DataFrame, limit: int = 20) -> list[list]:
    return [
        [_cell(cell) for cell in row] for row in frame.head(limit).to_numpy().tolist()
    ]


def _stratified_split(
    labels: np.ndarray, train_ratio: float
) -> tuple[np.ndarray, np.ndarray, str]:
    """优先按类别比例分层切分，做不到时回退到顺序切分。

    分类任务的切分比回归更敏感：训练集里没有的类别永远不可能被预测出来，
    所以这里宁可多花一点代码，也要保证两端类别分布一致。
    """
    total = len(labels)
    n_classes = int(len(np.unique(labels)))
    train_count = int(round(total * train_ratio))
    # 验证集必须至少留 1 行，否则后续没有数据可以计算指标。
    train_count = max(1, min(total - 1, train_count))

    # 每个类别都要在训练集和验证集各出现一次，至少需要 2 × 类别数 行样本。
    if n_classes * 2 > total:
        # 目标列几乎每行一个不同取值（例如把连续值当成了类别），
        # 这不是分类问题，先按顺序切分保证两端都有数据，由调用方给出提示。
        return (
            np.arange(train_count),
            np.arange(train_count, total),
            "顺序切分（类别数过多，无法分层）",
        )

    try:
        train_index, valid_index = train_test_split(
            np.arange(total),
            train_size=train_count,
            random_state=42,
            stratify=labels,
        )
        if (
            len(np.unique(labels[train_index])) == n_classes
            and len(np.unique(labels[valid_index])) == n_classes
            and len(valid_index) > 0
        ):
            return np.sort(train_index), np.sort(valid_index), "分层切分"
    except ValueError:
        pass
    # 极端小样本或某类只有 1 个样本时无法分层，退回顺序切分并如实说明。
    return (
        np.arange(train_count),
        np.arange(train_count, total),
        "顺序切分（样本过少，无法分层）",
    )


def run_classification(
    context,
    inputs: dict,
    parameters: dict,
    build_estimator: Callable[[dict, int], object],
    model_label: str,
    model_description: str,
    prepare_train: Callable[[np.ndarray, np.ndarray, dict], tuple] | None = None,
    extra_metrics: Callable[[object, list[str], list], dict] | None = None,
) -> dict:
    """执行一次完整的分类训练 + 验证 + 全量预测。

    参数
    ----
    build_estimator(parameters, n_classes)  返回未训练的分类器；
                                            类别数用不到时可以忽略第二个参数。
    prepare_train(x_train, y_train, params) 可选钩子，返回重采样后的
                                            (x_train, y_train)，用于 RWDLS/SMOTE 过采样。
    extra_metrics(estimator, features, classes) 可选钩子，补登记算法特有指标。
    """
    parameters = parameters or {}
    context.report_progress(3, "读取数据")
    path, target, features = resolve_fields(inputs)
    frame = read_table(path).copy()
    missing_columns = [
        column for column in features + [target] if column not in frame.columns
    ]
    if missing_columns:
        raise ValueError("数据中不存在字段：" + "、".join(missing_columns))
    if len(frame) < MIN_ROWS:
        raise ValueError(f"有效数据不足 {MIN_ROWS} 行")

    train_ratio = float(parameters.get("train_ratio", 0.75))
    if not 0.0 < train_ratio < 1.0:
        raise ValueError("训练集比例必须在 0 与 1 之间")
    missing_name = str(parameters.get("missing_value_handling", "删除缺失行")).strip()
    if missing_name not in {"删除缺失行", "均值填充", "中位数填充"}:
        raise ValueError(
            f"缺失值处理方式不受支持：{missing_name}，"
            "可选：删除缺失行、均值填充、中位数填充"
        )
    strategy = {
        "删除缺失行": "drop",
        "均值填充": "mean",
        "中位数填充": "median",
    }[missing_name]
    scaler_kind = resolve_scaler(parameters)

    # 目标列缺失的样本既不能训练也不能评价，先如实剔除并记录下来。
    target_missing = int(frame[target].isna().sum())
    if target_missing:
        frame = frame.loc[frame[target].notna()].reset_index(drop=True)
        context.log(f"目标列缺失的 {target_missing} 行已剔除（无法用于训练与评价）")
    if len(frame) < MIN_ROWS:
        raise ValueError(f"剔除目标列缺失后有效数据不足 {MIN_ROWS} 行")

    # 标签编码：模型只认数字，界面必须看到原始类别名，因此这里保留编码器。
    label_encoder = LabelEncoder()
    codes = label_encoder.fit_transform(frame[target].to_numpy())
    classes = [_label(item) for item in label_encoder.classes_]
    n_classes = len(classes)
    if n_classes < MIN_CLASSES:
        raise ValueError(f"目标列「{target}」只有 {n_classes} 个类别，无法训练分类模型")
    # 类别数接近样本数，说明选中的是连续值列（如厚度、孔隙度），
    # 这种目标不能做分类，直接指路到回归插件比抛 sklearn 的原始报错清楚得多。
    if n_classes * 2 > len(frame):
        raise ValueError(
            f"目标列「{target}」有 {n_classes} 个不同取值、共 {len(frame)} 行，"
            "几乎每行一个值，看起来是连续数值而不是类别，无法做分类。"
            "请改用回归类插件（例如 XGBoost 回归、随机森林回归、储层物性预测）。"
        )
    frame[target] = codes.astype(int)
    context.log(
        f"读取 {len(frame)} 行，目标列：{target}（{n_classes} 个类别），"
        f"特征数：{len(features)}"
    )

    context.check_cancelled()

    # 预处理统一交给平台层：字段解析、缺失值处理、记录与预处理模型都由它产出。
    declaration = {
        "numeric": {"missing": strategy},
        "categorical": {"missing": "native", "encoding": "none"},
        "numericOnly": True,
    }
    try:
        training, prep_model = fit_transform(
            frame, features=features, target=target, declaration=declaration
        )
    except PreprocessingError as exc:
        raise ValueError(str(exc)) from exc

    if len(training) < MIN_ROWS:
        raise ValueError(f"缺失值处理后的有效数据不足 {MIN_ROWS} 行")
    values = training[features + [target]].to_numpy(dtype=float)
    if not np.isfinite(values).all():
        raise ValueError(
            "参与训练的字段包含 NaN 或无穷值，请更换缺失值处理方式或清理数据"
        )
    feature_fill = {
        name: prep_model.numeric_fill[name]
        for name in features
        if name in prep_model.numeric_fill
    } or None

    # 平台级相关性分析：矩阵、目标列相关性、报告文件由基座统一生成并自动登记。
    context.report_progress(15, "相关性分析")
    context.correlation(training, target=target, features=features, method="pearson")
    context.check_cancelled()

    context.report_progress(20, "切分训练集与验证集")
    x_all = training[features].to_numpy(dtype=float)
    y_all = training[target].to_numpy(dtype=int)
    train_index, valid_index, split_label = _stratified_split(y_all, train_ratio)
    x_train_raw = x_all[train_index]
    y_train = y_all[train_index]
    x_valid_raw = x_all[valid_index]
    y_valid = y_all[valid_index]
    context.log(f"{split_label}：{len(train_index)} 训练 / {len(valid_index)} 验证")

    # 缩放器只在训练集 fit，验证与预测复用同一组统计量，避免信息泄漏。
    scaler = _build_scaler(scaler_kind)
    if scaler is None:
        x_train = x_train_raw
        x_valid = x_valid_raw
    else:
        x_train = scaler.fit_transform(x_train_raw)
        x_valid = scaler.transform(x_valid_raw)

    context.report_progress(35, f"训练{model_label}")
    if prepare_train is not None:
        x_train, y_train = prepare_train(x_train, y_train, parameters)
        if len(x_train) != len(y_train):
            raise ValueError("过采样后的特征与标签行数不一致")
        context.log(f"训练集过采样后样本数：{len(y_train)}")
    estimator = build_estimator(parameters, n_classes)
    estimator.fit(x_train, y_train)
    context.check_cancelled()

    context.report_progress(65, "验证模型")
    valid_predictions = np.asarray(estimator.predict(x_valid)).astype(int)
    accuracy = float(accuracy_score(y_valid, valid_predictions))
    macro_f1 = float(
        f1_score(y_valid, valid_predictions, average="macro", zero_division=0)
    )
    weighted_f1 = float(
        f1_score(y_valid, valid_predictions, average="weighted", zero_division=0)
    )
    context.log(
        f"{model_label} 验证集准确率：{accuracy:.6f}，"
        f"宏平均 F1：{macro_f1:.6f}，加权 F1：{weighted_f1:.6f}"
    )

    # 混淆矩阵与逐类别指标：多分类只看 accuracy 会被多数类掩盖。
    labels_index = list(range(n_classes))
    matrix = confusion_matrix(y_valid, valid_predictions, labels=labels_index)
    precision, recall, f1, support = precision_recall_fscore_support(
        y_valid,
        valid_predictions,
        labels=labels_index,
        zero_division=0,
    )

    context.check_cancelled()
    context.report_progress(78, "预测全量数据")
    try:
        full, _ = fit_transform(
            frame, features=features, target=None, declaration=declaration
        )
    except PreprocessingError as exc:
        raise ValueError(str(exc)) from exc
    full = full[features].fillna(pd.Series(feature_fill or {}, dtype=float))
    if strategy == "drop":
        full = full.dropna(axis=0, how="any")
    if len(full) == 0:
        raise ValueError("没有可用于预测的有效行")
    x_full = full.to_numpy(dtype=float)
    if not np.isfinite(x_full).all():
        raise ValueError("预测字段包含 NaN 或无穷值")
    if scaler is not None:
        x_full = scaler.transform(x_full)
    full_predictions = np.asarray(estimator.predict(x_full)).astype(int)

    # 置信度只有支持概率输出的估计器才有，没有时留空而不是编造一个。
    confidence = None
    if hasattr(estimator, "predict_proba"):
        try:
            proba = np.asarray(estimator.predict_proba(x_full), dtype=float)
            confidence = proba[np.arange(len(full_predictions)), full_predictions]
        except (AttributeError, ValueError):  # pragma: no cover - 个别估计器不支持
            confidence = None

    first_column = str(frame.columns[0])
    first_values = frame.loc[full.index, first_column].to_numpy()
    prediction_column = target if target != first_column else f"{target}_prediction"
    output = pd.DataFrame(
        {
            first_column: first_values,
            prediction_column: label_encoder.inverse_transform(full_predictions),
        }
    )
    if confidence is not None:
        output["预测置信度"] = np.round(confidence, 6)

    # 仅补充输出字段，不改变训练、预测或评价计算。
    coordinate_names = {str(c).lower(): str(c) for c in frame.columns}
    if "x" in coordinate_names and "y" in coordinate_names:
        for name in (coordinate_names["x"], coordinate_names["y"]):
            if name not in output.columns:
                output[name] = frame.loc[full.index, name].to_numpy()

    output_dir = Path(context.output_dir)
    output_dir.mkdir(parents=True, exist_ok=True)
    prediction_path = output_dir / "prediction.csv"
    output.to_csv(prediction_path, index=False, encoding="utf-8-sig")

    # 验证集实测/预测对，标签保持原始名称，方便直接与人工解释比对。
    valid_frame = pd.DataFrame(
        {
            "observed": label_encoder.inverse_transform(y_valid),
            "predicted": label_encoder.inverse_transform(valid_predictions),
        }
    )
    valid_frame.to_csv(
        output_dir / "validation_predictions.csv", index=False, encoding="utf-8-sig"
    )

    confusion_frame = pd.DataFrame(
        matrix,
        index=[f"真实：{name}" for name in classes],
        columns=[f"预测：{name}" for name in classes],
    )
    confusion_frame.to_csv(output_dir / "confusion_matrix.csv", encoding="utf-8-sig")
    # 表格预览需要行标签一起可见，因此转成普通列再送给界面。
    confusion_view = confusion_frame.reset_index(names="真实＼预测")

    per_class_frame = pd.DataFrame(
        {
            "类别": classes,
            "精确率": np.round(precision, 6),
            "召回率": np.round(recall, 6),
            "F1": np.round(f1, 6),
            "验证样本数": support.astype(int),
        }
    )
    per_class_frame.to_csv(
        output_dir / "per_class_metrics.csv", index=False, encoding="utf-8-sig"
    )

    model_path = output_dir / "model.joblib"
    joblib.dump(estimator, model_path)
    if scaler is not None:
        joblib.dump(scaler, output_dir / "scaler.joblib")
    joblib.dump(label_encoder, output_dir / "label_encoder.joblib")

    # 预处理记录直接取平台层的输出，界面与预测阶段共用同一份口径。
    preprocessing = prep_model.record.to_dict()
    preprocessing["notes"].append(
        f"目标列「{target}」已编码为整数类别：{'、'.join(str(c) for c in classes)}"
    )
    if target_missing:
        preprocessing["notes"].append(f"目标列缺失的 {target_missing} 行已剔除")
    if scaler is not None:
        preprocessing["notes"].append(
            "特征缩放只在训练集 fit，验证与预测复用训练集统计量"
        )
    (output_dir / "preprocessing.json").write_text(
        json.dumps(preprocessing, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    prep_model.save(output_dir)

    context.check_cancelled()
    context.report_progress(92, "整理结果")
    context.log(f"预测输出 {len(output)} 行 → {prediction_path.name}")

    metrics = {
        "准确率": round(accuracy, 6),
        "宏平均F1": round(macro_f1, 6),
        "加权F1": round(weighted_f1, 6),
        "类别数": int(n_classes),
        "训练样本": int(len(train_index)),
        "验证样本": int(len(valid_index)),
        "预测输出行": int(len(output)),
        "目标字段": target,
        "特征数": int(len(features)),
    }
    if prepare_train is not None:
        metrics["过采样后训练样本"] = int(len(y_train))
    if extra_metrics is not None:
        metrics.update(extra_metrics(estimator, features, classes))

    summary = (
        f"{model_label} 完成：目标列 {target}（{n_classes} 类），"
        f"{len(features)} 个特征，{len(train_index)} 训练 / {len(valid_index)} 验证，"
        f"验证集准确率 {round(accuracy, 6)}，宏平均 F1 {round(macro_f1, 6)}，"
        f"输出 {len(output)} 行。"
    )

    preview = output.head(20)
    results = [
        {
            "type": "metric",
            "title": "验证集准确率",
            "value": round(accuracy, 6),
            "description": "预测正确的样本占验证集的比例",
        },
        {
            "type": "metric",
            "title": "宏平均 F1",
            "value": round(macro_f1, 6),
            "description": "各类别 F1 的算术平均，类别不均衡时比准确率更可靠",
        },
        {
            "type": "metric",
            "title": "加权 F1",
            "value": round(weighted_f1, 6),
            "description": "按样本数加权的 F1，反映整体表现",
        },
        {
            "type": "metric",
            "title": "训练 / 验证样本数",
            "value": f"{len(train_index)} / {len(valid_index)}",
            "description": split_label,
        },
        {
            "type": "metric",
            "title": "类别数",
            "value": int(n_classes),
            "description": "、".join(str(name) for name in classes),
        },
        {
            "type": "table",
            "title": "混淆矩阵（验证集）",
            "description": "行为真实类别、列为预测类别；对角线越大越好",
            "columns": [str(column) for column in confusion_view.columns],
            "rows": _preview_rows(confusion_view, limit=len(confusion_view)),
        },
        {
            "type": "table",
            "title": "逐类别精确率 / 召回率 / F1",
            "description": "验证集口径，完整数据见 per_class_metrics.csv",
            "columns": [str(column) for column in per_class_frame.columns],
            "rows": _preview_rows(per_class_frame, limit=len(per_class_frame)),
        },
        {
            "type": "table",
            "title": "预测结果预览（前 20 行）",
            "description": f"完整结果见 prediction.csv，共 {len(output)} 行",
            "columns": [str(column) for column in preview.columns],
            "rows": _preview_rows(preview),
        },
        {
            "type": "model",
            "title": "训练好的模型",
            "description": model_description,
            "path": "model.joblib",
            "kind": "joblib",
        },
        {
            "type": "model",
            "title": "标签编码器",
            "description": "整数类别 ↔ 原始类别名，预测时必须复用",
            "path": "label_encoder.joblib",
            "kind": "joblib",
        },
        {
            "type": "model",
            "title": "预处理模型",
            "description": "记录字段解析、缺失值填充与类别编码规则",
            "path": "preprocessing.joblib",
            "kind": "joblib",
        },
    ]
    # 缩放器的展示位置随参数变化，单独处理，避免占位空项。
    if scaler is not None:
        results.append(
            {
                "type": "model",
                "title": "特征缩放器",
                "description": "预测时必须复用训练集的统计量",
                "path": "scaler.joblib",
                "kind": "joblib",
            }
        )
    results.append(
        {
            "type": "file",
            "title": "完整预测结果",
            "path": "prediction.csv",
            "kind": "csv",
        }
    )

    return {
        "status": "success",
        "summary": summary,
        "metrics": metrics,
        "results": results,
        "preprocessing": preprocessing,
        "artifacts": [
            {
                "name": "验证集实测与预测",
                "path": "validation_predictions.csv",
                "kind": "csv",
            },
            {"name": "混淆矩阵", "path": "confusion_matrix.csv", "kind": "csv"},
            {"name": "逐类别指标", "path": "per_class_metrics.csv", "kind": "csv"},
            {"name": "预测结果 CSV", "path": "prediction.csv", "kind": "csv"},
            {"name": "模型文件", "path": "model.joblib", "kind": "joblib"},
            {"name": "标签编码器", "path": "label_encoder.joblib", "kind": "joblib"},
            {"name": "预处理记录", "path": "preprocessing.json", "kind": "json"},
            {"name": "预处理模型", "path": "preprocessing.joblib", "kind": "joblib"},
        ],
    }
