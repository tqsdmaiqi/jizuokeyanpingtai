# -*- coding: utf-8 -*-
"""
阶段 3：删除含空值的行
=====================
功能：
    合并表里只要任意一列为空（NaN 或空字符串），就删掉整行，
    保证后续建模的每个样本在所有属性上都有值。

入参：
    layer: 层位名

出参：
    写文件 OUT_ROOT/<层位>/merged/attributes_no_na.csv
    返回 清洗后的 DataFrame

数据流：
    1) 读 merged/attributes.csv；
    2) 把空字符串/纯空白统一替换为 NaN（正则匹配空白字符）；
    3) isna().any(axis=1) 定位坏行 → 删除 → 落盘并打印行数变化。
"""
from __future__ import annotations

from pathlib import Path

import pandas as pd

import config as CFG


def clean_missing(layer: str) -> pd.DataFrame:
    """删除含空值的行

    Args:
        layer: 层位名
    Returns:
        清洗后的 DataFrame
    Raises:
        FileNotFoundError: 合并表不存在（需先跑 merge_by_xy.py）
    """
    src = Path(CFG.OUT_ROOT) / layer / "merged" / "attributes.csv"
    if not src.is_file():
        raise FileNotFoundError(f"{src} 不存在，请先运行 merge_by_xy.py")

    df = pd.read_csv(src)
    n_before = len(df)

    df = df.replace(r"^\s*$", pd.NA, regex=True)
    mask = df.isna().any(axis=1)
    if mask.any():
        print(f"  ❗ 含空值的行 {int(mask.sum())}，已删除")
        df = df[~mask].reset_index(drop=True)
    else:
        print("  ✅ 未发现含空值的行")

    print(f"  行数：{n_before} → {len(df)}")
    return df


def main(layers: list[str] | None = None) -> dict[str, Path]:
    """批量执行空值清洗

    Args:
        layers: 层位列表，None 时用 config.LAYERS
    Returns:
        {层位: 输出路径}
    """
    layers = CFG.LAYERS if layers is None else layers
    out_paths: dict[str, Path] = {}

    for layer in layers:
        print(f"\n{'=' * 60}\n▶ 阶段3 清洗空值 | 层位 {layer}\n{'=' * 60}")
        df = clean_missing(layer)
        out_path = Path(CFG.OUT_ROOT) / layer / "merged" / "attributes_no_na.csv"
        df.to_csv(out_path, index=False, encoding="utf-8-sig")
        print(f"  📄 {out_path}")
        out_paths[layer] = out_path

    return out_paths


if __name__ == "__main__":
    main()
