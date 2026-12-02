#!/usr/bin/env python
"""数据冗余检测与「清理副本」生成（平台级，全算法共用）。

两条铁律：
  1. 原始数据文件永远只读。本脚本不会向输入路径写入任何一个字节，
     结束时还会自己算一次 sha256，把「原文件未修改」这件事写进结果里。
  2. 清理结果只写到一个**新文件**（用户指定的 output）。output 与 input
     是同一个路径、或 output 已存在且未显式允许覆盖时，直接报错退出。

检测项（全部基于 pandas 的判定，和 analyze_data.py 的结论保持同一套口径）：
  · 完全重复的数据行
  · 全空列（所有单元格都缺失）
  · 常量列（非空取值只有 1 种，对模型没有区分度）
  · 高缺失列（缺失比例 ≥ 阈值）
  · 混合类型列（同一列里数值与文本混杂，建模前必须人工确认）
  · 冗余数值特征对（|皮尔逊 r| ≥ 阈值，说明两列信息高度重复）

用法:
    python clean_data.py <request.json>

request.json:
    {
      "path": "D:/data/sample.csv",       # 必填，原始数据（只读）
      "output": "D:/data/sample_clean.csv",# 可选，清理副本的目标路径
      "missingThreshold": 0.5,
      "correlationThreshold": 0.8,
      "dropDuplicateRows": true,          # 生成副本时是否去掉完全重复行
      "dropEmptyColumns": true,           # 生成副本时是否去掉全空列
      "dropConstantColumns": false,       # 默认保留常量列，只报告不动手
      "overwrite": false                  # 副本已存在时是否允许覆盖
    }

输出：stdout 最后一行是单行 JSON，结构见 build_report()。
出错时把原因写到 stderr 并以非 0 退出码结束。
"""

from __future__ import annotations

import hashlib
import json
import math
import os
import sys
from pathlib import Path

SUPPORTED = {".csv", ".xlsx", ".xls", ".xlsm"}
DEFAULT_MISSING_THRESHOLD = 0.5
DEFAULT_CORRELATION_THRESHOLD = 0.8
MAX_CORRELATION_COLUMNS = 200
MAX_SAMPLE_INDEX = 20


def _require_pandas():
    try:
        import pandas as pd

        return pd
    except ImportError as exc:  # pragma: no cover - 环境问题
        raise ImportError("数据清理需要 pandas，请在环境中安装 pandas>=2.0") from exc


def file_digest(path: str | Path) -> str:
    """算文件的 sha256，用来证明原文件一个字节都没被改过。"""
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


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
            except UnicodeDecodeError as exc:
                last_error = exc
            except Exception as exc:  # noqa: BLE001
                last_error = exc
                break
        raise ValueError(f"CSV 读取失败：{last_error}")
    return pd.read_excel(path)


def write_table(frame, path: Path) -> None:
    """写清理副本：CSV 用 utf-8-sig（Excel 打开不乱码），Excel 保持原格式。"""
    path.parent.mkdir(parents=True, exist_ok=True)
    suffix = path.suffix.lower()
    if suffix == ".csv":
        frame.to_csv(path, index=False, encoding="utf-8-sig")
        return
    if suffix in {".xlsx", ".xlsm"}:
        frame.to_excel(path, index=False)
        return
    if suffix == ".xls":
        raise ValueError("旧版 .xls 无法写出，请把清理副本另存为 .xlsx 或 .csv。")
    raise ValueError(f"不支持的副本格式：{suffix}")


def same_path(a: str | Path, b: str | Path) -> bool:
    """比较两个路径是否指向同一个文件（Windows 下大小写不敏感）。"""
    left = os.path.normcase(os.path.abspath(str(a)))
    right = os.path.normcase(os.path.abspath(str(b)))
    if left == right:
        return True
    try:
        return os.path.samefile(left, right)
    except OSError:
        return False


def _is_number(value) -> bool:
    try:
        number = float(value)
    except (TypeError, ValueError):
        return False
    return not (math.isnan(number) or math.isinf(number))


def column_kind(series) -> str:
    """与 analyze_data.classify_field 完全一致的判定顺序：宁可保守，不猜。"""
    pd = _require_pandas()
    present = series.dropna()
    if len(present) == 0:
        return "missing"
    if int(present.nunique(dropna=True)) <= 1:
        return "constant"
    numeric_values = pd.to_numeric(present, errors="coerce")
    numeric_count = int(numeric_values.notna().sum())
    if numeric_count == len(present):
        return "numeric"
    if numeric_count == 0:
        return "categorical"
    return "mixed"


def detect_duplicate_rows(frame) -> tuple[int, list[int]]:
    """返回（完全重复的数据行数，被判定为重复的行号列表[1 基，不含表头]）。"""
    mask = frame.duplicated(keep="first")
    positions = [index + 1 for index, duplicate in enumerate(mask) if duplicate]
    return len(positions), positions[:MAX_SAMPLE_INDEX]


def detect_redundant_pairs(frame, threshold: float) -> list[dict]:
    """找出 |皮尔逊 r| ≥ 阈值的数值列对。

    只对真正是数值的列计算，绝不把文本列强转成数字；常数列和全空列直接跳过
    （相关系数对它们没有意义，pandas 会给出 NaN）。
    """
    pd = _require_pandas()
    numeric = frame.select_dtypes(include="number").dropna(axis=1, how="all")
    usable = [
        name for name in numeric.columns if numeric[name].nunique(dropna=True) > 1
    ]
    usable = usable[:MAX_CORRELATION_COLUMNS]
    if len(usable) < 2:
        return []

    subset = numeric[usable]
    try:
        matrix = subset.corr(method="pearson")
    except Exception:  # noqa: BLE001 - 相关性失败不该让整份报告失败
        return []

    pairs: list[dict] = []
    columns = list(matrix.columns)
    for i, left in enumerate(columns):
        for right in columns[i + 1 :]:
            value = matrix.loc[left, right]
            if pd.isna(value):
                continue
            magnitude = abs(float(value))
            if magnitude < threshold:
                continue
            pairs.append(
                {
                    "a": str(left),
                    "b": str(right),
                    "r": round(float(value), 6),
                    "abs": round(magnitude, 6),
                    "strength": strength_label(magnitude),
                }
            )
    pairs.sort(key=lambda item: item["abs"], reverse=True)
    return pairs


def strength_label(magnitude: float) -> str:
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
    pd = _require_pandas()

    path = (request.get("path") or "").strip()
    if not path:
        raise ValueError("缺少数据文件路径。")

    missing_threshold = float(
        request.get("missingThreshold") or DEFAULT_MISSING_THRESHOLD
    )
    if not 0 < missing_threshold <= 1:
        raise ValueError("缺失比例阈值必须落在 (0, 1] 之间。")
    correlation_threshold = float(
        request.get("correlationThreshold") or DEFAULT_CORRELATION_THRESHOLD
    )
    if not 0 < correlation_threshold <= 1:
        raise ValueError("相关性阈值必须落在 (0, 1] 之间。")

    source = Path(path)
    digest_before = file_digest(source)

    frame = read_table(source)
    if frame.shape[1] == 0:
        raise ValueError("数据表没有列。")
    if frame.shape[0] == 0:
        raise ValueError("数据表没有数据行。")

    rows_before = int(frame.shape[0])
    columns_before = int(frame.shape[1])
    column_names = [str(item) for item in frame.columns]

    kinds = {
        name: column_kind(frame[column])
        for name, column in zip(column_names, frame.columns)
    }
    missing_ratios = {
        name: (float(frame[column].isna().sum()) / rows_before if rows_before else 0.0)
        for name, column in zip(column_names, frame.columns)
    }

    empty_columns = [name for name in column_names if kinds[name] == "missing"]
    constant_columns = [name for name in column_names if kinds[name] == "constant"]
    mixed_columns = [name for name in column_names if kinds[name] == "mixed"]
    high_missing_columns = [
        {
            "name": name,
            "missingRatio": round(missing_ratios[name], 6),
        }
        for name in column_names
        if kinds[name] not in {"missing", "constant"}
        and missing_ratios[name] >= missing_threshold
    ]

    duplicate_count, duplicate_sample = detect_duplicate_rows(frame)
    redundant_pairs = detect_redundant_pairs(frame, correlation_threshold)

    # ---- 生成清理副本（只在用户明确给了 output 时） ----
    output_path = (request.get("output") or "").strip()
    dropped_duplicate_rows = 0
    dropped_columns: list[str] = []
    rows_after = rows_before
    columns_after = columns_before
    written: str | None = None

    if output_path:
        target = Path(output_path)
        if same_path(target, source):
            raise ValueError("清理副本不能写回原始数据文件，请另选一个目标路径。")
        if target.exists() and not bool(request.get("overwrite")):
            raise FileExistsError(f"目标文件已存在：{target}（未允许覆盖）")
        if target.suffix.lower() not in SUPPORTED:
            raise ValueError(f"不支持的副本格式：{target.suffix}")

        cleaned = frame.copy()
        if request.get("dropDuplicateRows", True):
            before = int(cleaned.shape[0])
            cleaned = cleaned.drop_duplicates(keep="first")
            dropped_duplicate_rows = before - int(cleaned.shape[0])
        if request.get("dropEmptyColumns", True) and empty_columns:
            cleaned = cleaned.drop(columns=empty_columns)
            dropped_columns.extend(empty_columns)
        if request.get("dropConstantColumns", False) and constant_columns:
            cleaned = cleaned.drop(columns=constant_columns)
            dropped_columns.extend(constant_columns)

        if cleaned.shape[1] == 0:
            raise ValueError("按当前清理选项会把所有列都删掉，已中止，未生成副本。")

        write_table(cleaned, target)
        written = str(target)
        rows_after = int(cleaned.shape[0])
        columns_after = int(cleaned.shape[1])

    digest_after = file_digest(source)
    if digest_after != digest_before:
        # 走到这里说明本脚本或外部环境动了原文件，必须让用户知道。
        raise RuntimeError("原始数据文件在检测过程中被改动，请检查磁盘或杀毒软件。")

    issues: list[str] = []
    if duplicate_count:
        issues.append(
            f"存在 {duplicate_count} 行完全重复的数据，重复行会放大统计权重。"
        )
    if empty_columns:
        issues.append("全空列（不含任何有效值）：" + "、".join(empty_columns))
    if constant_columns:
        issues.append(
            "常量列（取值只有一个，对模型没有区分度）：" + "、".join(constant_columns)
        )
    if high_missing_columns:
        issues.append(
            "高缺失列（缺失比例 ≥ {:.0%}）：".format(missing_threshold)
            + "、".join(
                f"{item['name']}({item['missingRatio']:.0%})"
                for item in high_missing_columns
            )
        )
    if mixed_columns:
        issues.append(
            "混合类型列（数值与文本混杂，需人工确认后再转数值）："
            + "、".join(mixed_columns)
        )
    if redundant_pairs:
        issues.append(
            f"存在 {len(redundant_pairs)} 对高度相关的冗余数值特征（|r| ≥ {correlation_threshold:.2f}）。"
        )
    if not issues:
        issues.append("未发现重复行、全空列、常量列、高缺失列或冗余数值特征。")

    return {
        "path": str(source),
        "output": written,
        "originalUnmodified": True,
        "originalDigestBefore": digest_before,
        "originalDigestAfter": digest_after,
        "rowCount": rows_before,
        "columnCount": columns_before,
        "rowsAfter": rows_after,
        "columnsAfter": columns_after,
        "duplicateRowCount": duplicate_count,
        "duplicateRowSample": duplicate_sample,
        "emptyColumns": empty_columns,
        "constantColumns": constant_columns,
        "mixedColumns": mixed_columns,
        "highMissingColumns": high_missing_columns,
        "redundantPairs": redundant_pairs,
        "droppedDuplicateRows": dropped_duplicate_rows,
        "droppedColumns": dropped_columns,
        "missingThreshold": missing_threshold,
        "correlationThreshold": correlation_threshold,
        "issues": issues,
    }


def main() -> int:
    if len(sys.argv) != 2:
        print("用法: clean_data.py <request.json>", file=sys.stderr)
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
