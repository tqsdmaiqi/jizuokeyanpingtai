# -*- coding: utf-8 -*-
"""
阶段 2：按 x, y 合并多属性
=========================
功能：
    把 OUT_ROOT/<层位>/single/ 下的所有单属性 CSV 按主键 (x, y) 连接成一张宽表，
    每个属性一列，行 = 网格节点。

入参：
    layer: 层位名

出参：
    写文件 OUT_ROOT/<层位>/merged/attributes.csv
    返回 该 DataFrame（列：x, y, 属性1, 属性2, ...）

数据流：
    1) 读取每个单属性 CSV，只保留 x / y / 属性值 三列；
    2) 按 config.ROUND_DIGITS 四舍五入 x、y 并去重，作为连接键；
    3) 用 config.MERGE_HOW（默认 inner）逐列合并，按 (y, x) 排序后落盘。
"""
from __future__ import annotations

from pathlib import Path

import pandas as pd

import config as CFG


def merge_layer(layer: str) -> pd.DataFrame:
    """把某层位的单属性 CSV 合并成宽表

    Args:
        layer: 层位名，如 "IA"
    Returns:
        列 = [x, y, ...属性名]，按 (y, x) 升序
    Raises:
        FileNotFoundError: 该层位没有单属性 CSV（需先跑 read_attributes.py）
    """
    single_dir = Path(CFG.OUT_ROOT) / layer / "single"
    files = sorted(single_dir.glob("*.csv"))
    if not files:
        raise FileNotFoundError(f"{single_dir} 下没有单属性 CSV，请先运行 read_attributes.py")

    merged: pd.DataFrame | None = None
    for fp in files:
        attr = fp.stem
        df = pd.read_csv(fp)
        df = df.rename(columns={df.columns[-1]: attr})          # 只留 x, y, 属性值
        df[CFG.KEY_COLS] = df[CFG.KEY_COLS].round(CFG.ROUND_DIGITS)
        df = df.drop_duplicates(subset=CFG.KEY_COLS).sort_values(CFG.KEY_COLS).reset_index(drop=True)
        print(f"  {attr:<22s} 点数={len(df)}")

        if merged is None:
            merged = df
        else:
            before = len(merged)
            merged = merged.merge(df, on=CFG.KEY_COLS, how=CFG.MERGE_HOW)
            print(f"    合并后 {len(merged)} 行（之前 {before}）")

    assert merged is not None
    merged = merged.sort_values(["y", "x"]).reset_index(drop=True)
    attr_cols = [c for c in merged.columns if c not in CFG.KEY_COLS]
    merged[attr_cols] = merged[attr_cols].round(CFG.OUT_DECIMALS)
    return merged


def main(layers: list[str] | None = None) -> dict[str, Path]:
    """批量合并各层位，结果写盘

    Args:
        layers: 层位列表，None 时用 config.LAYERS
    Returns:
        {层位: 合并表路径}
    """
    layers = CFG.LAYERS if layers is None else layers
    out_paths: dict[str, Path] = {}

    for layer in layers:
        print(f"\n{'=' * 60}\n▶ 阶段2 按 x,y 合并 | 层位 {layer}\n{'=' * 60}")
        merged = merge_layer(layer)

        out_dir = Path(CFG.OUT_ROOT) / layer / "merged"
        out_dir.mkdir(parents=True, exist_ok=True)
        out_path = out_dir / "attributes.csv"
        merged.to_csv(out_path, index=False, encoding="utf-8-sig")

        attr_cols = [c for c in merged.columns if c not in CFG.KEY_COLS]
        print(f"  ✅ {merged.shape[0]} 行 × {len(attr_cols)} 个属性 | 属性列={attr_cols}")
        print(f"  📄 {out_path}")
        out_paths[layer] = out_path

    return out_paths


if __name__ == "__main__":
    main()
