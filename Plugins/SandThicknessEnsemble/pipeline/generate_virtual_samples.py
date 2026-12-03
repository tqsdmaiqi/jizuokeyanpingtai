# -*- coding: utf-8 -*-
"""
阶段 7：多尺度环虚拟样本生成 + IDW 取属性
=========================================
功能：
    井太少时，以每口井为圆心生成多尺度环状候选点（0.5R / 1R / 1.5R，每环每 15° 一点），
    用 IDW 从属性网格插值出候选点的属性，作为「空间抖动后的样本」摊开使用。
    环半径支持自适应：换一个半径函数即可（见 RADIUS_FUNCS）。

入参：
    layer: 层位名

出参：
    写文件 OUT_ROOT/<层位>/virtual_samples.csv
    返回  DataFrame（井号, Well_X/Y, Cand_X/Y, Angle, 环系数, 环半径m,
                     砂厚, 样本权重, 属性列..., 最近节点距离m, IDW近邻数, x, y）

数据流：
    1) 读 train_samples.csv（井点 + 属性）与 merged/attributes_clean.csv（属性网格）；
    2) 生点：按井 → 环 → 方位角，半径可来自 fixed_radius_func 或 well_spacing_radius_func；
    3) 去重（KDTree 半径判定）→ 包围盒过滤 → IDW 插值 → 空洞剔除 → 落盘。

注意：
    · Well_X/Well_Y/Angle 只作溯源记录，**不进模型特征**（否则模型能认出是哪口井）；
    · 同一口井的候选点共用井点砂厚标签，验证必须按井分组（见 train_ensemble.py）。
"""
from __future__ import annotations

from pathlib import Path
from typing import Callable

import numpy as np
import pandas as pd
from scipy.spatial import cKDTree

import config as CFG

# ---------------------- 自适应半径接口 ----------------------
RadiusFunc = Callable[[pd.Series, float], float]


def fixed_radius_func(well_row: pd.Series, base_radius: float) -> float:
    """固定半径：所有井同半径（默认策略）

    Args:
        well_row:    井点记录（含 井号/x/y）
        base_radius: 基础半径(m)
    Returns:
        该井实际使用的环基础半径(m)
    """
    return float(base_radius)


def make_well_spacing_radius_func(df_wells: pd.DataFrame,
                                  cap: float | None = None) -> RadiusFunc:
    """自适应策略示例：半径 = 到最近邻井距离的一半

    Args:
        df_wells: 全部井点（用于计算井间距）
        cap:      半径上限(m)，None 表示不设上限
    Returns:
        满足 RadiusFunc 签名的函数；后续想按砂厚/相干/井控程度自适应，写同签名函数替换即可
    """
    def _func(well_row: pd.Series, base_radius: float) -> float:
        others = df_wells[df_wells["井号"] != well_row["井号"]]
        if len(others) == 0:
            return float(base_radius)
        dmin = float(np.hypot(others["x"] - well_row["x"], others["y"] - well_row["y"]).min())
        radius = 0.5 * dmin
        if cap is not None:
            radius = min(radius, cap)
        return float(max(radius, 1.0))
    return _func


RADIUS_FUNCS: dict[str, Callable[[pd.DataFrame], RadiusFunc]] = {
    "fixed": lambda df_wells: fixed_radius_func,
    "well_spacing": lambda df_wells: make_well_spacing_radius_func(df_wells, cap=200.0),
}


# ---------------------- 生点 ----------------------
def generate_candidate_points(df_wells: pd.DataFrame, radius_func: RadiusFunc,
                              base_radius: float = CFG.RADIUS_BASE,
                              ring_scales: tuple[float, ...] = CFG.RING_SCALES,
                              angle_step: float = CFG.ANGLE_STEP,
                              weight_decay: float = CFG.RING_WEIGHT_DECAY
                              ) -> tuple[pd.DataFrame, int]:
    """多尺度环生成候选点

    Args:
        df_wells:     井点表（含 井号/x/y/砂厚）
        radius_func:  井级半径函数
        base_radius:  基础半径(m)
        ring_scales:  环系数元组，如 (0.5, 1.0, 1.5)
        angle_step:   方位角步长(度)
        weight_decay: 样本权重衰减系数
    Returns:
        (候选点表, 因去重被丢弃的数量)
    """
    angles = np.arange(0.0, 360.0, angle_step)
    s_min = min(ring_scales)
    rows = []

    for _, w in df_wells.iterrows():
        x0, y0 = float(w["x"]), float(w["y"])
        r_base = float(radius_func(w, base_radius))
        for s in ring_scales:
            r = r_base * s
            wgt = float(np.exp(-weight_decay * (s - s_min)))
            for a in angles:
                rad = np.radians(a)
                rows.append({
                    "井号": w["井号"],
                    "Well_X": x0, "Well_Y": y0,
                    "Cand_X": x0 + r * np.cos(rad),
                    "Cand_Y": y0 + r * np.sin(rad),
                    "Angle": float(a),
                    "环系数": float(s),
                    "环半径m": round(float(r), 2),
                    CFG.LABEL_TARGET: float(w[CFG.LABEL_TARGET]),
                    "样本权重": round(wgt, 4),
                })

    cand = pd.DataFrame(rows)
    before = len(cand)
    # 不同井的环可能相交：用 KDTree 找 MIN_SPACING_M 内的重复点，只在不同井之间去重
    # （同一环上相邻方位角的点本来就靠得近，不能当重复点删）
    cand = cand.sort_values(["样本权重", "环半径m"], ascending=[False, True]).reset_index(drop=True)
    wells_of = cand["井号"].values
    wells_of = cand["井号"].values
    tree = cKDTree(cand[["Cand_X", "Cand_Y"]].values)
    drop: set[int] = set()
    for a_i, b_i in tree.query_pairs(r=CFG.MIN_SPACING_M, output_type="ndarray"):
        if a_i in drop or b_i in drop:
            continue
        if wells_of[a_i] == wells_of[b_i]:      # 同一口井内部不去重
            continue
        if wells_of[a_i] == wells_of[b_i]:      # 同一口井内部不去重（同环相邻方位角本就靠得近）
            continue
        drop.add(int(b_i))
    if drop:
        cand = cand.drop(index=list(drop)).reset_index(drop=True)
    cand = cand.sort_values(["井号", "环系数", "Angle"]).reset_index(drop=True)
    return cand, before - len(cand)


# ---------------------- IDW 取属性 ----------------------
def extract_by_idw(df_grid: pd.DataFrame, df_cand: pd.DataFrame,
                   feature_cols: list[str]) -> pd.DataFrame:
    """用 k 个最近网格节点做反距离加权插值

    Args:
        df_grid:      属性网格长表（含 x/y 与属性列）
        df_cand:      候选点表（含 Cand_X/Cand_Y）
        feature_cols: 需要插值的属性列
    Returns:
        df_cand 的副本，追加属性列、最近节点距离m、IDW近邻数
    """
    tree = cKDTree(df_grid[["x", "y"]].values)
    vals_all = df_grid[feature_cols].values.astype(float)
    kk = int(min(CFG.K_SEARCH, len(df_grid)))

    dists, idxs = tree.query(df_cand[["Cand_X", "Cand_Y"]].values, k=kk)
    if kk == 1:                                   # k=1 时二维化，统一处理
        dists, idxs = dists[:, None], idxs[:, None]

    out = np.full((len(df_cand), len(feature_cols)), np.nan)
    for n in range(len(df_cand)):
        d = np.maximum(dists[n], 1e-8)            # 防止候选点正好压在节点上除零
        v = vals_all[idxs[n]]
        ok = ~np.isnan(v).any(axis=1)             # 只用全部属性都有效的近邻
        if not ok.any():
            continue
        w = 1.0 / d[ok] ** CFG.IDW_POWER
        w /= w.sum()
        out[n] = np.average(v[ok], axis=0, weights=w)

    res = df_cand.copy()
    for i, col in enumerate(feature_cols):
        res[col] = out[:, i]
    res["最近节点距离m"] = np.round(dists[:, 0], 2)
    res["IDW近邻数"] = kk
    return res


# ---------------------- 主流程 ----------------------
def build_layer(layer: str, feature_cols: list[str] | None = None) -> pd.DataFrame:
    """生成某层位的虚拟样本

    Args:
        layer:        层位名
        feature_cols: 参与插值的属性列；None 时读 selected_features.json
    Returns:
        虚拟样本 DataFrame
    Raises:
        FileNotFoundError: 上游文件缺失
    """
    grid_path = Path(CFG.OUT_ROOT) / layer / "merged" / "attributes_clean.csv"
    sample_path = Path(CFG.OUT_ROOT) / layer / f"train_samples{CFG.OUT_SUFFIX}.csv"
    for p in (grid_path, sample_path):
        if not p.is_file():
            raise FileNotFoundError(f"缺少输入：{p}")

    df_grid = pd.read_csv(grid_path)
    wells = pd.read_csv(sample_path).dropna(subset=[CFG.LABEL_TARGET])
    attr_all = [c for c in df_grid.columns if c not in CFG.KEY_COLS]

    if feature_cols is None:
        sel_path = Path(CFG.OUT_ROOT) / layer / "selected_features.json"
        if CFG.SELECTED_ONLY and sel_path.is_file():
            import json
            with open(sel_path, encoding="utf-8") as f:
                feature_cols = [c for c in json.load(f)["selected"] if c in attr_all]
        else:
            feature_cols = attr_all
    print(f"  井数={len(wells)} | 特征列={feature_cols} | 半径模式={CFG.RADIUS_MODE}")

    radius_func = RADIUS_FUNCS[CFG.RADIUS_MODE](wells)
    cand, n_dup = generate_candidate_points(wells, radius_func)
    print(f"  候选点 {len(cand)}（去重丢弃 {n_dup}）| 环系数={tuple(CFG.RING_SCALES)} "
          f"| 每环 {int(360 / CFG.ANGLE_STEP)} 个方位")

    # ① 包围盒过滤
    xmin, xmax = df_grid["x"].min(), df_grid["x"].max()
    ymin, ymax = df_grid["y"].min(), df_grid["y"].max()
    inside = cand["Cand_X"].between(xmin, xmax) & cand["Cand_Y"].between(ymin, ymax)
    if (~inside).any():
        print(f"  ⚠️ 超出网格包围盒，剔除 {int((~inside).sum())} 个")
    cand = cand[inside].reset_index(drop=True)

    # ② IDW 插值
    cand = extract_by_idw(df_grid, cand, feature_cols)

    # ③ 空洞 / 插值失败剔除
    bad_dist = cand["最近节点距离m"] > CFG.MAX_NEIGHBOR_DIST_M
    bad_nan = cand[feature_cols].isna().any(axis=1)
    bad = bad_dist | bad_nan
    if bad.any():
        print(f"  ⚠️ 空洞/插值失败剔除 {int(bad.sum())} 个"
              f"（距离>{CFG.MAX_NEIGHBOR_DIST_M:g}m: {int(bad_dist.sum())}，"
              f"属性 NaN: {int(bad_nan.sum())}）")
    cand = cand[~bad].reset_index(drop=True)
    if cand.empty:
        raise ValueError("没有有效候选点，请检查 RADIUS / 井位 / 属性网格坐标")

    cand["x"], cand["y"] = cand["Cand_X"], cand["Cand_Y"]
    print(f"  ✅ 虚拟样本 {len(cand)} 行 | 覆盖井数={cand['井号'].nunique()} | "
          f"环分布={cand['环系数'].value_counts().sort_index().to_dict()}")
    return cand


def main(layers: list[str] | None = None) -> dict[str, Path]:
    """批量生成虚拟样本并落盘

    Args:
        layers: 层位列表，None 时用 config.LAYERS
    Returns:
        {层位: 输出路径}
    """
    layers = CFG.LAYERS if layers is None else layers
    out_paths: dict[str, Path] = {}
    for layer in layers:
        print(f"\n{'=' * 60}\n▶ 阶段7 虚拟样本 | 层位 {layer}\n{'=' * 60}")
        cand = build_layer(layer)
        out_path = Path(CFG.OUT_ROOT) / layer / "virtual_samples.csv"
        cand.to_csv(out_path, index=False, encoding="utf-8-sig")
        print(f"  📄 {out_path}")
        out_paths[layer] = out_path
    return out_paths


if __name__ == "__main__":
    main()
