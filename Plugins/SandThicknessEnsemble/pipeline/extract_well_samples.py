# -*- coding: utf-8 -*-
"""
阶段 5：井点砂厚 + 属性 → 井点训练表
====================================
功能：
    井位坐标通常落在网格节点之间（如 145274.87 在 145250 与 145300 之间），
    本步把每口井的砂厚标签与所在位置的属性值配对：
        · nearest  取最近网格节点（默认，稳健）
        · bilinear 用周围 4 个节点双线性插值
    最近节点若是 nodata，则在 SEARCH_VALID_RADIUS_M 范围内回退到最近有效节点，
    并把「匹配距离 / 匹配方式」一并记录，便于判断抽样误差。

入参：
    layer: 层位名

出参：
    写文件 OUT_ROOT/<层位>/train_samples.csv
    返回  DataFrame（井号, 层位, x, y, 砂厚, 属性列..., 网格x, 网格y, 匹配距离m, 匹配方式）

数据流：
    1) 读 merged/attributes_clean.csv，按 (x,y) 铺成二维矩阵便于按行列索引；
    2) 读 DATA_ROOT/<层位>/砂厚.csv（井号, 层位, x, y, 砂厚）；
    3) 逐井取属性 → 校验有效性 → 汇总成训练表并落盘。
"""
from __future__ import annotations

from pathlib import Path

import numpy as np
import pandas as pd

import config as CFG


def build_matrix(df_grid: pd.DataFrame, attr_cols: list[str]):
    """把长表铺成 (ny, nx, n_attr) 的矩阵

    Args:
        df_grid:    属性长表，含 x / y 与属性列
        attr_cols:  属性列名
    Returns:
        (mat, xs, ys, dx, dy)：矩阵、x 轴坐标、y 轴坐标、两方向间距
    """
    xs = np.sort(df_grid["x"].unique())
    ys = np.sort(df_grid["y"].unique())
    dx = float(xs[1] - xs[0]) if len(xs) > 1 else 1.0
    dy = float(ys[1] - ys[0]) if len(ys) > 1 else 1.0

    mat = np.full((len(ys), len(xs), len(attr_cols)), np.nan)
    mat[np.searchsorted(ys, df_grid["y"].values),
        np.searchsorted(xs, df_grid["x"].values)] = df_grid[attr_cols].values
    return mat, xs, ys, dx, dy


def pick_value(mat, xs, ys, dx, dy, wx: float, wy: float) -> tuple[np.ndarray, float, str]:
    """取某坐标处的属性值

    Args:
        mat/xs/ys/dx/dy: build_matrix 的返回值
        wx, wy:          井口坐标
    Returns:
        (属性值数组, 匹配距离m, 匹配方式)
    """
    i = int(np.argmin(np.abs(xs - wx)))
    j = int(np.argmin(np.abs(ys - wy)))
    vals = mat[j, i].copy()
    dist = float(np.hypot(xs[i] - wx, ys[j] - wy))
    how = "最近节点"

    if CFG.SAMPLE_METHOD == "bilinear":
        fx, fy = (wx - xs[0]) / dx, (wy - ys[0]) / dy
        i0, j0 = int(np.floor(fx)), int(np.floor(fy))
        tx, ty = fx - i0, fy - j0
        if 0 <= i0 < len(xs) - 1 and 0 <= j0 < len(ys) - 1:
            q11, q21 = mat[j0, i0], mat[j0, i0 + 1]
            q12, q22 = mat[j0 + 1, i0], mat[j0 + 1, i0 + 1]
            vals = ((1 - tx) * (1 - ty) * q11 + tx * (1 - ty) * q21
                    + (1 - tx) * ty * q12 + tx * ty * q22)
            how = "双线性"        # 距离保留到最近节点的距离，不写成假的 0

    # 最近节点无效 → 在半径内找最近的有效节点
    if np.isnan(vals).any() and CFG.SEARCH_VALID_RADIUS_M > 0:
        ii = np.where(np.abs(xs - wx) <= CFG.SEARCH_VALID_RADIUS_M)[0]
        jj = np.where(np.abs(ys - wy) <= CFG.SEARCH_VALID_RADIUS_M)[0]
        if len(ii) and len(jj):
            sub = mat[np.ix_(jj, ii)]                       # (行, 列, 属性)
            ok = ~np.isnan(sub).any(axis=2)
            if ok.any():
                d = np.hypot(xs[ii][None, :] - wx, ys[jj][:, None] - wy)
                d[~ok] = np.inf
                a, b = np.unravel_index(np.argmin(d), d.shape)
                vals = mat[int(jj[a]), int(ii[b])].copy()
                dist = float(d[a, b])
                how = "回退有效节点"

    return vals, dist, how


def extract_layer(layer: str) -> pd.DataFrame:
    """生成某层位的井点训练表

    Args:
        layer: 层位名
    Returns:
        DataFrame（每行一口井）
    Raises:
        FileNotFoundError: 属性表或砂厚标签缺失
    """
    grid_path = Path(CFG.OUT_ROOT) / layer / "merged" / "attributes_clean.csv"
    label_path = Path(CFG.DATA_ROOT) / layer / CFG.LABEL_FILE
    for p in (grid_path, label_path):
        if not p.is_file():
            raise FileNotFoundError(f"缺少输入：{p}")

    df_grid = pd.read_csv(grid_path)
    wells = pd.read_csv(label_path)
    attr_cols = [c for c in df_grid.columns if c not in CFG.KEY_COLS]

    mat, xs, ys, dx, dy = build_matrix(df_grid, attr_cols)
    print(f"  网格：{len(ys)} 行 × {len(xs)} 列 | dx={dx:g} dy={dy:g} | "
          f"有效节点 {int((~np.isnan(mat[..., 0])).sum())}")

    rows = []
    for _, w in wells.iterrows():
        wx, wy = float(w["x"]), float(w["y"])
        vals, dist, how = pick_value(mat, xs, ys, dx, dy, wx, wy)
        row = {"井号": w["井号"], "层位": w.get("层位", layer),
               "x": wx, "y": wy, CFG.LABEL_TARGET: w[CFG.LABEL_TARGET]}
        row.update(dict(zip(attr_cols, vals)))
        row["匹配距离m"], row["匹配方式"] = round(dist, 2), how
        rows.append(row)

    samples = pd.DataFrame(rows)
    bad = samples[samples[attr_cols].isna().any(axis=1)]
    if len(bad):
        print(f"  ❗ {len(bad)} 口井在 {CFG.SEARCH_VALID_RADIUS_M} m 内无有效网格："
              f"{bad['井号'].tolist()}（建模前需剔除或单独处理）")
    print(f"  ✅ 井点样本 {samples.shape[0]} 行 | 特征列={attr_cols}")
    return samples


def main(layers: list[str] | None = None) -> dict[str, Path]:
    """批量生成井点训练表

    Args:
        layers: 层位列表，None 时用 config.LAYERS
    Returns:
        {层位: 训练表路径}
    """
    layers = CFG.LAYERS if layers is None else layers
    out_paths: dict[str, Path] = {}

    for layer in layers:
        print(f"\n{'=' * 60}\n▶ 阶段5 井点取样 | 层位 {layer}\n{'=' * 60}")
        samples = extract_layer(layer)
        out_path = Path(CFG.OUT_ROOT) / layer / f"train_samples{CFG.OUT_SUFFIX}.csv"
        samples.to_csv(out_path, index=False, encoding="utf-8-sig")
        print(samples.to_string(index=False))
        print(f"  📄 {out_path}")
        out_paths[layer] = out_path

    return out_paths


if __name__ == "__main__":
    main()
