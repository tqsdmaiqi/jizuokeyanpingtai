"""滑窗序列回归的公共执行骨架（曲线重构类算法专用）。

为什么单独一个骨架，而不复用 common/regression.py：
- 回归骨架把每一行当独立样本；曲线重构的本质是「用前面若干行的测井响应
  推断当前行的目标曲线」，样本之间有时间/深度上的先后关系，
  必须先把表格展开成滑动窗口样本，这与逐行回归是两种不同的建模口径。
- 但两者的外围仍要一致：读表、字段校验、缺失值处理、缩放只 fit 训练集、
  指标口径、产物命名。因此这里复用了 regression 模块里的读表与字段校验，
  只替换「样本构造 + 切分 + 评价」这一段。

滑窗语义（沿用旧平台 CurveReconstructionUtil 的做法，这里写清楚便于审阅）：
- look_back = 回看层数。第 i 行的样本由第 i-look_back+1 … i 行共 look_back 行
  的全部特征拼成，标签取第 i 行的目标值。
- 窗口不允许跨缺失：缺失行已在预处理阶段按策略处理，若仍有 NaN 就直接报错，
  不静默跳过，否则「跳过」会悄悄改变样本的时间连续性。
- 切分必须是**顺序切分**，绝不能随机打乱：打乱会让模型用「未来」预测「过去」，
  验证指标会虚高。
"""

from __future__ import annotations

import json
from pathlib import Path
from typing import Callable

import joblib
import numpy as np
import pandas as pd
from sklearn.metrics import mean_absolute_error, mean_squared_error, r2_score
from sklearn.preprocessing import StandardScaler

from common.preprocessing import PreprocessingError, fit_transform
from common.regression import (
    MIN_ROWS,
    missing_strategy,
    positive_float,
    positive_int,
    read_table,
    resolve_fields,
)


def _round(value) -> float | str:
    return round(float(value), 6) if np.isfinite(value) else "NA"


def _cell(value):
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


def build_windows(
    values: np.ndarray, targets: np.ndarray, look_back: int
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """把 (行 × 特征) 展开成 (窗口 × look_back*特征)，并返回窗口对应的行号。

    返回（样本矩阵、标签、样本对应的原始行号）。
    行号是预测结果与原始表格对齐的唯一依据，必须一起带出去。
    """
    row_count = len(values)
    if row_count < look_back:
        raise ValueError(
            f"有效行数 {row_count} 少于回看层数 {look_back}，无法构造滑窗样本"
        )
    samples = []
    labels = []
    positions = []
    for index in range(look_back - 1, row_count):
        window = values[index - look_back + 1 : index + 1]
        if not np.isfinite(window).all():
            raise ValueError(
                f"第 {index + 1} 行附近的滑窗包含 NaN 或无穷值，"
                "请更换缺失值处理方式或清理数据"
            )
        samples.append(window.reshape(-1))
        labels.append(targets[index])
        positions.append(index)
    return (
        np.asarray(samples, dtype=float),
        np.asarray(labels, dtype=float),
        np.asarray(positions, dtype=int),
    )


def run_sequence_regression(
    context,
    inputs: dict,
    parameters: dict,
    build_estimator: Callable[[dict, int], object],
    model_label: str,
    model_description: str,
    extra_metrics: Callable[[object, list[str]], dict] | None = None,
) -> dict:
    """执行一次完整的滑窗回归训练 + 验证 + 全量预测。

    build_estimator(parameters, window_width) 返回可 fit/predict 的估计器；
    window_width = look_back × 特征数，供需要张量形状的模型（LSTM/Transformer）使用。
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
    look_back = positive_int(parameters, "look_back", 5, minimum=1)
    strategy = missing_strategy(
        str(parameters.get("missing_value_handling", "删除缺失行"))
    )
    context.log(
        f"读取 {len(frame)} 行，目标列：{target}，特征数：{len(features)}，"
        f"回看层数：{look_back}"
    )

    context.check_cancelled()
    declaration = {
        "numeric": {"missing": strategy},
        "categorical": {"missing": "native", "encoding": "none"},
        "numericOnly": True,
    }
    try:
        prepared, prep_model = fit_transform(
            frame, features=features, target=target, declaration=declaration
        )
    except PreprocessingError as exc:
        raise ValueError(str(exc)) from exc
    if len(prepared) < MIN_ROWS:
        raise ValueError(f"缺失值处理后的有效数据不足 {MIN_ROWS} 行")

    prepared = prepared.reset_index(drop=True)
    values = prepared[features].to_numpy(dtype=float)
    targets = prepared[target].to_numpy(dtype=float)
    samples, labels, positions = build_windows(values, targets, look_back)
    if len(samples) < MIN_ROWS:
        raise ValueError(
            f"滑窗样本仅 {len(samples)} 个，少于 {MIN_ROWS} 个，请调小回看层数"
        )
    window_width = int(samples.shape[1])
    context.log(
        f"构造滑窗样本 {len(samples)} 个，每个样本 {window_width} 维"
        f"（{look_back} 层 × {len(features)} 特征）"
    )

    context.report_progress(15, "相关性分析")
    context.correlation(prepared, target=target, features=features, method="pearson")
    context.check_cancelled()

    # 顺序切分：序列建模权衡的是「用过去的响应预测当前值」，
    # 随机打乱会让验证集包含训练集的时间邻域，指标失去参考意义。
    context.report_progress(20, "顺序切分训练集与验证集")
    total = len(samples)
    train_count = int(round(total * train_ratio))
    train_count = max(2, min(total - 1, train_count))
    x_train_raw = samples[:train_count]
    y_train = labels[:train_count]
    x_valid_raw = samples[train_count:]
    y_valid = labels[train_count:]
    context.log(f"顺序切分：{train_count} 训练 / {total - train_count} 验证")

    context.report_progress(30, "特征标准化")
    scaler = StandardScaler()
    x_train = scaler.fit_transform(x_train_raw)
    x_valid = scaler.transform(x_valid_raw)

    context.report_progress(40, f"训练{model_label}")
    estimator = build_estimator(parameters, window_width)
    estimator.fit(x_train, y_train)
    context.check_cancelled()

    context.report_progress(65, "验证模型")
    valid_predictions = np.asarray(estimator.predict(x_valid), dtype=float).ravel()
    mae = float(mean_absolute_error(y_valid, valid_predictions))
    rmse = float(np.sqrt(mean_squared_error(y_valid, valid_predictions)))
    variance = float(np.var(y_valid))
    if len(y_valid) >= 2 and variance > 0:
        r2 = float(r2_score(y_valid, valid_predictions))
    else:
        r2 = float("nan")
        context.log("验证集标签无方差，决定系数无定义")
    mean_label = float(np.mean(y_valid))
    mape = abs(mae / mean_label) if mean_label not in (0.0,) else float("nan")
    context.log(
        f"{model_label} 验证集 MAE：{_round(mae)}，RMSE：{_round(rmse)}，"
        f"R²：{_round(r2)}"
    )

    context.check_cancelled()
    context.report_progress(78, "预测全量数据")
    x_full = scaler.transform(samples)
    full_predictions = np.asarray(estimator.predict(x_full), dtype=float).ravel()

    first_column = str(prepared.columns[0])
    target_column = target if target != first_column else f"{target}_reference"
    prediction_column = f"{target}_预测"
    full_frame = pd.DataFrame(
        {
            first_column: prepared.loc[positions, first_column].to_numpy(),
            target_column: labels,
            prediction_column: np.round(full_predictions, 6),
        }
    )
    coordinate_names = {str(c).lower(): str(c) for c in prepared.columns}
    if "x" in coordinate_names and "y" in coordinate_names:
        for name in (coordinate_names["x"], coordinate_names["y"]):
            if name not in full_frame.columns:
                full_frame[name] = prepared.loc[positions, name].to_numpy()

    output_dir = Path(context.output_dir)
    output_dir.mkdir(parents=True, exist_ok=True)
    full_frame.to_csv(output_dir / "prediction.csv", index=False, encoding="utf-8-sig")
    pd.DataFrame(
        {"observed": y_valid, "predicted": np.round(valid_predictions, 6)}
    ).to_csv(
        output_dir / "validation_predictions.csv", index=False, encoding="utf-8-sig"
    )
    joblib.dump(estimator, output_dir / "model.joblib")
    joblib.dump(scaler, output_dir / "scaler.joblib")

    preprocessing = prep_model.record.to_dict()
    preprocessing["notes"].append(
        f"滑窗建模：回看 {look_back} 层，每个样本 {window_width} 维，"
        "切分为顺序切分（不打乱）"
    )
    preprocessing["notes"].append(
        "特征标准化只在训练窗口上 fit，验证与预测复用训练集统计量"
    )
    (output_dir / "preprocessing.json").write_text(
        json.dumps(preprocessing, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    prep_model.save(output_dir)

    context.check_cancelled()
    context.report_progress(92, "整理结果")
    context.log(f"预测输出 {len(full_frame)} 行 → prediction.csv")

    metrics = {
        "MAE": round(mae, 6),
        "RMSE": round(rmse, 6),
        "R²": _round(r2),
        "MAPE（旧口径：MAE/验证均值）": _round(mape),
        "回看层数": int(look_back),
        "训练样本": int(train_count),
        "验证样本": int(total - train_count),
        "预测输出行": int(len(full_frame)),
        "目标字段": target,
        "特征数": int(len(features)),
    }
    if extra_metrics is not None:
        metrics.update(extra_metrics(estimator, features))

    summary = (
        f"{model_label} 完成：目标曲线 {target}，{len(features)} 个特征 × "
        f"回看 {look_back} 层，{train_count} 训练 / {total - train_count} 验证，"
        f"MAE {_round(mae)}，R² {_round(r2)}，输出 {len(full_frame)} 行。"
    )

    preview = full_frame.head(20)
    results = [
        {
            "type": "metric",
            "title": "验证集 MAE",
            "value": round(mae, 6),
            "description": "预测曲线与实测曲线的平均绝对偏差",
        },
        {
            "type": "metric",
            "title": "验证集 R²",
            "value": _round(r2),
            "description": "标签无方差时无定义",
        },
        {
            "type": "metric",
            "title": "回看层数",
            "value": int(look_back),
            "description": f"每个样本由连续 {look_back} 行特征拼成",
        },
        {
            "type": "metric",
            "title": "训练 / 验证样本数",
            "value": f"{train_count} / {total - train_count}",
            "description": "顺序切分，未打乱",
        },
        {
            "type": "table",
            "title": "预测结果预览（前 20 行）",
            "description": f"完整结果见 prediction.csv，共 {len(full_frame)} 行",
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
            "title": "特征标准化器",
            "description": "窗口特征标准化参数，预测时必须复用",
            "path": "scaler.joblib",
            "kind": "joblib",
        },
        {
            "type": "model",
            "title": "预处理模型",
            "description": "记录字段解析与缺失值填充规则",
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
            {"name": "预测结果 CSV", "path": "prediction.csv", "kind": "csv"},
            {"name": "模型文件", "path": "model.joblib", "kind": "joblib"},
            {"name": "特征标准化器", "path": "scaler.joblib", "kind": "joblib"},
            {"name": "预处理记录", "path": "preprocessing.json", "kind": "json"},
            {"name": "预处理模型", "path": "preprocessing.joblib", "kind": "joblib"},
        ],
    }
