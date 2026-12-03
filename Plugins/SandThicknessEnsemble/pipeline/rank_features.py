# -*- coding: utf-8 -*-
"""
阶段 6：属性相关性排序 + 特征筛选
================================
功能：
    用三种互补指标评价每个属性与砂厚的关联强度：
        · Pearson  线性相关，看 |r|
        · Kendall  秩相关，对非线性单调关系更稳健
        · 互信息   能捕捉任意非线性依赖
    三者各自排名（1 = 最强）后取平均秩排序，选出前 TOP_K。
    样本量不足（n < MIN_SAMPLES_FOR_SELECTION）或候选属性不足时**不剪枝**，
    因为小样本的相关系数本身就是噪声。

入参：
    layer: 层位名

出参：
    写文件 OUT_ROOT/<层位>/feature_scores.csv          ← 全部指标与排名
    写文件 OUT_ROOT/<层位>/selected_features.json      ← 入选属性列表（供后续脚本读取）
    返回  (指标表, 入选属性列表)

数据流：
    1) 读 train_samples.csv；
    2) 逐属性算 Pearson / Kendall / MI → 排名 → 平均秩排序；
    3) 按规则定 k，落盘指标表与入选列表。
"""
from __future__ import annotations

import json
from pathlib import Path

import numpy as np
import pandas as pd
from scipy.stats import kendalltau, pearsonr
from sklearn.feature_selection import mutual_info_regression

import config as CFG

META_COLS = ["井号", "层位", "x", "y", CFG.LABEL_TARGET,
             "网格x", "网格y", "匹配距离m", "匹配方式"]


def score_layer(layer: str) -> tuple[pd.DataFrame, list[str]]:
    """计算某层位各属性的相关性与互信息

    Args:
        layer: 层位名
    Returns:
        (指标表, 入选属性列表)
    Raises:
        FileNotFoundError: 训练表不存在（需先跑 extract_well_samples.py）
    """
    path = Path(CFG.OUT_ROOT) / layer / f"train_samples{CFG.OUT_SUFFIX}.csv"
    if not path.is_file():
        raise FileNotFoundError(f"{path} 不存在，请先运行 extract_well_samples.py")

    samples = pd.read_csv(path)
    attr_cols = [c for c in samples.columns if c not in META_COLS]
    data = samples.dropna(subset=attr_cols + [CFG.LABEL_TARGET]).reset_index(drop=True)
    n = len(data)
    print(f"  样本数 n={n} | 候选属性 {len(attr_cols)} 个：{attr_cols}")

    y = data[CFG.LABEL_TARGET].values.astype(float)
    X = data[attr_cols].values.astype(float)

    if n > CFG.MI_N_NEIGHBORS:
        mi = mutual_info_regression(X, y, n_neighbors=CFG.MI_N_NEIGHBORS,
                                    random_state=CFG.MI_RANDOM_STATE)
    else:
        mi = np.full(len(attr_cols), np.nan)
        print("  ⚠️ 样本太少，互信息无法估计，置为 NaN")

    rows = []
    for k, col in enumerate(attr_cols):
        col_v = X[:, k]
        if n < 3 or np.nanstd(col_v) == 0:
            r_p = tau = p_p = p_k = np.nan
        else:
            r_p, p_p = pearsonr(col_v, y)
            tau, p_k = kendalltau(col_v, y)
        rows.append({"属性": col, "pearson": r_p, "pearson_p": p_p,
                     "kendall": tau, "kendall_p": p_k,
                     "mi": float(mi[k]) if np.ndim(mi) else np.nan})

    df_s = pd.DataFrame(rows)
    df_s["|pearson|"] = df_s["pearson"].abs()
    df_s["|kendall|"] = df_s["kendall"].abs()
    df_s["秩_pearson"] = df_s["|pearson|"].rank(ascending=False, method="min")
    df_s["秩_kendall"] = df_s["|kendall|"].rank(ascending=False, method="min")
    df_s["秩_mi"] = df_s["mi"].rank(ascending=False, method="min")
    df_s["平均秩"] = df_s[["秩_pearson", "秩_kendall", "秩_mi"]].mean(axis=1)
    df_s = df_s.sort_values("平均秩").reset_index(drop=True)

    # 候选太少 / 样本太少时，排序就是噪声 → 全部保留
    if len(df_s) <= CFG.TOP_K:
        print(f"  ⚠️ 候选 {len(df_s)} ≤ TOP_K={CFG.TOP_K}，不做剪枝")
        k = len(df_s)
    elif n < CFG.MIN_SAMPLES_FOR_SELECTION:
        print(f"  ⚠️ 样本 n={n} < {CFG.MIN_SAMPLES_FOR_SELECTION}，相关不可信，不做剪枝")
        k = len(df_s)
    else:
        k = CFG.TOP_K

    df_s["是否入选"] = ["是" if i < k else "" for i in range(len(df_s))]
    selected = df_s["属性"].head(k).tolist()

    show = ["属性", "pearson", "pearson_p", "kendall", "kendall_p", "mi", "平均秩", "是否入选"]
    print(df_s[show].round(4).to_string(index=False))
    print(f"  ✅ 入选特征（{k} 个）：{selected}")
    return df_s, selected


def main(layers: list[str] | None = None) -> dict[str, list[str]]:
    """批量做特征筛选

    Args:
        layers: 层位列表，None 时用 config.LAYERS
    Returns:
        {层位: 入选属性列表}
    """
    layers = CFG.LAYERS if layers is None else layers
    result: dict[str, list[str]] = {}

    for layer in layers:
        print(f"\n{'=' * 60}\n▶ 阶段6 特征筛选 | 层位 {layer}\n{'=' * 60}")
        df_s, selected = score_layer(layer)

        out_dir = Path(CFG.OUT_ROOT) / layer
        df_s.to_csv(out_dir / "feature_scores.csv", index=False, encoding="utf-8-sig")
        with open(out_dir / "selected_features.json", "w", encoding="utf-8") as f:
            json.dump({"layer": layer, "selected": selected,
                       "n_samples": int(len(df_s))}, f, ensure_ascii=False, indent=2)
        print(f"  📄 {out_dir / 'feature_scores.csv'}")
        print(f"  📄 {out_dir / 'selected_features.json'}")
        result[layer] = selected

    return result


if __name__ == "__main__":
    main()
