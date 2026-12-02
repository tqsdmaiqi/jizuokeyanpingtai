#!/usr/bin/env python
"""数据体检入口（平台级，全算法共用）。

作用：在用户「选了数据、还没跑算法」的阶段给出可信的数据画像——
字段类型、缺失、常数列、混合类型、基础统计，以及（可选）目标列相关性。
权威判定放在 Python 侧，C# 只做展示，避免 C# 与 pandas 对同一列得出
两种类型结论。

用法:
    python analyze_data.py <request.json>

request.json:
    {
      "path": "D:/data/sample.xlsx",
      "target": "砂厚",                 # 可选
      "features": ["a", "b"],           # 可选，省略=全部数值列
      "methods": ["pearson", "spearman"],
      "previewRows": 5
    }

输出：单行 JSON，结构见 build_report()。
出错时把原因写 stderr 并以非 0 退出。
"""

from __future__ import annotations

import json
import math
import sys
from pathlib import Path

SUPPORTED = {".csv", ".xlsx", ".xls", ".xlsm"}


def _require_pandas():
    try:
        import pandas as pd

        return pd
    except ImportError as exc:  # pragma: no cover - 环境问题
        raise ImportError("数据体检需要 pandas，请在环境中安装 pandas>=2.0") from exc


def read_table(path: str | Path):
    """按扩展名读取表格。CSV 依次尝试 utf-8-sig / gbk，兼容国内常见导出。"""
    pd = _require_pandas()
    path = Path(path)
    if not path.exists():
        raise FileNotFoundError(f"数据文件不存在：{path}")
    suffix = path.suffix.lower()
    if suffix not in SUPPORTED:
        raise ValueError(f"不支持的数据格式：{suffix}")
    if suffix == ".csv":
        last_error: Exception | None = None
        for encoding in ("utf-8-sig", "gbk"):
            try:
                return pd.read_csv(path, encoding=encoding)
            except UnicodeDecodeError as exc:  # 换下一个编码
                last_error = exc
            except Exception as exc:  # noqa: BLE001
                last_error = exc
                break
        raise ValueError(f"CSV 读取失败：{last_error}")
    return pd.read_excel(path)


def _is_number(value) -> bool:
    try:
        number = float(value)
    except (TypeError, ValueError):
        return False
    return not (math.isnan(number) or math.isinf(number))


def classify_field(series) -> dict:
    """判定单列类型。

    判定顺序（宁可保守，不猜）：
      1. 全缺失            -> missing
      2. 只有 1 个不同值    -> constant
      3. 可全转数值         -> numeric
      4. 全为文本           -> categorical
      5. 数值与文本混杂     -> mixed（建模前必须处理，不能静默转 int）
    """
    pd = _require_pandas()
    total = int(len(series))
    missing = int(series.isna().sum())
    present = series.dropna()
    distinct = int(present.nunique(dropna=True))

    numeric_values = pd.to_numeric(present, errors="coerce")
    numeric_count = int(numeric_values.notna().sum())
    text_count = int(len(present) - numeric_count)

    if len(present) == 0:
        kind = "missing"
    elif distinct <= 1:
        kind = "constant"
    elif text_count == 0:
        kind = "numeric"
    elif numeric_count == 0:
        kind = "categorical"
    else:
        kind = "mixed"

    info = {
        "name": str(series.name),
        "kind": kind,
        "dtype": str(series.dtype),
        "total": total,
        "missing": missing,
        "missingRatio": round(missing / total, 6) if total else 0.0,
        "distinct": distinct,
        "numericCount": numeric_count,
        "textCount": text_count,
    }

    if numeric_count > 0:
        clean = numeric_values.dropna()
        info["min"] = float(clean.min())
        info["max"] = float(clean.max())
        info["mean"] = float(clean.mean())
        info["median"] = float(clean.median())
        info["std"] = float(clean.std()) if len(clean) > 1 else 0.0

    if kind in {"categorical", "mixed"}:
        counts = present.astype(str).value_counts().head(8)
        info["topValues"] = [
            {"value": str(index), "count": int(count)}
            for index, count in counts.items()
        ]

    return info


def _safe_corr(matrix, a, b):
    pd = _require_pandas()
    try:
        value = matrix.loc[a, b]
    except KeyError:
        return None
    if pd.isna(value):
        return None
    return round(float(value), 6)


def correlation_block(
    frame, target: str | None, features: list[str] | None, methods: list[str]
) -> dict:
    """只对「确实是数值」的字段算相关，绝不把文本强转成整数。"""
    pd = _require_pandas()
    numeric = frame.select_dtypes(include="number").dropna(axis=1, how="all")
    if target and target in numeric.columns and features:
        features = [item for item in features if item in numeric.columns]
    columns = [str(item) for item in numeric.columns]
    if target and target in columns:
        columns = [item for item in columns if item != target]
    if features:
        columns = [item for item in columns if item in set(features)]
    if target in numeric.columns:
        columns = columns + [target]

    result: dict = {"columns": columns, "method": {}, "warnings": []}
    if len(columns) < 2:
        result["warnings"].append("可用数值字段不足 2 个，无法计算相关系数。")
        return result

    subset = numeric[columns]
    constant = [
        str(name) for name in subset.columns if subset[name].nunique(dropna=True) <= 1
    ]
    if constant:
        subset = subset.drop(columns=constant)
        result["warnings"].append(
            "取值恒定，无法计算相关系数，已跳过：" + "、".join(constant)
        )
    if subset.shape[1] < 2:
        result["warnings"].append("剔除常数列后不足 2 个数值字段，无法计算相关系数。")
        return result

    valid_samples = int(subset.dropna(how="all").shape[0])
    result["sampleCount"] = valid_samples
    if valid_samples < 3:
        result["warnings"].append("有效样本不足 3 行，相关系数不具参考意义。")

    for method in methods or ["pearson", "spearman"]:
        try:
            matrix = subset.corr(method=method)
        except Exception as exc:  # noqa: BLE001
            result["warnings"].append(f"{method} 相关系数计算失败：{exc}")
            continue
        column_list = [str(item) for item in matrix.columns]
        block = {
            "columns": column_list,
            "matrix": {
                str(row): {
                    str(col): _safe_corr(matrix, row, col) for col in matrix.columns
                }
                for row in matrix.index
            },
        }
        if target and target in matrix.columns:
            rows = []
            for column in matrix.columns:
                if str(column) == target:
                    continue
                value = _safe_corr(matrix, target, column)
                if value is None:
                    continue
                rows.append(
                    {
                        "column": str(column),
                        "value": value,
                        "abs": abs(value),
                        "strength": strength_label(value),
                    }
                )
            rows.sort(key=lambda item: item["abs"], reverse=True)
            block["targetCorrelations"] = rows
        result["method"][method] = block

    return result


def strength_label(value: float) -> str:
    magnitude = abs(value)
    if magnitude >= 0.8:
        return "极强"
    if magnitude >= 0.6:
        return "强"
    if magnitude >= 0.4:
        return "中等"
    if magnitude >= 0.2:
        return "弱"
    return "极弱"


def build_report(request: dict) -> dict:
    path = (request.get("path") or "").strip()
    if not path:
        raise ValueError("缺少数据文件路径。")

    frame = read_table(path)
    if frame.shape[1] == 0:
        raise ValueError("数据表没有列。")
    if frame.shape[0] == 0:
        raise ValueError("数据表没有数据行。")

    fields = [classify_field(frame[column]) for column in frame.columns]
    by_kind: dict[str, list[str]] = {}
    for field in fields:
        by_kind.setdefault(field["kind"], []).append(field["name"])

    issues: list[str] = []
    for field in fields:
        if field["kind"] == "missing":
            issues.append(f"字段「{field['name']}」全部为空，无法参与建模。")
        elif field["kind"] == "constant":
            issues.append(f"字段「{field['name']}」取值恒定，对模型没有区分度。")
        elif field["kind"] == "mixed":
            issues.append(
                f"字段「{field['name']}」混杂数值与文本（数值 {field['numericCount']} 个 / 文本 {field['textCount']} 个），需先清洗。"
            )
        elif field["missingRatio"] >= 0.5:
            issues.append(
                f"字段「{field['name']}」缺失比例 {field['missingRatio']:.0%}，建议先处理。"
            )

    if len(frame.columns) != len(set(str(item) for item in frame.columns)):
        issues.append("存在重复列名，请先修正数据表头。")

    target = request.get("target") or None
    if target and target not in frame.columns:
        issues.append(f"目标列「{target}」不在数据列中。")
        target = None

    features = request.get("features") or None
    if features:
        missing_features = [item for item in features if item not in frame.columns]
        if missing_features:
            issues.append(
                "以下特征列不在数据中，已忽略：" + "、".join(missing_features)
            )
        features = [item for item in features if item in frame.columns]

    preview_rows = int(request.get("previewRows") or 5)
    preview = frame.head(max(1, preview_rows)).astype(object)
    preview = [
        {
            str(column): (
                ""
                if preview.iloc[i][column] is None
                or str(preview.iloc[i][column]) == "nan"
                else str(preview.iloc[i][column])
            )
            for column in preview.columns
        }
        for i in range(len(preview))
    ]

    report = {
        "path": str(path),
        "rowCount": int(frame.shape[0]),
        "columnCount": int(frame.shape[1]),
        "fields": fields,
        "numericFields": by_kind.get("numeric", []),
        "categoricalFields": by_kind.get("categorical", []),
        "mixedFields": by_kind.get("mixed", []),
        "constantFields": by_kind.get("constant", []),
        "missingFields": by_kind.get("missing", []),
        "issues": issues,
        "previewColumns": [str(item) for item in frame.columns],
        "preview": preview,
    }

    if request.get("correlations", True):
        methods = request.get("methods") or ["pearson", "spearman"]
        report["correlations"] = correlation_block(
            frame, target, features, list(methods)
        )

    return report


def main() -> int:
    if len(sys.argv) != 2:
        print("用法: analyze_data.py <request.json>", file=sys.stderr)
        return 2

    try:
        request = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
    except Exception as exc:  # noqa: BLE001
        print(f"请求文件无法解析：{exc}", file=sys.stderr)
        return 2

    try:
        report = build_report(request)
    except Exception as exc:  # noqa: BLE001 - 把错误稳定交给 C# 显示
        print(f"{type(exc).__name__}: {exc}", file=sys.stderr)
        return 1

    json.dump(report, sys.stdout, ensure_ascii=False)
    sys.stdout.write("\n")
    sys.stdout.flush()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
