# -*- coding: utf-8 -*-
"""
阶段 13：中间过程文件清理
========================
功能：
    成果（Petrel 网格 / 图件 / 指标 / 模型 / 预测）落盘后，删除体积较大的中间件：
        <层位>/single/            单属性 CSV（每个 ~2 MB）
        <层位>/merged/            合并与清洗后的宽表（每个 ~1.8 MB）
        <层位>/virtual_samples.csv 虚拟样本（可由阶段 7 重建）
    默认开启；提供开关与「成果存在性检查」，避免把可复算但也丢不回来的东西删掉。

入参：
    layers: 层位列表，None 时用 config.LAYERS

出参：
    无（副作用：删文件），返回释放的字节数

数据流：
    1) 检查每个层位的 Petrel 成果是否已生成，缺失则整体跳过；
    2) 逐个删除 CLEAN_DIRS / CLEAN_FILES，累计释放空间；
    3) 打印保留清单与重跑提示。
"""
from __future__ import annotations

import shutil
from pathlib import Path

import config as CFG


def check_results(layers: list[str]) -> list[Path]:
    """检查成果是否齐全

    Args:
        layers: 层位列表
    Returns:
        缺失的成果文件列表（空列表表示全部就绪）
    """
    missing = []
    for layer in layers:
        p = Path(CFG.PETREL_DIR) / f"{layer}_砂厚预测{CFG.OUT_SUFFIX}"
        if not p.is_file():
            missing.append(p)
    return missing


def cleanup(layers: list[str] | None = None) -> int:
    """执行清理

    Args:
        layers: 层位列表，None 时用 config.LAYERS
    Returns:
        释放的字节数（0 表示未清理）
    """
    layers = CFG.LAYERS if layers is None else layers

    if not CFG.CLEAN_INTERMEDIATE:
        print("config.CLEAN_INTERMEDIATE=False，保留全部中间文件")
        return 0

    missing = check_results(layers)
    if missing:
        print("⚠️ 成果文件尚未生成，为安全起见跳过清理：")
        for p in missing:
            print(f"   - {p}")
        return 0

    freed, removed = 0, []
    for layer in layers:
        layer_out = Path(CFG.OUT_ROOT) / layer
        for d in CFG.CLEAN_DIRS:
            p = layer_out / d
            if p.is_dir():
                size = sum(f.stat().st_size for f in p.rglob("*") if f.is_file())
                shutil.rmtree(p)
                freed += size
                removed.append(p)
        for fn in CFG.CLEAN_FILES:
            p = layer_out / fn
            if p.is_file():
                freed += p.stat().st_size
                p.unlink()
                removed.append(p)

    for p in removed:
        print(f"  🗑 {p}")
    print(f"\n✅ 清理 {len(removed)} 项，释放 {freed / 1024 ** 2:.2f} MB")
    print("   保留：petrel/、prediction/、figures/、ensemble_models*.pt、"
          "train_samples/feature_scores/cv_report/hparam_search")
    print("   重跑提示：中间件可由阶段 1、2、3、4、7 重新生成。")
    return freed


def main(layers: list[str] | None = None) -> int:
    """入口：执行清理"""
    print(f"\n{'=' * 60}\n▶ 阶段13 清理中间件\n{'=' * 60}")
    return cleanup(layers)


if __name__ == "__main__":
    main()
