# -*- coding: utf-8 -*-
"""
阶段 10：验证精度留档 + 科研成果图
=================================
功能：
    把训练阶段留下的 OOF（留一井预测）画成常规科研图，并与「最近邻井」零模型基线对比：
        图 1 左：实测-预测 parity 散点（按井着色 + 1:1 线 + R²/RMSE/MAE 标注）
        图 1 右：各井留出 RMSE 柱 + 平均偏差折线
    同时输出指标表 metrics.csv。

入参：
    layer: 层位名

出参：
    写文件 OUT_ROOT/figures/<层位>_验证精度<suffix>.png / .pdf
    写文件 OUT_ROOT/figures/metrics<suffix>.csv
    返回  指标 DataFrame

数据流：
    1) 读 oof_predictions.csv（井号 / 真实砂厚 / 预测砂厚）与 cv_report.csv；
    2) 计算 pooled R²、RMSE、MAE，并用「最近邻其它井砂厚」做同口径基线；
    3) 绘图（PNG 600 dpi + PDF）并落盘指标表。

说明：
    单井验证集标签恒定，折级 R² 无定义，图中只标 pooled R²；右图为 RMSE 与偏差。
"""
from __future__ import annotations

from pathlib import Path

import matplotlib
import matplotlib.pyplot as plt
import numpy as np
import pandas as pd
from matplotlib import font_manager
from sklearn.metrics import mean_absolute_error, mean_squared_error, r2_score

import config as CFG


def setup_fonts() -> None:
    """挑选系统里真实存在的中文字体，避免换机器乱码"""
    available = {f.name for f in font_manager.fontManager.ttflist}
    picked = [f for f in CFG.CN_FONTS if f in available]
    if picked:
        plt.rcParams["font.sans-serif"] = picked + ["DejaVu Sans"]
    else:
        print("⚠️ 未找到中文字体，图中中文可能显示为方块（建议装 Noto Sans CJK）")
    plt.rcParams.update({
        "axes.unicode_minus": False,
        "figure.dpi": 120,
        "savefig.dpi": CFG.FIG_DPI,
        "savefig.bbox": "tight",
        "axes.linewidth": 0.8,
        "xtick.direction": "in",
        "ytick.direction": "in",
    })


def nearest_well_baseline(layer: str, oof: pd.DataFrame) -> np.ndarray:
    """零模型基线：每个样本用「最近的其它井」的砂厚当预测

    Args:
        layer: 层位名
        oof:   OOF 预测表（含井号与坐标由 virtual_samples 提供）
    Returns:
        与 oof 等长的基线预测数组
    """
    vs = pd.read_csv(Path(CFG.OUT_ROOT) / layer / "virtual_samples.csv")
    wells = vs[["井号", "x", "y", CFG.LABEL_TARGET]].drop_duplicates(subset=["井号"])
    coords = vs[["x", "y"]].values
    wx = wells[["x", "y"]].values

    pred = np.empty(len(vs))
    for i in range(len(vs)):
        d = np.hypot(wx[:, 0] - coords[i, 0], wx[:, 1] - coords[i, 1])
        d[wells["井号"].values == vs["井号"].values[i]] = np.inf   # 排除自身井
        pred[i] = wells[CFG.LABEL_TARGET].values[int(np.argmin(d))]
    return pred


def plot_layer(layer: str) -> dict:
    """生成某层位的验证精度图与指标

    Args:
        layer: 层位名
    Returns:
        dict(metrics=[...], fig=路径)
    Raises:
        FileNotFoundError: OOF 或 CV 报告缺失（需先跑 train_ensemble.py）
    """
    layer_dir = Path(CFG.OUT_ROOT) / layer
    oof_path = layer_dir / f"oof_predictions{CFG.OUT_SUFFIX}.csv"
    cv_path = layer_dir / f"cv_report{CFG.OUT_SUFFIX}.csv"
    for p in (oof_path, cv_path):
        if not p.is_file():
            raise FileNotFoundError(f"缺少输入：{p}，请先运行 train_ensemble.py")

    oof = pd.read_csv(oof_path)
    folds = pd.read_csv(cv_path)
    yt = oof["真实砂厚"].values.astype(float)
    yp = oof["预测砂厚"].values.astype(float)

    r2 = float(r2_score(yt, yp))
    rmse = float(np.sqrt(mean_squared_error(yt, yp)))
    mae = float(mean_absolute_error(yt, yp))

    yb = nearest_well_baseline(layer, oof)
    r2_b = float(r2_score(yt, yb))
    rmse_b = float(np.sqrt(mean_squared_error(yt, yb)))
    mae_b = float(mean_absolute_error(yt, yb))

    print(f"  本文方法：R2={r2:.3f} RMSE={rmse:.2f} MAE={mae:.2f}")
    print(f"  最近井基线：R2={r2_b:.3f} RMSE={rmse_b:.2f} MAE={mae_b:.2f}")

    # ---------- 图：parity + 分井误差 ----------
    fig, axes = plt.subplots(1, 2, figsize=(8.6, 4.0),
                             gridspec_kw={"width_ratios": [1, 1], "wspace": 0.28})

    ax = axes[0]
    lo = float(min(yt.min(), yp.min()))
    hi = float(max(yt.max(), yp.max()))
    pad = (hi - lo) * 0.08 + 1e-6
    ax.plot([lo - pad, hi + pad], [lo - pad, hi + pad], "k--", lw=0.9, label="1:1 线")
    for well, g in oof.groupby("井号"):
        ax.scatter(g["真实砂厚"], g["预测砂厚"], s=10, alpha=0.55,
                   label=str(well), linewidths=0)
    ax.set_xlabel("实测砂厚 (m)")
    ax.set_ylabel("预测砂厚 (m)")
    ax.set_title(f"({layer}) 留一井交叉验证（pooled）", fontsize=10)
    ax.text(0.04, 0.96, f"$R^2$ = {r2:.3f}\nRMSE = {rmse:.2f} m\nMAE  = {mae:.2f} m",
            transform=ax.transAxes, va="top", ha="left", fontsize=8.5,
            bbox=dict(boxstyle="round,pad=0.3", fc="white", ec="0.6", lw=0.6))
    ax.legend(fontsize=6.5, frameon=False, ncol=3, loc="upper center",
              bbox_to_anchor=(0.5, -0.16), handletextpad=0.4, columnspacing=0.9)
    ax.set_aspect("equal", adjustable="box")

    ax = axes[1]
    xpos = np.arange(len(folds))
    ax.bar(xpos, folds["RMSE"], color="#4C78A8", width=0.6, edgecolor="k", lw=0.4, label="RMSE")
    if "偏差" in folds.columns:
        ax.plot(xpos, folds["偏差"], "o-", color="darkorange", ms=3.5, lw=0.9, label="平均偏差")
    ax.axhline(rmse, color="crimson", ls="--", lw=1.0, label=f"总体 RMSE={rmse:.2f}")
    ax.axhline(0, color="0.4", lw=0.6)
    ax.set_xticks(xpos)
    ax.set_xticklabels(folds["验证井"], rotation=35, ha="right", fontsize=7)
    ax.set_ylabel("误差 (m)")
    ax.set_title("各井留出误差", fontsize=10)
    ax.legend(fontsize=6.5, frameon=False, loc="upper right")

    fig_dir = Path(CFG.FIG_DIR)
    fig_dir.mkdir(parents=True, exist_ok=True)
    png = fig_dir / f"{layer}_验证精度{CFG.OUT_SUFFIX}.png"
    fig.savefig(png)
    fig.savefig(png.with_suffix(".pdf"))
    plt.close(fig)

    return {
        "metrics": [
            {"层位": layer, "方法": "本项目集成MLP", "R2": r2, "RMSE": rmse, "MAE": mae,
             "n": len(yt)},
            {"层位": layer, "方法": "基线-最近邻井", "R2": r2_b, "RMSE": rmse_b, "MAE": mae_b,
             "n": len(yt)},
        ],
        "fig": png,
    }


def main(layers: list[str] | None = None) -> Path:
    """批量出图并汇总指标

    Args:
        layers: 层位列表，None 时用 config.LAYERS
    Returns:
        metrics.csv 路径
    """
    setup_fonts()
    layers = CFG.LAYERS if layers is None else layers
    rows = []

    for layer in layers:
        print(f"\n{'=' * 60}\n▶ 阶段10 精度与图件 | 层位 {layer}\n{'=' * 60}")
        res = plot_layer(layer)
        rows += res["metrics"]
        print(f"  📊 {res['fig']}")

    fig_dir = Path(CFG.FIG_DIR)
    fig_dir.mkdir(parents=True, exist_ok=True)
    out_csv = fig_dir / f"metrics{CFG.OUT_SUFFIX}.csv"
    df = pd.DataFrame(rows)
    df.to_csv(out_csv, index=False, encoding="utf-8-sig")
    print("\n===== 精度汇总 =====")
    print(df.round(3).to_string(index=False))
    print(f"  📄 {out_csv}")
    if CFG.TEST_MODE:
        print("⚠️ TEST_MODE=True：图件仅用于验证流程，正式成果请设 SAND_TEST_MODE=0 重跑。")
    return out_csv


if __name__ == "__main__":
    main()
