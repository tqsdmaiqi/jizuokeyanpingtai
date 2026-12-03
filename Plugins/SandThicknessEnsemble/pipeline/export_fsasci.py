# -*- coding: utf-8 -*-
"""
阶段 12：导出 Petrel FSASCI 网格
===============================
功能：
    把 prediction/ 下的逐点预测回填成**完整矩形网格**（未预测到的格子写 nodata 0.1E+31），
    按 Petrel FSASCI 格式写出，可直接 Import → Surface 加载。
    同时导出砂厚面与不确定度面两个文件。

入参：
    layer: 层位名

出参：
    写文件 OUT_ROOT/petrel/<层位>_砂厚预测<suffix>
    写文件 OUT_ROOT/petrel/<层位>_砂厚不确定度<suffix>
    返回  {标签: 文件路径}

数据流：
    1) 从源属性文件读回网格几何（fsasci_io.grid_header，会校验同层文件一致）；
    2) 用 i=round((x-xmin)/dx)、j=round((ymax-y)/dy) 把预测值回填到 (nrow, ncol)；
    3) write_fsasci 落盘 → read_fsasci 回读校验点数与数值误差。
"""
from __future__ import annotations

from pathlib import Path

import numpy as np
import pandas as pd

import config as CFG
from fsasci_io import grid_header, read_fsasci, write_fsasci

# 输出文件所用的中文标签 → 预测表中的列名
EXPORT_TARGETS = {
    "砂厚预测": "预测砂厚",
    "砂厚不确定度": "预测标准差",
}


def export_layer(layer: str) -> dict[str, Path]:
    """把某层位的预测导出为 FSASCI

    Args:
        layer: 层位名
    Returns:
        {"砂厚预测": 路径, "砂厚不确定度": 路径}
    Raises:
        FileNotFoundError: 预测 CSV 缺失（需先跑 predict_grid.py）
        AssertionError:    回读校验失败（点数或数值不一致）
    """
    pred_path = Path(CFG.PRED_DIR) / f"{layer}_砂厚预测{CFG.OUT_SUFFIX}.csv"
    if not pred_path.is_file():
        raise FileNotFoundError(f"{pred_path} 不存在，请先运行 predict_grid.py")

    df_pred = pd.read_csv(pred_path)
    meta = grid_header(layer)
    xmin, xmax, ymin, ymax = meta["lim"][:4]
    dx, dy = meta["inc"]
    nrow, ncol = int(meta["nrow"]), int(meta["ncol"])

    # 逐点 → 网格行列号
    i = np.rint((df_pred["x"].values - xmin) / dx).astype(int)
    j = (np.rint((ymax - df_pred["y"].values) / dy).astype(int) if CFG.ROW0_AT_YMAX
         else np.rint((df_pred["y"].values - ymin) / dy).astype(int))
    ok = (i >= 0) & (i < ncol) & (j >= 0) & (j < nrow)
    if (~ok).any():
        print(f"  ⚠️ {int((~ok).sum())} 个预测点落在网格外，已忽略")

    petrel_dir = Path(CFG.PETREL_DIR)
    petrel_dir.mkdir(parents=True, exist_ok=True)
    out_paths: dict[str, Path] = {}

    for tag, col in EXPORT_TARGETS.items():
        if col not in df_pred.columns:
            print(f"  ⚠️ 预测表缺少列 {col}，跳过 {tag}")
            continue

        Z = np.full((nrow, ncol), np.nan)
        Z[j[ok], i[ok]] = df_pred[col].values[ok]
        filled = int(np.isfinite(Z).sum())
        zmin, zmax = float(np.nanmin(Z)), float(np.nanmax(Z))

        out_path = petrel_dir / f"{layer}_{tag}{CFG.OUT_SUFFIX}"
        write_fsasci(out_path, Z, xmin, xmax, ymin, ymax, dx, dy, zmin, zmax)

        # ---------- 回读自检 ----------
        df_back, meta_back = read_fsasci(out_path)
        assert df_back.shape[0] == filled, f"回读点数 {len(df_back)} ≠ 写入 {filled}"
        diff = float(np.abs(np.sort(df_back["value"].values)
                            - np.sort(Z[np.isfinite(Z)])).max())
        assert diff < 1e-4, f"回读误差过大：{diff}"

        print(f"  ✅ {out_path.name}：{nrow}×{ncol}，回填 {filled} 节点，"
              f"{zmin:.2f}~{zmax:.2f}，{out_path.stat().st_size / 1024 ** 2:.2f} MB")
        print(f"     🔍 回读校验通过（最大误差 {diff:.2e}，FSNROW={meta_back['nrow_ncol']}）")
        out_paths[tag] = out_path

    return out_paths


def main(layers: list[str] | None = None) -> dict[str, dict[str, Path]]:
    """批量导出

    Args:
        layers: 层位列表，None 时用 config.LAYERS
    Returns:
        {层位: {标签: 路径}}
    """
    layers = CFG.LAYERS if layers is None else layers
    result: dict[str, dict[str, Path]] = {}

    for layer in layers:
        print(f"\n{'=' * 60}\n▶ 阶段12 导出 FSASCI | 层位 {layer}\n{'=' * 60}")
        result[layer] = export_layer(layer)

    print("\n===== Petrel 成果 =====")
    for layer, paths in result.items():
        for tag, p in paths.items():
            print(f"  {layer}/{tag}: {p}")
    print("导入方式：Petrel → Import → Surface → 格式选 FSASCI / Free ASCII grid")
    return result


if __name__ == "__main__":
    main()
