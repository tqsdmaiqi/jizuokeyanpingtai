#!/usr/bin/env python
"""读取 CSV/Excel 表头与行数，供 C# 基座在 Python 环境中检查 Excel。"""
from __future__ import annotations

import json
import sys
from pathlib import Path

import pandas as pd


def main() -> int:
    if len(sys.argv) != 2:
        print("用法: inspect_table.py <path>", file=sys.stderr)
        return 2
    path = Path(sys.argv[1])
    try:
        suffix = path.suffix.lower()
        if suffix in {".xlsx", ".xls"}:
            frame = pd.read_excel(path)
        elif suffix == ".csv":
            frame = pd.read_csv(path)
        else:
            print(f"不支持的文件格式：{suffix}", file=sys.stderr)
            return 2

        columns = [str(column).strip().lstrip("\ufeff") for column in frame.columns]
        if any(not column for column in columns):
            print("存在空列名。", file=sys.stderr)
            return 2
        if len(set(columns)) != len(columns):
            print("存在重复列名。", file=sys.stderr)
            return 2
        if len(frame) == 0:
            print("表格没有数据行。", file=sys.stderr)
            return 2

        json.dump({"columns": columns, "rowCount": int(len(frame))}, sys.stdout, ensure_ascii=False)
        sys.stdout.write("\n")
        sys.stdout.flush()
        return 0
    except Exception as exc:  # noqa: BLE001 - 把错误稳定交给 C# 显示
        print(f"{type(exc).__name__}: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
