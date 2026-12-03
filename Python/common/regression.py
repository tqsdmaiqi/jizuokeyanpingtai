"""回归类插件的公共执行骨架。

为什么要有这一层：
- 每个回归插件只在数学部分不同（随机森林 / XGBoost / SVR / 梯度提升），
  读表、字段校验、预处理、切分、缩放、结果登记、产物落盘的口径必须完全一致，
  否则界面上同一个“回归预测”功能下，不同算法的指标含义会互相打架。
- 因此把“非数学”的部分收在这里，插件 algorithm.py 只负责给出自己的估计器。

契约：
- 不修改传入的原始数据表，也不修改磁盘上的原始文件。
- 预处理一律走 common.preprocessing，策略由参数或 plugin.json 声明。
- 结果统一登记 metric / table / model / file 四类结果项，界面按 type 通用渲染。
"""

from __future__ import annotations

import importlib.util
import json
from pathlib import Path
from typing import Callable

import joblib
import numpy as np
import pandas as pd
from sklearn.metrics import mean_absolute_error, mean_squared_error, r2_score
from sklearn.preprocessing import MinMaxScaler

from common.preprocessing import PreprocessingError, fit_transform

# 界面中文缺失值选项 → 平台预处理层策略名。
MISSING_STRATEGY = {
    "删除缺失行": "drop",
    "均值填充": "mean",
    "中位数填充": "median",
}

# 少于这个行数就无法切分出可靠的训练/验证集。
MIN_ROWS = 10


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


def missing_strategy(name: str) -> str:
    if name not in MISSING_STRATEGY:
        raise ValueError(
            f"缺失值处理方式不受支持：{name}，可选：{'、'.join(MISSING_STRATEGY)}"
        )
    return MISSING_STRATEGY[name]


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


def _round(value) -> float | str:
    return round(float(value), 6) if np.isfinite(value) else "NA"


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


def run_regression(
    context,
    inputs: dict,
    parameters: dict,
    build_estimator: Callable[[dict], object],
    model_label: str,
    model_description: str,
    extra_metrics: Callable[[object, list[str]], dict] | None = None,
) -> dict:
    """执行一次完整的回归训练 + 验证 + 全量预测。

    build_estimator(parameters) 返回未训练的估计器，数学部分由插件自己决定。
    """
    parameters = parameters or {}
    context.report_progress(3, "读取数据")
    path, target, features = resolve_fields(inputs)
    frame = read_table(path)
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
    strategy = missing_strategy(
        str(parameters.get("missing_value_handling", "删除缺失行"))
    )

    context.check_cancelled()
    context.log(f"读取 {len(frame)} 行，目标列：{target}，特征数：{len(features)}")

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
    total = len(training)
    train_count = int(round(total * train_ratio))
    train_count = max(2, min(total - 1, train_count))
    x_all = training[features].to_numpy(dtype=float)
    y_all = training[target].to_numpy(dtype=float)
    # 缩放器只在训练集 fit，验证与预测复用同一组统计量。
    scaler = MinMaxScaler()
    x_train = scaler.fit_transform(x_all[:train_count])
    x_valid = scaler.transform(x_all[train_count:])

    context.report_progress(45, f"训练{model_label}")
    estimator = build_estimator(parameters)
    estimator.fit(x_train, y_all[:train_count])
    context.check_cancelled()

    context.report_progress(65, "验证模型")
    valid_predictions = estimator.predict(x_valid)
    y_valid = y_all[train_count:]
    mae = float(mean_absolute_error(y_valid, valid_predictions))
    rmse = float(np.sqrt(mean_squared_error(y_valid, valid_predictions)))
    valid_mean = float(np.mean(y_valid))
    # 旧口径 MAPE = MAE / 验证集均值，沿用旧工具命名，并非百分比误差。
    mape = mae / valid_mean if valid_mean != 0 else float("nan")
    mape_value = _round(mape)
    # R² 的分母是验证集标签方差；方差为 0 时数学上无定义，
    # 这时输出 NA 而不是 0.0，避免把“无法评价”误读成“拟合为 0”。
    if len(y_valid) >= 2 and float(np.var(y_valid)) > 0:
        r2_value = _round(r2_score(y_valid, valid_predictions))
        r2_note = "决定系数，越接近 1 拟合越好"
    else:
        r2_value = "NA"
        r2_note = "验证集标签无方差，决定系数无定义"
    context.log(
        f"{model_label} 验证集 MAE：{mae:.6f}，RMSE：{rmse:.6f}，"
        f"R²：{r2_value}，旧口径 MAPE：{mape_value}"
    )

    context.check_cancelled()
    context.report_progress(75, "预测全量数据")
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
    if not np.isfinite(full.to_numpy(dtype=float)).all():
        raise ValueError("预测字段包含 NaN 或无穷值")
    full_predictions = estimator.predict(scaler.transform(full.to_numpy(dtype=float)))

    first_column = str(frame.columns[0])
    first_values = frame.loc[full.index, first_column].to_numpy()
    prediction_column = target if target != first_column else f"{target}_prediction"
    output = pd.DataFrame(
        {first_column: first_values, prediction_column: full_predictions}
    )

    # 仅补充输出字段，不改变训练、预测或评价计算。
    coordinate_names = {str(c).lower(): str(c) for c in frame.columns}
    # 记录可用的空间坐标列，后面据此决定是否登记二维空间分布图件。
    spatial_columns: tuple[str, str] | None = None
    if "x" in coordinate_names and "y" in coordinate_names:
        spatial_columns = (coordinate_names["x"], coordinate_names["y"])
        for name in spatial_columns:
            if name not in output.columns:
                output[name] = frame.loc[full.index, name].to_numpy()

    output_dir = Path(context.output_dir)
    output_dir.mkdir(parents=True, exist_ok=True)
    prediction_path = output_dir / "prediction.csv"
    output.to_csv(prediction_path, index=False, encoding="utf-8-sig")
    # 独立验证集实测/预测对，用于诊断图；保持现有切分和计算结果。
    pd.DataFrame({"observed": y_valid, "predicted": valid_predictions}).to_csv(
        output_dir / "validation_predictions.csv", index=False, encoding="utf-8-sig"
    )
    model_path = output_dir / "model.joblib"
    scaler_path = output_dir / "scaler.joblib"
    joblib.dump(estimator, model_path)
    joblib.dump(scaler, scaler_path)

    # 特征重要性：只读取估计器已经算好的属性，不为出图额外训练或重算模型。
    # SVR 这类没有 feature_importances_ 的估计器直接跳过该图件，不做代理计算。
    importance_frame: pd.DataFrame | None = None
    raw_importances = getattr(estimator, "feature_importances_", None)
    if raw_importances is not None and len(raw_importances) == len(features):
        importance_frame = pd.DataFrame(
            {
                "feature": [str(name) for name in features],
                "importance": [float(value) for value in raw_importances],
            }
        )
        importance_frame.to_csv(
            output_dir / "feature_importance.csv", index=False, encoding="utf-8-sig"
        )

    # 预处理记录直接取平台层的输出，界面与预测阶段共用同一份口径。
    preprocessing = prep_model.record.to_dict()
    preprocessing["notes"].append(
        "MinMaxScaler 只在训练集 fit，验证与预测复用训练集统计量"
    )
    (output_dir / "preprocessing.json").write_text(
        json.dumps(preprocessing, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    prep_model.save(output_dir)

    context.check_cancelled()
    context.report_progress(92, "整理结果")
    context.log(f"预测输出 {len(output)} 行 → {prediction_path.name}")

    metrics = {
        "MAE": round(mae, 6),
        "RMSE": round(rmse, 6),
        "R²": r2_value,
        "MAPE（旧口径：MAE/验证均值）": mape_value,
        "训练样本": int(train_count),
        "验证样本": int(total - train_count),
        "预测输出行": int(len(output)),
        "目标字段": target,
        "特征数": int(len(features)),
    }
    if extra_metrics is not None:
        metrics.update(extra_metrics(estimator, features))

    summary = (
        f"{model_label} 完成：目标列 {target}，{len(features)} 个特征，"
        f"{train_count} 训练 / {total - train_count} 验证，"
        f"MAE {round(mae, 6)}，旧口径 MAPE {mape_value}，输出 {len(output)} 行。"
    )

    preview = output.head(20)
    results = [
        {
            "type": "metric",
            "title": "验证集 MAE",
            "value": round(mae, 6),
            "description": "平均绝对误差，与预测值同单位",
        },
        {
            "type": "metric",
            "title": "验证集 RMSE",
            "value": round(rmse, 6),
            "description": "均方根误差，对大偏差更敏感",
        },
        {
            "type": "metric",
            "title": "验证集 R²",
            "value": r2_value,
            "description": r2_note,
        },
        {
            "type": "metric",
            "title": "旧口径 MAPE（MAE / 验证集均值）",
            "value": mape_value,
            "description": "沿用旧工具命名，并非百分比误差",
        },
        {
            "type": "metric",
            "title": "训练 / 验证样本数",
            "value": f"{train_count} / {total - train_count}",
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
            "title": "特征缩放器",
            "description": "MinMaxScaler，预测时必须复用",
            "path": "scaler.joblib",
            "kind": "joblib",
        },
        {
            "type": "model",
            "title": "预处理模型",
            "description": "记录字段解析、缺失值填充与类别编码规则",
            "path": "preprocessing.joblib",
            "kind": "joblib",
        },
        {
            "type": "file",
            "title": "完整预测结果",
            "path": "prediction.csv",
            "kind": "csv",
        },
    ]

    # 统一的图件声明：基座按 template 选模板、按 data 读产物、按 mapping 认列，
    # 一个算法可以声明任意多张图，无需改基座界面代码。
    visualizations: list[dict] = [
        {
            "id": "fit",
            "title": f"{target} 实测—预测",
            "template": "builtin.scatter-fit",
            "data": "validation_predictions.csv",
            "mapping": {"x": "observed", "y": "predicted"},
            "note": "验证集散点，虚线为 1:1 理想线，实线为最小二乘拟合",
        },
        {
            "id": "residual",
            "title": "残差诊断",
            "template": "builtin.residual",
            "data": "validation_predictions.csv",
            "mapping": {
                "x": "predicted",
                "observed": "observed",
                "predicted": "predicted",
            },
            "note": "残差 = 实测 − 预测，0 线为无系统偏差参考",
        },
    ]
    if importance_frame is not None:
        visualizations.append(
            {
                "id": "importance",
                "title": "特征重要性",
                "template": "builtin.feature-importance",
                "data": "feature_importance.csv",
                "mapping": {"label": "feature", "value": "importance"},
                "note": "估计器自带的特征重要性，降序排列",
            }
        )
    if spatial_columns is not None:
        visualizations.append(
            {
                "id": "spatial",
                "title": f"{target} 空间分布",
                "template": "builtin.spatial-map",
                "data": "prediction.csv",
                "mapping": {
                    "x": spatial_columns[0],
                    "y": spatial_columns[1],
                    "value": prediction_column,
                },
                "note": "按 X/Y 等比例绘制点位，颜色表示预测值",
            }
        )

    artifacts = [
        {
            "name": "验证集实测与预测",
            "path": "validation_predictions.csv",
            "kind": "csv",
        },
        {"name": "预测结果 CSV", "path": "prediction.csv", "kind": "csv"},
        {"name": "模型文件", "path": "model.joblib", "kind": "joblib"},
        {"name": "缩放器", "path": "scaler.joblib", "kind": "joblib"},
        {"name": "预处理记录", "path": "preprocessing.json", "kind": "json"},
        {"name": "预处理模型", "path": "preprocessing.joblib", "kind": "joblib"},
    ]
    # 只有真的落盘了才登记产物，否则基座做路径校验时会因文件缺失报错。
    if importance_frame is not None:
        artifacts.append(
            {"name": "特征重要性", "path": "feature_importance.csv", "kind": "csv"}
        )

    return {
        "status": "success",
        "summary": summary,
        "metrics": metrics,
        "results": results,
        "preprocessing": preprocessing,
        # 声明式图件清单：基座读取后按模板渲染，插件侧不出现任何界面代码。
        "visualizations": visualizations,
        "artifacts": artifacts,
    }
