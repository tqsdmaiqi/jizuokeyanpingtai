"""平台级相关性分析 API。

算法插件不必各自实现相关性计算：所有插件共用这一份实现，
保证同一个数据在任何一个算法里算出的相关系数完全一致。

两种用法：

1) 推荐 —— 在 algorithm.py 里直接调用 context 上的全局方法：

       report = context.correlation(frame, target=target, features=features)

   它会计算相关系数矩阵、把结果写进本次运行的 artifacts 目录，
   并把产物自动登记到 result.json，插件不用再手动拼 artifacts。

2) 需要更细的控制时，直接 import 本模块：

       from correlation_analysis import correlation_report, write_report

相关系数方法沿用旧项目 CorrelationAnalysisUtil.py 的口径：
pearson / spearman / kendall，默认 pearson（线性相关，最常用）。
缺失值按 pandas 默认行为成对剔除（min_periods=1），不做插补。
"""

from __future__ import annotations

import json
import math
from pathlib import Path
from typing import Any, Iterable, Sequence

SUPPORTED_METHODS = ("pearson", "spearman", "kendall")
METHOD_LABELS = {"pearson": "Pearson", "spearman": "Spearman", "kendall": "Kendall"}
DEFAULT_PREFIX = "correlation"


def _require_pandas():
    try:
        import pandas as pd
    except ImportError as exc:  # pragma: no cover - 环境问题
        raise ImportError(
            "相关性分析需要 pandas，请在插件 requirements.txt 中声明 pandas>=2.0"
        ) from exc
    return pd


def _as_frame(data: Any):
    """把 DataFrame / 数据文件路径 / 二维数据统一转成 DataFrame（只读副本）。"""
    pd = _require_pandas()
    if isinstance(data, pd.DataFrame):
        return data.copy()
    if isinstance(data, (str, Path)):
        path = Path(data)
        suffix = path.suffix.lower()
        if suffix == ".csv":
            return pd.read_csv(path)
        if suffix in {".xlsx", ".xls", ".xlsm"}:
            return pd.read_excel(path)
        raise ValueError(f"不支持的数据格式：{suffix}")
    return pd.DataFrame(data)


def _format_number(value: Any) -> str:
    try:
        number = float(value)
    except (TypeError, ValueError):
        return "NA"
    if math.isnan(number) or math.isinf(number):
        return "NA"
    return f"{number:.4f}"


def _ensure_unique_columns(frame):
    """表头重名时给出可读错误，避免 pandas 在内部报含糊的异常。"""
    names = [str(item) for item in frame.columns]
    duplicated = sorted({name for name in names if names.count(name) > 1})
    if duplicated:
        raise ValueError(
            "数据表存在重复列名，请先修正表头后再做相关性分析：" + "、".join(duplicated)
        )
    return frame


def _column_signature(series) -> tuple:
    """把一列取值压成可比较的签名，用于识别“数据完全重复的列”。"""
    values: list[Any] = []
    for item in series.tolist():
        if item is None:
            values.append("<NA>")
            continue
        try:
            number = float(item)
        except (TypeError, ValueError):
            values.append(f"<{item}>")
            continue
        values.append("<NA>" if math.isnan(number) else number)
    return tuple(values)


def _duplicate_groups(frame) -> list[list[str]]:
    """找出数据逐行完全相同的字段，返回分组（只返回长度 ≥ 2 的分组）。"""
    groups: dict[tuple, list[str]] = {}
    for column in frame.columns:
        groups.setdefault(_column_signature(frame[column]), []).append(str(column))
    return [names for names in groups.values() if len(names) > 1]


def correlation_matrix(
    data: Any,
    method: str = "pearson",
    numeric_only: bool = True,
    drop_empty: bool = True,
):
    """只算相关系数矩阵，返回 pandas.DataFrame。"""
    pd = _require_pandas()
    method = str(method or "pearson").lower()
    if method not in SUPPORTED_METHODS:
        raise ValueError(
            f"不支持的相关性方法：{method}（可选 pearson / spearman / kendall）"
        )

    frame = _as_frame(data)
    if drop_empty:
        frame = frame.dropna(axis=1, how="all")
    if numeric_only:
        frame = frame.select_dtypes(include="number")
    if frame.shape[1] < 2:
        raise ValueError("相关性分析至少需要 2 个数值字段")
    return frame.corr(method=method)


def correlation_report(
    data: Any,
    target: str | None = None,
    features: Sequence[str] | None = None,
    method: str = "pearson",
    numeric_only: bool = True,
    drop_empty: bool = True,
    top_n: int = 8,
) -> dict:
    """计算相关性矩阵、目标列相关性、最强字段对，并给出可直接用作指标的表。

    返回的 dict 里既有 DataFrame（matrix），也有已经整理好的列表与扁平指标，
    插件可以直接把 report["metrics"] 合并进 result.metrics。
    """
    pd = _require_pandas()
    method = str(method or "pearson").lower()
    if method not in SUPPORTED_METHODS:
        raise ValueError(
            f"不支持的相关性方法：{method}（可选 pearson / spearman / kendall）"
        )

    frame = _as_frame(data)
    warnings: list[str] = []
    if drop_empty:
        frame = frame.dropna(axis=1, how="all")
    if numeric_only:
        frame = frame.select_dtypes(include="number")
    _ensure_unique_columns(frame)

    # 目标列/特征列只在数据里真实存在时才参与，缺少的给出警告而不是直接崩掉。
    # 未指定 features 时默认用全部数值列，保证任何插件零配置也能算出矩阵。
    selected: list[str] = []
    if features:
        for column in features:
            if column in frame.columns and column not in selected:
                selected.append(column)
            else:
                warnings.append(f"字段不在数值列中，已跳过：{column}")
    else:
        selected = [str(item) for item in frame.columns]
    if target:
        if target in frame.columns:
            if target not in selected:
                selected.append(target)
        else:
            warnings.append(f"目标列不是数值列，已忽略：{target}")
            target = None
    if not selected:
        selected = [str(item) for item in frame.columns]

    subset = frame[selected]
    if subset.shape[1] < 2:
        raise ValueError("相关性分析至少需要 2 个数值字段")

    # 常数列（取值恒定）的相关系数是 NaN，直接剔除，否则界面上会是一片空行。
    constant = [
        str(name) for name in subset.columns if subset[name].nunique(dropna=True) <= 1
    ]
    if constant:
        subset = subset.drop(columns=constant)
        warnings.append(
            "以下字段取值恒定，无法计算相关系数，已跳过：" + "、".join(constant)
        )
        if target and target in constant:
            warnings.append(f"目标列 {target} 取值恒定，已忽略目标列相关性")
            target = None
    if subset.shape[1] < 2:
        raise ValueError("剔除常数列后，相关性分析至少还需要 2 个数值字段")

    matrix = subset.corr(method=method)
    sample_count = int(subset.dropna(how="all").shape[0])
    if sample_count < 3:
        warnings.append("有效样本不足 3 行，相关系数不具参考意义")

    columns = [str(item) for item in matrix.columns]

    # 数据完全重复的列（逐行取值一致）不是“相关性强”，而是同一份数据被复制了一次。
    # 这类字段对的 r 恒为 1，放进「最强字段对」只会误导建模，单独作为数据问题提示。
    duplicates = _duplicate_groups(subset)
    if duplicates:
        warnings.append(
            "以下字段的数据完全重复（疑似重复列），已从字段对中剔除，请核实数据表："
            + "；".join("、".join(group) for group in duplicates)
        )

    # 目标列相关性：按绝对值从强到弱排序（正负相关都算“关系强弱”）。
    target_rows: list[dict] = []
    if target and target in matrix.columns:
        for column in matrix.columns:
            if column == target:
                continue
            value = matrix.loc[target, column]
            if pd.isna(value):
                continue
            target_rows.append({"column": str(column), "value": float(value)})
        target_rows.sort(key=lambda item: abs(item["value"]), reverse=True)

    # 最强字段对：矩阵上三角，用于快速看共线性。
    # 指定了目标列时，把“特征~目标”的配对剔除，避免与上面的目标列相关性重复。
    # 三条例外必须挡掉，否则会把“自己和自己”当成最强关系：
    #   1) 字段与自身（对角线，r 恒为 1）；
    #   2) 数据完全重复的两列；
    #   3) |r| = 1 的完全线性相关对，本质是同一份信息的等价表达。
    duplicated_names = {name for group in duplicates for name in group}
    pairs: list[dict] = []
    identical: list[dict] = []
    for i in range(len(columns)):
        for j in range(i + 1, len(columns)):
            if columns[i] == columns[j]:
                continue
            value = matrix.iloc[i, j]
            if pd.isna(value):
                continue
            if target and (columns[i] == target or columns[j] == target):
                continue
            item = {"a": columns[i], "b": columns[j], "value": float(value)}
            if columns[i] in duplicated_names and columns[j] in duplicated_names:
                identical.append(item)
                continue
            if abs(item["value"]) >= 1 - 1e-9:
                identical.append(item)
                continue
            pairs.append(item)
    pairs.sort(key=lambda item: abs(item["value"]), reverse=True)
    if identical:
        warnings.append(
            "以下字段对完全线性相关（|r| = 1），属于等价重复信息，"
            "已从「最强字段对」中剔除："
            + "、".join(f"{item['a']} ~ {item['b']}" for item in identical)
        )

    # 强共线性提示：|r| 超过 0.95 的特征对，建模时建议先做去冗余。
    collinear = [
        f"{pair['a']} ~ {pair['b']}（r={_format_number(pair['value'])}）"
        for pair in pairs
        if abs(pair["value"]) >= 0.95
    ]
    if collinear:
        warnings.append("存在强共线性字段对，建议建模前取舍：" + "、".join(collinear))

    metrics: dict[str, Any] = {"相关性方法": METHOD_LABELS.get(method, method)}
    if target_rows:
        for row in target_rows[: max(1, int(top_n))]:
            metrics[f"相关系数 · {row['column']}"] = _round(row["value"])
    else:
        for pair in pairs[: max(1, int(top_n))]:
            metrics[f"相关系数 · {pair['a']}~{pair['b']}"] = _round(pair["value"])
    if pairs:
        metrics["最强字段对"] = f"{pairs[0]['a']} ~ {pairs[0]['b']}"

    return {
        "method": method,
        "method_label": METHOD_LABELS.get(method, method),
        "sample_count": sample_count,
        "columns": columns,
        "matrix": matrix,
        "target": target,
        "target_correlations": target_rows,
        "top_pairs": pairs[: max(1, int(top_n))],
        "metrics": metrics,
        "warnings": warnings,
    }


def _round(value: Any, digits: int = 4):
    try:
        number = float(value)
    except (TypeError, ValueError):
        return "NA"
    if math.isnan(number) or math.isinf(number):
        return "NA"
    return round(number, digits)


def format_markdown(report: dict, top_n: int = 20) -> str:
    """把 report 渲染成中文 Markdown，便于随运行结果一起留档。"""
    lines: list[str] = []
    lines.append(f"# 相关性分析（{report['method_label']}）")
    lines.append("")
    lines.append(f"- 样本数：{report['sample_count']}")
    lines.append(
        f"- 参与字段：{len(report['columns'])}（{'、'.join(report['columns'])}）"
    )
    if report["warnings"]:
        lines.append("- 提示：" + "；".join(report["warnings"]))
    lines.append("")

    target = report.get("target")
    if target and report["target_correlations"]:
        lines.append(f"## 目标列相关性（{target}）")
        lines.append("")
        lines.append("| 字段 | 相关系数 |")
        lines.append("| --- | --- |")
        for row in report["target_correlations"][:top_n]:
            lines.append(f"| {row['column']} | {_format_number(row['value'])} |")
        lines.append("")

    if report["top_pairs"]:
        lines.append("## 最强字段对")
        lines.append("")
        lines.append("| 字段 A | 字段 B | 相关系数 |")
        lines.append("| --- | --- | --- |")
        for pair in report["top_pairs"][:top_n]:
            lines.append(
                f"| {pair['a']} | {pair['b']} | {_format_number(pair['value'])} |"
            )
        lines.append("")

    lines.append("## 相关系数矩阵")
    lines.append("")
    columns = report["columns"]
    lines.append("| 字段 | " + " | ".join(columns) + " |")
    lines.append("| --- | " + " | ".join("---" for _ in columns) + " |")
    matrix = report["matrix"]
    for row_name in columns:
        # 对角线是字段与自己，恒为 1，用占位符表示，不当作相关系数展示。
        cells = [
            (
                "—"
                if str(row_name) == str(column)
                else _format_number(matrix.loc[row_name, column])
            )
            for column in columns
        ]
        lines.append(f"| {row_name} | " + " | ".join(cells) + " |")
    lines.append("")
    return "\n".join(lines)


def _serializable(report: dict) -> dict:
    """去掉 DataFrame，保留可 JSON 序列化的摘要。"""
    matrix = report["matrix"]
    return {
        "method": report["method"],
        "method_label": report["method_label"],
        "sample_count": report["sample_count"],
        "columns": report["columns"],
        "target": report["target"],
        "target_correlations": [
            {"column": row["column"], "value": _round(row["value"], 6)}
            for row in report["target_correlations"]
        ],
        "top_pairs": [
            {"a": pair["a"], "b": pair["b"], "value": _round(pair["value"], 6)}
            for pair in report["top_pairs"]
        ],
        "matrix": {
            str(row): {
                str(column): _round(matrix.loc[row, column], 6)
                for column in matrix.columns
            }
            for row in matrix.index
        },
        "metrics": report["metrics"],
        "warnings": report["warnings"],
    }


def serialize_report(report: dict) -> dict:
    """公开版序列化：把 report 变成可直接写进 result.json 的结构化数据。"""
    return _serializable(report)


def write_report(
    report: dict, output_dir: str | Path, prefix: str = DEFAULT_PREFIX
) -> list[dict]:
    """把结果写成 CSV / Markdown / JSON 三个产物，返回 artifact 描述列表。"""
    output_dir = Path(output_dir)
    output_dir.mkdir(parents=True, exist_ok=True)
    prefix = prefix or DEFAULT_PREFIX

    matrix_path = output_dir / f"{prefix}_matrix.csv"
    report["matrix"].round(6).to_csv(matrix_path, encoding="utf-8-sig")

    markdown_path = output_dir / f"{prefix}_report.md"
    markdown_path.write_text(format_markdown(report), encoding="utf-8")

    summary_path = output_dir / f"{prefix}_summary.json"
    summary_path.write_text(
        json.dumps(_serializable(report), ensure_ascii=False, indent=2),
        encoding="utf-8",
    )

    return [
        {"name": "相关系数矩阵", "path": matrix_path.name, "kind": "csv"},
        {"name": "相关性分析报告", "path": markdown_path.name, "kind": "md"},
        {"name": "相关性分析摘要", "path": summary_path.name, "kind": "json"},
    ]
