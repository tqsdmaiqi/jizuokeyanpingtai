# -*- coding: utf-8 -*-
"""
阶段 1：属性文件 → 单属性散点 CSV
=================================
功能：
    扫描 DATA_ROOT/<层位>/ 下的属性文件（FSASCI 网格或旧五列散点文本），
    逐个转成只含 (x, y, 属性值) 的 CSV；同时做三件体检：
        ① SHA-256 去重（导出错误时同一份数据会有多个文件名）
        ② 值域 ≈ FSLIMI 的 z 范围 → 警告「这是层面(深度)而非振幅属性」
        ③ 网格参数交叉校验（FSLIMI/FSXINC 推算 vs FSNROW）

入参：
    layers: 参与处理的层位列表，默认取 config.LAYERS

出参：
    写文件 OUT_ROOT/<层位>/single/<属性名>.csv
    返回  {层位: [(csv 路径, 属性名), ...]}

数据流：
    1) 遍历层位目录，跳过 .csv/.json/.md 等非数据文件；
    2) 逐文件判格式（fsasci_io.is_fsasci）并解析成 (x, y, value)；
    3) 落盘为单属性 CSV，供 merge_by_xy.py 按 x,y 合并。
"""
from __future__ import annotations

from pathlib import Path

import pandas as pd

import config as CFG
from fsasci_io import file_sha256, is_fsasci, read_fsasci


def parse_scattered(path: Path) -> pd.DataFrame:
    """解析旧五列散点文本（x y 属性值 column row，# 开头为注释头）

    Args:
        path: 文本文件路径
    Returns:
        列 ["x", "y", "value"] 的 DataFrame
    """
    raw = pd.read_csv(path, sep=r"\s+", comment="#", header=None, names=CFG.RAW_COLS)
    return raw[["x", "y", "attr_val"]].rename(columns={"attr_val": "value"})


def load_attribute(path: Path) -> tuple[pd.DataFrame, dict]:
    """按格式自动选择解析器

    Args:
        path: 属性文件路径
    Returns:
        (长表 DataFrame, 头部/统计信息 dict)
    """
    if is_fsasci(path):
        return read_fsasci(path)
    df = parse_scattered(path)
    return df, {"n_valid": len(df)}


def list_attribute_files(layer_dir: Path) -> list[Path]:
    """列出层位目录下待处理的属性文件

    Args:
        layer_dir: DATA_ROOT/<层位>
    Returns:
        按文件名排序的文件路径列表
    """
    return [p for p in sorted(layer_dir.iterdir())
            if p.is_file() and p.suffix.lower() not in CFG.SKIP_EXT]


def main(layers: list[str] | None = None) -> dict[str, list[tuple[Path, str]]]:
    """把每个层位的属性文件转成单属性 CSV

    Args:
        layers: 层位列表，None 时用 config.LAYERS
    Returns:
        {层位: [(csv 路径, 属性名), ...]}
    """
    layers = CFG.LAYERS if layers is None else layers
    result: dict[str, list[tuple[Path, str]]] = {}

    for layer in layers:
        layer_dir = Path(CFG.DATA_ROOT) / layer
        out_dir = Path(CFG.OUT_ROOT) / layer / "single"
        out_dir.mkdir(parents=True, exist_ok=True)
        print(f"\n{'=' * 60}\n▶ 阶段1 读取属性 | 层位 {layer}\n{'=' * 60}")

        if not layer_dir.is_dir():
            print(f"  ⚠️ 层位目录不存在：{layer_dir}")
            result[layer] = []
            continue

        files = list_attribute_files(layer_dir)
        print(f"  待处理文件：{[f.name for f in files]}")

        seen: dict[str, str] = {}
        pairs: list[tuple[Path, str]] = []
        for fp in files:
            digest = file_sha256(fp)
            if digest in seen:
                print(f"  ⚠️ {fp.name} 与 {seen[digest]} 内容完全相同(SHA256)")
                if CFG.SKIP_IDENTICAL:
                    print("     → 跳过（config.SKIP_IDENTICAL=True）")
                    continue
            else:
                seen[digest] = fp.name

            df, meta = load_attribute(fp)
            col = fp.stem
            if "n_total" in meta:
                print(f"  📐 {col}: 网格 {meta['nrow']}×{meta['ncol']} | "
                      f"有效 {meta['n_valid']}/{meta['n_total']} | "
                      f"值域 {meta['v_range'][0]:.3f}~{meta['v_range'][1]:.3f}")
            else:
                print(f"  📐 {col}: 散点 {meta['n_valid']} 个")

            if meta.get("is_surface_like"):
                print(f"  ❗ {col}: 值域与 FSLIMI 的 z 范围"
                      f"({meta['z_range'][0]:.2f}~{meta['z_range'][1]:.2f}) 一致 → "
                      f"这是层面(深度)而不是振幅属性，请回 Petrel 核实导出对象")

            out_csv = out_dir / f"{col}.csv"
            df.rename(columns={"value": col}).to_csv(out_csv, index=False, encoding="utf-8-sig")
            pairs.append((out_csv, col))

        result[layer] = pairs
        print(f"  ✅ 生成 {len(pairs)} 个单属性 CSV → {out_dir}")

    return result


if __name__ == "__main__":
    main()
