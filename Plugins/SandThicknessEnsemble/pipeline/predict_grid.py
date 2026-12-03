# -*- coding: utf-8 -*-
"""
阶段 11：全区属性网格预测 + 平面图
=================================
功能：
    加载训练好的集成模型，对属性网格的每个有效节点预测砂厚，同时给出集成不确定度
    （成员间标准差），输出逐点 CSV 与「砂厚 + 不确定度」双面板图。

入参：
    layer:    层位名
    use_best: True 时优先用 ensemble_models_best，否则用 ensemble_models

出参：
    写文件 OUT_ROOT/prediction/<层位>_砂厚预测<suffix>.csv（x, y, 预测砂厚, 预测标准差）
    写文件 OUT_ROOT/figures/<层位>_砂厚预测图<suffix>.png / .pdf
    返回  预测 DataFrame

数据流：
    1) 读 merged/attributes_clean.csv（属性网格）与模型 .pt；
    2) 按模型记录的特征顺序组装 X → 集成均值 + 集成标准差；
    3) 长表→栅格（出图时空洞先按行列插值再邻域补齐）→ 双面板图 + CSV 落盘。
说明：
    出图时的空洞填充只影响显示，CSV 与后续 FSASCI 导出仍保持原始节点的真实预测值。
"""
from __future__ import annotations

from pathlib import Path

import matplotlib.pyplot as plt
import numpy as np
import pandas as pd
from scipy import ndimage

import config as CFG
import train_ensemble as TE


def to_raster(df_xy: pd.DataFrame, values: np.ndarray,
              xs: np.ndarray, ys: np.ndarray) -> np.ndarray:
    """长表 → 栅格矩阵（行对应 ys 升序），缺测为 NaN"""
    Z = np.full((len(ys), len(xs)), np.nan)
    Z[np.searchsorted(ys, df_xy["y"].values),
      np.searchsorted(xs, df_xy["x"].values)] = values
    return Z


def fill_holes_for_plot(Z: np.ndarray, max_cells: int = CFG.FILL_MAX_CELLS) -> np.ndarray:
    """出图用空洞填充：先按行/列线性插值，再邻域最近邻补齐

    Args:
        Z:         含 NaN 的栅格
        max_cells: 允许扩散的最大格数，超出则保持空白（调查区外）
    Returns:
        填充后的栅格（仍可能是 NaN）
    """
    Zf = np.array(Z, dtype=float, copy=True)
    cidx = np.arange(Zf.shape[1])
    for r in range(Zf.shape[0]):
        row = Zf[r]
        m = np.isnan(row)
        if m.any() and (~m).any():
            row[m] = np.interp(cidx[m], cidx[~m], row[~m])
    ridx = np.arange(Zf.shape[0])
    for c in range(Zf.shape[1]):
        col = Zf[:, c]
        m = np.isnan(col)
        if m.any() and (~m).any():
            col[m] = np.interp(ridx[m], ridx[~m], col[~m])

    hole = np.isnan(Zf)
    if not hole.any():
        return Zf
    idx = ndimage.distance_transform_edt(hole, return_distances=False, return_indices=True)
    dist_cells = ndimage.distance_transform_edt(hole)
    return np.where(dist_cells <= max_cells, Zf[tuple(idx)], np.nan)


def predict_layer(layer: str, use_best: bool = True) -> pd.DataFrame:
    """对某层位全区网格做预测

    Args:
        layer:    层位名
        use_best: 优先使用调参后的最优模型
    Returns:
        列 [x, y, 预测砂厚, 预测标准差] 的 DataFrame
    Raises:
        FileNotFoundError: 属性表或模型文件缺失
    """
    layer_dir = Path(CFG.OUT_ROOT) / layer
    grid_path = layer_dir / "merged" / "attributes_clean.csv"
    candidates = [layer_dir / f"ensemble_models_best{CFG.OUT_SUFFIX}.pt",
                  layer_dir / f"ensemble_models{CFG.OUT_SUFFIX}.pt"]
    if use_best:
        model_path = next((p for p in candidates if p.is_file()), None)
    else:
        model_path = candidates[1] if candidates[1].is_file() else None
    if not grid_path.is_file() or model_path is None:
        raise FileNotFoundError(f"缺少输入：{grid_path} 或模型文件，请先跑阶段 4/8/9")

    df_grid = pd.read_csv(grid_path)
    models, sx, sy, X_cols, feature_cols, _ = TE.load_model(model_path)
    missing = [c for c in X_cols if c not in df_grid.columns]
    if missing:
        raise ValueError(f"属性表缺少模型所需特征列：{missing}")

    print(f"  模型：{model_path.name} | 特征 {X_cols}")
    Xg = df_grid[X_cols].values.astype(float)
    pred = TE.predict_ensemble(models, sx, sy, Xg)
    pred_std = TE.predict_ensemble_std(models, sx, sy, Xg)

    out = df_grid[["x", "y"]].copy()
    out["预测砂厚"] = np.round(pred, 3)
    out["预测标准差"] = np.round(pred_std, 3)
    print(f"  全区 {len(out)} 个节点 | 砂厚 {pred.min():.2f}~{pred.max():.2f} m "
          f"（均值 {pred.mean():.2f}）| 不确定度均值 {pred_std.mean():.3f} m")
    return out


def plot_layer(layer: str, df_pred: pd.DataFrame) -> Path:
    """绘制砂厚 + 不确定度双面板图

    Args:
        layer:   层位名
        df_pred: predict_layer 的返回值
    Returns:
        PNG 路径
    """
    xs = np.sort(df_pred["x"].unique())
    ys = np.sort(df_pred["y"].unique())
    Z = to_raster(df_pred, df_pred["预测砂厚"].values, xs, ys)
    Zs = to_raster(df_pred, df_pred["预测标准差"].values, xs, ys)

    vmin, vmax = np.nanpercentile(Z, [2, 98])
    smax = float(np.nanpercentile(Zs, 98)) or 1.0
    panels = [
        (fill_holes_for_plot(Z), (vmin, vmax), "预测砂厚", "砂厚 (m)", "jet"),
        (fill_holes_for_plot(Zs), (0.0, smax), "集成不确定度", "标准差 (m)", "magma"),
    ]

    fig, axes = plt.subplots(1, 2, figsize=(11.4, 7.0),
                             gridspec_kw={"wspace": 0.16, "width_ratios": [1, 1]})
    for ax, (Zin, vlim, title, cbl, cmap) in zip(axes, panels):
        im = ax.imshow(np.ma.masked_invalid(Zin), origin="lower", cmap=cmap, aspect="equal",
                       extent=[xs.min(), xs.max(), ys.min(), ys.max()],
                       vmin=vlim[0], vmax=vlim[1], interpolation="nearest")
        cb = fig.colorbar(im, ax=ax, fraction=0.042, pad=0.02)
        cb.set_label(cbl, fontsize=9)
        ax.set_xlabel("X (m)")
        ax.set_title(f"({layer}) {title}", fontsize=10)
        ax.ticklabel_format(style="plain", axis="both")
        ax.tick_params(labelsize=7)

    # 井位叠加（标签只标在左图）
    wells = pd.read_csv(Path(CFG.DATA_ROOT) / layer / CFG.LABEL_FILE)
    for ax in axes:
        ax.scatter(wells["x"], wells["y"], s=28, facecolors="none",
                   edgecolors="k", linewidths=0.9, zorder=3)
    axes[0].set_ylabel("Y (m)")
    axes[1].set_ylabel("")
    axes[0].scatter([], [], s=28, facecolors="none", edgecolors="k", label="井位")
    axes[0].legend(fontsize=7, loc="upper left", frameon=True, framealpha=0.85, edgecolor="0.7")
    for _, w in wells.iterrows():
        axes[0].annotate(f"{w['井号']}\n{w[CFG.LABEL_TARGET]:.1f}m", (w["x"], w["y"]),
                         textcoords="offset points", xytext=(5, 4), fontsize=5.5, color="k")

    fig_dir = Path(CFG.FIG_DIR)
    fig_dir.mkdir(parents=True, exist_ok=True)
    png = fig_dir / f"{layer}_砂厚预测图{CFG.OUT_SUFFIX}.png"
    fig.savefig(png)
    fig.savefig(png.with_suffix(".pdf"))
    plt.close(fig)
    return png


def main(layers: list[str] | None = None, use_best: bool = True) -> dict[str, Path]:
    """批量预测并出图

    Args:
        layers:   层位列表，None 时用 config.LAYERS
        use_best: 是否优先使用最优模型
    Returns:
        {层位: 预测 CSV 路径}
    """
    layers = CFG.LAYERS if layers is None else layers
    out_paths: dict[str, Path] = {}

    for layer in layers:
        print(f"\n{'=' * 60}\n▶ 阶段11 全区预测 | 层位 {layer}\n{'=' * 60}")
        df_pred = predict_layer(layer, use_best=use_best)
        pred_dir = Path(CFG.PRED_DIR)
        pred_dir.mkdir(parents=True, exist_ok=True)
        out_csv = pred_dir / f"{layer}_砂厚预测{CFG.OUT_SUFFIX}.csv"
        df_pred.to_csv(out_csv, index=False, encoding="utf-8-sig")
        png = plot_layer(layer, df_pred)
        print(f"  📄 {out_csv}")
        print(f"  📊 {png}")
        out_paths[layer] = out_csv

    return out_paths


if __name__ == "__main__":
    main()
