#!/usr/bin/env python
"""独立的相关性分析入口。

供 C# 基座在「挑选建模特征」阶段调用：用户先选定候选属性，平台据此
算一次相关性，把结构化结果回传界面；用户再从结果里挑响应明显的属性。

用法:
    python analyze_correlation.py <request.json>

request.json:
    {"path": "...", "target": "砂厚", "features": ["x", "y"], "method": "pearson"}

输出：单行 JSON（correlation_analysis.serialize_report 的结构）。
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from correlation_analysis import correlation_report, serialize_report  # noqa: E402


def main() -> int:
    if len(sys.argv) != 2:
        print("用法: analyze_correlation.py <request.json>", file=sys.stderr)
        return 2

    try:
        request = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
    except Exception as exc:  # noqa: BLE001
        print(f"请求文件无法解析：{exc}", file=sys.stderr)
        return 2

    path = (request.get("path") or "").strip()
    if not path:
        print("缺少数据文件路径。", file=sys.stderr)
        return 2

    features = request.get("features") or None
    if features is not None:
        features = [str(item) for item in features if str(item).strip()]

    try:
        report = correlation_report(
            path,
            target=request.get("target") or None,
            features=features,
            method=request.get("method") or "pearson",
        )
    except Exception as exc:  # noqa: BLE001 - 把错误稳定交给 C# 显示
        print(f"{type(exc).__name__}: {exc}", file=sys.stderr)
        return 1

    json.dump(serialize_report(report), sys.stdout, ensure_ascii=False)
    sys.stdout.write("\n")
    sys.stdout.flush()
    return 0


if __name__ == "__main__":
    sys.exit(main())
