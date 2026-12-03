# -*- coding: utf-8 -*-
"""
阶段 4：剔除属性值为 0 的行
==========================
功能：
    0 在很多属性里代表「无数据/未成像」，直接进模型会污染响应，
    按 config.ZERO_RULE 决定剔除口径：
        any = 任一属性为 0 就删该行（默认，最严格）
        all = 只有全部属性都为 0 才删（只去掉完全空白的格子）

入参：
    layer: 层位名

出参：
    写文件 OUT_ROOT/<层位>/merged/attributes_clean.csv   ← 后续所有阶段的主输入
    返回 清洗后的 DataFrame

数据流：
    1) 读 merged/attributes_no_na.csv；
    2) 统计每个属性为 0 的点数（写进日志，便于核对是否异常）；
    3) 按 ZERO_RULE 生成掩膜 → 删除 → 落盘。
"""
from __future__ import annotations

from pathlib import Path

import pandas as pd

import config as CFG


def drop_zero(layer: str) -> pd.DataFrame:
    """按规则剔除 0 值行

    Args:
        layer: 层位名
    Returns:
        清洗后的 DataFrame
    Raises:
        FileNotFoundError: 上游文件不存在（需先跑 clean_missing.py）
    """
    src = Path(CFG.OUT_ROOT) / layer / "merged" / "attributes_no_na.csv"
    if not src.is_file():
        raise FileNotFoundError(f"{src} 不存在，请先运行 clean_missing.py")

    df = pd.read_csv(src)
    attr_cols = [c for c in df.columns if c not in CFG.KEY_COLS]
    n0 = len(df)

    print("  各属性为 0 的点数：")
    print("  " + df[attr_cols].eq(0).sum().to_string().replace("\n", "\n  "))
    print(f"  任一属性为 0：{int(df[attr_cols].eq(0).any(axis=1).sum())} 行")
    print(f"  全部属性为 0：{int(df[attr_cols].eq(0).all(axis=1).sum())} 行")

    mask = (df[attr_cols].eq(0).all(axis=1) if CFG.ZERO_RULE == "all"
            else df[attr_cols].eq(0).any(axis=1))
    df = df[~mask].reset_index(drop=True)
    print(f"  ✅ 规则={CFG.ZERO_RULE}，删除 {int(mask.sum())} 行，剩余 {len(df)}（原 {n0}）")
    return df


def main(layers: list[str] | None = None) -> dict[str, Path]:
    """批量剔除 0 值行

    Args:
        layers: 层位列表，None 时用 config.LAYERS
    Returns:
        {层位: 输出路径}
    """
    layers = CFG.LAYERS if layers is None else layers
    out_paths: dict[str, Path] = {}

    for layer in layers:
        print(f"\n{'=' * 60}\n▶ 阶段4 剔除 0 值 | 层位 {layer}\n{'=' * 60}")
        df = drop_zero(layer)
        out_path = Path(CFG.OUT_ROOT) / layer / "merged" / "attributes_clean.csv"
        df.to_csv(out_path, index=False, encoding="utf-8-sig")
        print(f"  📄 {out_path}")
        out_paths[layer] = out_path

    return out_paths


if __name__ == "__main__":
    main()
