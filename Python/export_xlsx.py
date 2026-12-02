"""把 CSV/TSV 结果文件转换成 XLSX（一次性辅助脚本，不是算法插件）。

用法：
    python export_xlsx.py --input result.csv --output result.xlsx

约定：只读 --input，只写 --output，在 stdout 打印一行 JSON 结果。
"""

from __future__ import annotations

import argparse
import json
import os
import sys

REQUIRED_OK_MESSAGE = "已写出"


def fail(message: str) -> int:
    print(json.dumps({"status": "error", "message": message}, ensure_ascii=False))
    return 1


def detect_encoding(path: str) -> str:
    with open(path, "rb") as stream:
        head = stream.read(4)
    if head.startswith(b"\xef\xbb\xbf"):
        return "utf-8-sig"
    return "utf-8"


def detect_separator(path: str, encoding: str) -> str:
    with open(path, "r", encoding=encoding, errors="replace") as stream:
        line = stream.readline()
    candidates = [",", "\t", ";"]
    return max(candidates, key=line.count)


def main() -> int:
    parser = argparse.ArgumentParser(description="CSV/TSV 转 XLSX")
    parser.add_argument("--input", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--sheet", default="")
    args = parser.parse_args()

    if not os.path.isfile(args.input):
        return fail(f"输入文件不存在：{args.input}")

    try:
        import pandas as pd
    except Exception as exc:  # pragma: no cover - 依赖缺失时直接报错
        return fail(f"缺少 pandas：{exc}")

    try:
        encoding = detect_encoding(args.input)
        separator = detect_separator(args.input, encoding)
        frame = pd.read_csv(args.input, encoding=encoding, sep=separator, keep_default_na=False)
    except Exception as exc:
        return fail(f"读取失败：{exc}")

    sheet = args.sheet or os.path.splitext(os.path.basename(args.input))[0] or "Sheet1"
    # Excel 工作表名长度上限 31，且不允许这些字符。
    for char in "[]:*?/\\":
        sheet = sheet.replace(char, "_")
    sheet = sheet[:31] or "Sheet1"

    directory = os.path.dirname(os.path.abspath(args.output))
    if directory:
        os.makedirs(directory, exist_ok=True)

    try:
        with pd.ExcelWriter(args.output, engine="openpyxl") as writer:
            frame.to_excel(writer, index=False, sheet_name=sheet)
    except Exception as exc:
        return fail(f"写出失败：{exc}")

    print(
        json.dumps(
            {
                "status": "success",
                "message": f"{REQUIRED_OK_MESSAGE} {args.output}",
                "rows": int(frame.shape[0]),
                "columns": int(frame.shape[1]),
                "sheet": sheet,
            },
            ensure_ascii=False,
        )
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
