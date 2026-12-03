# -*- coding: utf-8 -*-
"""
阶段 9：超参数随机搜索
=====================
功能：
    在 config.SEARCH_SPACE 里随机采样 N_TRIALS 组超参，每组用**与交付同构**的
    井分组交叉验证打分（每折 CV_N_MODELS 个网络的集成、多个随机种子取平均），
    按 pooled RMSE 升序排序取最优；可选地用最优参数重训并保存。

入参：
    layer: 层位名

出参：
    写文件 OUT_ROOT/<层位>/hparam_search<suffix>.csv
    写文件 OUT_ROOT/<层位>/best_params<suffix>.json
    写文件 OUT_ROOT/<层位>/ensemble_models_best<suffix>.pt（RETRAIN_WITH_BEST=True 时）
    返回  最优参数字典

数据流：
    1) train_ensemble.load_dataset 组装 X / y / 权重 / 井号；
    2) 逐 trial：多个种子 × 每折集成 → OOF 预测 → 算 R² / RMSE；
    3) 排序取最优 → 可选重训 → 落盘。
说明：
    batch_size 不参与搜索：FULL_BATCH=True 时它不生效，放进搜索只会产生假维度。
"""
from __future__ import annotations

import json
import random
from pathlib import Path

import numpy as np
import pandas as pd
from sklearn.metrics import mean_squared_error, r2_score
from sklearn.model_selection import GroupKFold

import config as CFG
import train_ensemble as TE


def evaluate_params(params: dict, data: dict) -> tuple[float, float, float]:
    """用井分组 CV 评价一组超参

    Args:
        params: 超参字典（hidden_dim/dropout/lr/weight_decay）
        data:   train_ensemble.load_dataset 的返回值
    Returns:
        (OOF_R2, OOF_RMSE, 折RMSE均值)
    """
    X, y, w, groups = data["X"], data["y"], data["w"], data["groups"]
    split = list(GroupKFold(n_splits=min(len(np.unique(groups)), 6)).split(X, y, groups))

    preds, fold_rmse = [], []
    for seed in CFG.SEARCH_SEEDS:
        pred = np.zeros_like(y)
        for tr, te in split:
            models, sx, sy = TE.fit_ensemble(
                X[tr], y[tr], CFG.CV_N_MODELS, w[tr], seed0=seed, params=params,
                epochs=CFG.SEARCH_EPOCHS, patience=CFG.SEARCH_PATIENCE,
                groups=groups[tr], use_val_early_stop=True)
            pred[te] = TE.predict_ensemble(models, sx, sy, X[te])
            fold_rmse.append(float(np.sqrt(mean_squared_error(y[te], pred[te]))))
        preds.append(pred)

    pred_mean = np.mean(preds, axis=0)
    return (float(r2_score(y, pred_mean)),
            float(np.sqrt(mean_squared_error(y, pred_mean))),
            float(np.mean(fold_rmse)))


def tune_layer(layer: str) -> dict:
    """对某层位做超参搜索，必要时用最优参数重训

    Args:
        layer: 层位名
    Returns:
        最优参数字典
    """
    data = TE.load_dataset(layer)
    print(f"  搜索 {CFG.N_TRIALS} 组 × {min(len(np.unique(data['groups'])), 6)} 折 × "
          f"{len(CFG.SEARCH_SEEDS)} 种子 × {CFG.CV_N_MODELS} 网络 | 设备={TE.DEVICE.type}")

    rng = random.Random(CFG.SEED)
    trials = []
    for i in range(CFG.N_TRIALS):
        p = {k: rng.choice(v) for k, v in CFG.SEARCH_SPACE.items()}
        r2, rmse, rmse_fold = evaluate_params(p, data)
        trials.append({**p, "R2": r2, "RMSE": rmse, "RMSE_fold_mean": rmse_fold})
        print(f"  [{i + 1}/{CFG.N_TRIALS}] hidden={p['hidden_dim']:<3d} dropout={p['dropout']:<4} "
              f"lr={p['lr']:<6} wd={p['weight_decay']:<6} → R2={r2:>7.3f} RMSE={rmse:6.2f}")

    df_try = pd.DataFrame(trials).sort_values("RMSE").reset_index(drop=True)
    best = df_try.iloc[0]
    best_params = {k: (int(best[k]) if k == "hidden_dim" else float(best[k]))
                   for k in CFG.SEARCH_SPACE}
    print(f"  ★ 最优：{best_params}")
    print(df_try.head(5).round(4).to_string(index=False))

    layer_dir = Path(CFG.OUT_ROOT) / layer
    df_try.to_csv(layer_dir / f"hparam_search{CFG.OUT_SUFFIX}.csv",
                  index=False, encoding="utf-8-sig")
    with open(layer_dir / f"best_params{CFG.OUT_SUFFIX}.json", "w", encoding="utf-8") as f:
        json.dump({"layer": layer, "best_params": best_params,
                   "cv": {"R2": float(best["R2"]), "RMSE": float(best["RMSE"]),
                          "RMSE_fold_mean": float(best["RMSE_fold_mean"])}},
                  f, ensure_ascii=False, indent=2)

    if CFG.RETRAIN_WITH_BEST:
        print(f"  用最优参数重训 {CFG.N_MODELS} 个网络（全量数据、{CFG.EPOCHS} 轮）...")
        models, sx, sy = TE.fit_ensemble(data["X"], data["y"], CFG.N_MODELS, data["w"],
                                         params=best_params, patience=CFG.EPOCHS,
                                         use_val_early_stop=False)
        pred = TE.predict_ensemble(models, sx, sy, data["X"])
        print(f"  ✅ 训练集拟合 R2={r2_score(data['y'], pred):.3f}（仅自检）")
        TE.save_model(layer_dir / f"ensemble_models_best{CFG.OUT_SUFFIX}.pt",
                      models, sx, sy, data["X_cols"], data["feature_cols"], best_params,
                      extra={"cv_pooled": {"R2": float(best["R2"]), "RMSE": float(best["RMSE"])},
                             "best_params": best_params})

    return best_params


def main(layers: list[str] | None = None) -> dict[str, dict]:
    """批量调参

    Args:
        layers: 层位列表，None 时用 config.LAYERS
    Returns:
        {层位: 最优参数}
    """
    layers = CFG.LAYERS if layers is None else layers
    result: dict[str, dict] = {}

    for layer in layers:
        print(f"\n{'=' * 60}\n▶ 阶段9 超参搜索 | 层位 {layer}\n{'=' * 60}")
        result[layer] = tune_layer(layer)

    print("\n===== 超参搜索汇总 =====")
    for layer, p in result.items():
        print(f"  {layer}: {p}")
    return result


if __name__ == "__main__":
    main()
