# -*- coding: utf-8 -*-
"""
阶段 8：集成 MLP 训练 + 井分组交叉验证
=====================================
功能：
    · MLPWithDropout      Linear → ReLU → Dropout → Linear(1)
    · train_model_tensors 全批张量训练，可用验证井做早停
    · fit_ensemble        训练 N 个不同种子的网络（deep ensemble）
    · predict_ensemble    取平均；predict_ensemble_std 取成员间标准差（不确定度）
    · save_model/load_model  权重 + 标准化参数 + 特征列 一体保存
    · 主流程：按井分组留一交叉验证（OOF）→ 全量重训 → 落盘

入参：
    layer: 层位名

出参：
    写文件 OUT_ROOT/<层位>/ensemble_models<suffix>.pt
    写文件 OUT_ROOT/<层位>/cv_report<suffix>.csv          ← 每折 RMSE/MAE/偏差
    写文件 OUT_ROOT/<层位>/oof_predictions<suffix>.csv    ← 供 report_metrics 画 parity
    返回  dict(模型, scaler, X_cols, feature_cols)

数据流：
    1) 读 virtual_samples.csv + selected_features.json，组装 X（坐标可选）/ y / 权重 / 井号；
    2) GroupKFold 按井切分，每折训练 CV_N_MODELS 个网络并用验证井早停，得到 OOF 预测；
    3) 全量数据固定轮数重训 N_MODELS 个网络 → 保存模型与指标。

注意：
    每折验证集只有一口井、标签恒定，折级 R² 无定义（记 NaN）；
    真正可看的汇总量是 pooled R² 与 RMSE / MAE / 偏差。
"""
from __future__ import annotations

import json
from pathlib import Path

import numpy as np
import pandas as pd
import torch
import torch.nn as nn
import torch.optim as optim
from sklearn.metrics import mean_absolute_error, mean_squared_error, r2_score
from sklearn.model_selection import GroupKFold
from sklearn.preprocessing import StandardScaler

import config as CFG

META_COLS = ["井号", "Well_X", "Well_Y", "Cand_X", "Cand_Y", "Angle",
             "环系数", "环半径m", CFG.LABEL_TARGET, "样本权重",
             "最近节点距离m", "IDW近邻数", "x", "y"]


# ======================================================================
# 1. 设备与网络
# ======================================================================
def resolve_device() -> torch.device:
    """按 config.DEVICE 选择设备，auto 时优先 CUDA

    Returns:
        torch.device
    """
    if CFG.DEVICE == "cpu":
        torch.set_num_threads(max(1, (torch.get_num_threads() or 4) - 1))
        print("💻 设备：CPU（config.DEVICE=cpu）")
        return torch.device("cpu")
    if torch.cuda.is_available():
        torch.backends.cudnn.benchmark = True
        print(f"🚀 设备：GPU {torch.cuda.get_device_name(0)} | torch {torch.__version__}")
        return torch.device("cuda")
    print("💻 未检测到 CUDA，退回 CPU")
    return torch.device("cpu")


DEVICE = resolve_device()


class MLPWithDropout(nn.Module):
    """两层 MLP + Dropout，输出单值（回归）"""

    def __init__(self, input_dim: int, hidden_dim: int, dropout_rate: float):
        super().__init__()
        self.net = nn.Sequential(
            nn.Linear(input_dim, hidden_dim),
            nn.ReLU(),
            nn.Dropout(dropout_rate),
            nn.Linear(hidden_dim, 1),
        )

    def forward(self, x):
        return self.net(x)


# ======================================================================
# 2. 训练与预测
# ======================================================================
def train_model_tensors(model: nn.Module, xb, yb, wb, epochs: int, lr: float,
                        patience: int, weight_decay: float, batch_size: int,
                        xv=None, yv=None) -> float:
    """训练单个网络

    Args:
        model:        待训练网络
        xb/yb/wb:     训练集张量（已标准化），形状 (n, d) / (n, 1) / (n, 1)
        epochs:       最大轮数
        lr:           学习率
        patience:     连续多少轮无改善就停
        weight_decay: L2 正则
        batch_size:   批大小（FULL_BATCH=True 时忽略）
        xv/yv:        验证集张量；给出时按验证损失早停
    Returns:
        最优监控损失（验证损失或训练损失）
    """
    opt = optim.Adam(model.parameters(), lr=lr, weight_decay=weight_decay)
    n = xb.shape[0]
    bs = n if CFG.FULL_BATCH else min(int(batch_size), n)
    best, best_state, stale = float("inf"), None, 0
    use_val = xv is not None

    for _ in range(epochs):
        model.train()
        perm = torch.randperm(n, device=DEVICE) if bs < n else None
        total, steps = 0.0, 0
        for i in range(0, n, bs):
            idx = perm[i:i + bs] if perm is not None else slice(i, i + bs)
            bx, by, bw = xb[idx], yb[idx], wb[idx]
            opt.zero_grad(set_to_none=True)
            err = (model(bx) - by).pow(2)
            loss = (err * bw).mean() if CFG.USE_SAMPLE_WEIGHT else err.mean()
            loss.backward()
            opt.step()
            total += loss.detach()          # 在设备上累积，避免每步同步
            steps += 1

        if use_val:
            model.eval()
            with torch.no_grad():
                monitor = float(((model(xv) - yv) ** 2).mean())
        else:
            monitor = float(total) / max(1, steps)

        if monitor < best - 1e-6:
            best = monitor
            best_state = {k: v.detach().clone() for k, v in model.state_dict().items()}
            stale = 0
        else:
            stale += 1
        if stale >= patience:
            break

    if best_state is not None:
        model.load_state_dict(best_state)
    return best


def fit_ensemble(X: np.ndarray, y: np.ndarray, n_models: int, w: np.ndarray | None = None,
                 seed0: int = CFG.SEED, params: dict | None = None,
                 epochs: int | None = None, patience: int | None = None,
                 groups: np.ndarray | None = None,
                 use_val_early_stop: bool = False, verbose: bool = False):
    """训练 n_models 个不同种子的网络

    Args:
        X/y:                 特征与标签（原始尺度）
        n_models:            集成规模
        w:                   样本权重，None 表示等权
        seed0:               起始随机种子
        params:              覆盖 config.MODEL_PARAMS（hidden_dim/dropout/lr/weight_decay）
        epochs/patience:     覆盖 config 默认值
        groups:              井号数组；配合 use_val_early_stop 划出验证井
        use_val_early_stop:  True 时按 groups 划 VAL_FRAC 的井做验证早停
        verbose:             是否打印每个网络的损失
    Returns:
        (模型列表, scaler_X, scaler_y)
    """
    p = {**CFG.MODEL_PARAMS, "batch_size": CFG.BATCH_SIZE, **(params or {})}
    epochs = CFG.EPOCHS if epochs is None else epochs
    patience = CFG.EARLY_STOP_PATIENCE if patience is None else patience

    w = np.ones(len(X)) if w is None else np.asarray(w, dtype=float)
    n = len(X)
    is_val = np.zeros(n, dtype=bool)
    if use_val_early_stop and CFG.VAL_FRAC > 0 and n >= 20:
        rng = np.random.default_rng(seed0)
        if groups is not None and len(np.unique(groups)) > 1:
            wells = np.unique(groups)
            n_val = max(1, int(round(len(wells) * CFG.VAL_FRAC)))
            n_val = min(n_val, len(wells) - 1)
            val_wells = rng.choice(wells, size=n_val, replace=False)
            is_val = np.isin(groups, val_wells)
        elif groups is None:
            is_val = rng.random(n) < CFG.VAL_FRAC
    tr = ~is_val

    # 标准化只在训练部分上 fit，避免验证集信息泄漏
    sx = StandardScaler().fit(X[tr])
    sy = StandardScaler().fit(y[tr].reshape(-1, 1))
    xb = torch.tensor(sx.transform(X[tr]), dtype=torch.float32, device=DEVICE)
    yb = torch.tensor(sy.transform(y[tr].reshape(-1, 1)), dtype=torch.float32, device=DEVICE)
    wb = torch.tensor(w[tr], dtype=torch.float32, device=DEVICE).view(-1, 1)

    xv = yv = None
    if is_val.any():
        xv = torch.tensor(sx.transform(X[is_val]), dtype=torch.float32, device=DEVICE)
        yv = torch.tensor(sy.transform(y[is_val].reshape(-1, 1)), dtype=torch.float32, device=DEVICE)

    models = []
    for i in range(n_models):
        torch.manual_seed(seed0 + i)
        m = MLPWithDropout(X.shape[1], p["hidden_dim"], p["dropout"]).to(DEVICE)
        loss = train_model_tensors(m, xb, yb, wb, epochs, p["lr"], patience,
                                   p["weight_decay"], p["batch_size"], xv=xv, yv=yv)
        models.append(m)
        if verbose:
            print(f"    model {i + 1}/{n_models} best_loss={loss:.5f}")
    return models, sx, sy


def _stack_predictions(models, sx, sy, X) -> torch.Tensor:
    """各成员在标准化尺度上的预测，形状 (n_models, n)"""
    xt = torch.tensor(sx.transform(X), dtype=torch.float32, device=DEVICE)
    preds = []
    for m in models:
        m.eval()
        with torch.no_grad():
            preds.append(m(xt).ravel())
    return torch.stack(preds)


def predict_ensemble(models, sx, sy, X: np.ndarray) -> np.ndarray:
    """集成预测（成员平均，已反标准化到米）

    Args:
        models:  网络列表
        sx/sy:   标准化器
        X:       特征矩阵（原始尺度）
    Returns:
        一维预测数组
    """
    pred = _stack_predictions(models, sx, sy, X).mean(dim=0).cpu().numpy()
    return sy.inverse_transform(pred.reshape(-1, 1)).ravel()


def predict_ensemble_std(models, sx, sy, X: np.ndarray) -> np.ndarray:
    """集成不确定度（成员间标准差，已换算到米）

    Args:
        同 predict_ensemble
    Returns:
        一维标准差数组；成员越多、分歧越大，值越大
    """
    stacked = _stack_predictions(models, sx, sy, X)
    return stacked.std(dim=0).cpu().numpy().ravel() * float(sy.scale_[0])


# ======================================================================
# 3. 模型存取
# ======================================================================
def save_model(path: Path, models, sx, sy, X_cols: list[str], feature_cols: list[str],
               params: dict, extra: dict | None = None) -> Path:
    """保存集成模型（权重 + 标准化参数 + 特征顺序）

    Args:
        path:         输出 .pt 路径
        models:       网络列表
        sx/sy:        标准化器
        X_cols:       模型输入列顺序（预测时必须一致）
        feature_cols: 其中的属性列（非坐标）
        params:       网络结构参数
        extra:        额外元信息（如 CV 指标）
    Returns:
        输出路径
    """
    payload = {
        "state_dicts": [m.state_dict() for m in models],
        "scaler_X": {"mean": sx.mean_.tolist(), "scale": sx.scale_.tolist()},
        "scaler_y": {"mean": sy.mean_.tolist(), "scale": sy.scale_.tolist()},
        "X_cols": X_cols,
        "feature_cols": feature_cols,
        "target_col": CFG.LABEL_TARGET,
        "hidden_dim": params["hidden_dim"],
        "dropout": params["dropout"],
        "n_models": len(models),
        "test_mode": CFG.TEST_MODE,
    }
    payload.update(extra or {})
    path.parent.mkdir(parents=True, exist_ok=True)
    torch.save(payload, path)
    return path


def load_model(path: Path):
    """读回集成模型

    Args:
        path: save_model 写出的 .pt
    Returns:
        (models, sx, sy, X_cols, feature_cols, meta)
    """
    payload = torch.load(path, map_location=DEVICE, weights_only=False)
    sx = StandardScaler()
    sx.mean_ = np.array(payload["scaler_X"]["mean"])
    sx.scale_ = np.array(payload["scaler_X"]["scale"])
    sx.var_ = sx.scale_ ** 2
    sx.n_features_in_ = len(sx.mean_)

    sy = StandardScaler()
    sy.mean_ = np.array(payload["scaler_y"]["mean"])
    sy.scale_ = np.array(payload["scaler_y"]["scale"])
    sy.var_ = sy.scale_ ** 2
    sy.n_features_in_ = 1

    models = []
    for sd in payload["state_dicts"]:
        m = MLPWithDropout(len(payload["X_cols"]), payload["hidden_dim"], payload["dropout"])
        m.load_state_dict(sd)
        m.to(DEVICE)
        m.eval()
        models.append(m)
    return models, sx, sy, payload["X_cols"], payload["feature_cols"], payload


# ======================================================================
# 4. 数据集组装（供训练/调参共用）
# ======================================================================
def load_dataset(layer: str, use_selected: bool | None = None) -> dict:
    """读取虚拟样本并组装训练所需数组

    Args:
        layer:        层位名
        use_selected: 是否只用入选属性；None 时取 config.SELECTED_ONLY
    Returns:
        dict(X, y, w, groups, X_cols, feature_cols, df)
    Raises:
        FileNotFoundError: virtual_samples.csv 缺失
    """
    path = Path(CFG.OUT_ROOT) / layer / "virtual_samples.csv"
    if not path.is_file():
        raise FileNotFoundError(f"{path} 不存在，请先运行 generate_virtual_samples.py")

    df = pd.read_csv(path)
    attr_cols = [c for c in df.columns if c not in META_COLS]

    use_selected = CFG.SELECTED_ONLY if use_selected is None else use_selected
    sel_path = Path(CFG.OUT_ROOT) / layer / "selected_features.json"
    if use_selected and sel_path.is_file():
        with open(sel_path, encoding="utf-8") as f:
            feature_cols = [c for c in json.load(f)["selected"] if c in attr_cols]
    else:
        feature_cols = attr_cols
    feature_cols = feature_cols or attr_cols

    X_cols = (["x", "y"] if CFG.USE_XY_FEATURES else []) + feature_cols
    return {
        "df": df,
        "X": df[X_cols].values.astype(float),
        "y": df[CFG.LABEL_TARGET].values.astype(float),
        "w": df["样本权重"].values.astype(float),
        "groups": df["井号"].values,
        "X_cols": X_cols,
        "feature_cols": feature_cols,
    }


# ======================================================================
# 5. 主流程
# ======================================================================
def train_layer(layer: str, params: dict | None = None) -> dict:
    """训练某层位：留一井 CV + 全量重训

    Args:
        layer:  层位名
        params: 网络结构参数覆盖（调参脚本会传入）
    Returns:
        dict(models, sx, sy, X_cols, feature_cols, cv_pooled, cv_folds)
    """
    data = load_dataset(layer)
    X, y, w, groups = data["X"], data["y"], data["w"], data["groups"]
    print(f"  样本 {len(X)} 行 | 井 {len(np.unique(groups))} 口 | 特征 {data['X_cols']}")

    # ---------- 留一井交叉验证 ----------
    n_splits = min(len(np.unique(groups)), 6)
    gkf = GroupKFold(n_splits=n_splits)
    folds, oof = [], []
    for k, (tr, te) in enumerate(gkf.split(X, y, groups), 1):
        models, sx, sy = fit_ensemble(X[tr], y[tr], CFG.CV_N_MODELS, w[tr],
                                      groups=groups[tr], use_val_early_stop=True)
        pred = predict_ensemble(models, sx, sy, X[te])
        oof.append(pd.DataFrame({"井号": groups[te], "真实砂厚": y[te], "预测砂厚": pred}))
        # 单井验证集标签恒定 → 该折 R² 无定义，记 NaN
        r2_fold = (r2_score(y[te], pred)
                   if len(te) > 1 and np.std(y[te]) > 1e-12 else np.nan)
        folds.append({"折": k, "验证井": ",".join(sorted(set(groups[te]))),
                      "n_train": len(tr), "n_test": len(te), "R2": r2_fold,
                      "RMSE": float(np.sqrt(mean_squared_error(y[te], pred))),
                      "MAE": float(mean_absolute_error(y[te], pred)),
                      "偏差": float(np.mean(pred - y[te]))})
        print(f"  折{k}: 验证井={folds[-1]['验证井']:<12s} RMSE={folds[-1]['RMSE']:7.2f} "
              f"MAE={folds[-1]['MAE']:6.2f} 偏差={folds[-1]['偏差']:+6.2f}")

    df_cv = pd.DataFrame(folds)
    df_oof = pd.concat(oof, ignore_index=True)
    pooled = {
        "R2": float(r2_score(df_oof["真实砂厚"], df_oof["预测砂厚"])),
        "RMSE": float(np.sqrt(mean_squared_error(df_oof["真实砂厚"], df_oof["预测砂厚"]))),
        "MAE": float(mean_absolute_error(df_oof["真实砂厚"], df_oof["预测砂厚"])),
    }
    print(f"  ▶ 汇总(留一井 OOF): R2={pooled['R2']:.3f} RMSE={pooled['RMSE']:.2f} "
          f"MAE={pooled['MAE']:.2f} | 折RMSE均值={df_cv['RMSE'].mean():.2f}")
    print("     注：单井验证集标签恒定，折级 R² 不适用，看 pooled 与 RMSE/偏差")

    # ---------- 全量重训 ----------
    p = {**CFG.MODEL_PARAMS, "batch_size": CFG.BATCH_SIZE, **(params or {})}
    models, sx, sy = fit_ensemble(X, y, CFG.N_MODELS, w, params=p,
                                  patience=CFG.EPOCHS, use_val_early_stop=False)
    y_fit = predict_ensemble(models, sx, sy, X)
    print(f"  ✅ 最终集成训练集拟合 R2={r2_score(y, y_fit):.3f} "
          f"RMSE={np.sqrt(mean_squared_error(y, y_fit)):.2f}（仅自检）")

    return {"models": models, "sx": sx, "sy": sy,
            "X_cols": data["X_cols"], "feature_cols": data["feature_cols"],
            "df": data["df"], "cv_pooled": pooled, "cv_folds": df_cv, "oof": df_oof,
            "params": p}


def main(layers: list[str] | None = None) -> dict[str, Path]:
    """批量训练各层位并落盘

    Args:
        layers: 层位列表，None 时用 config.LAYERS
    Returns:
        {层位: 模型路径}
    """
    layers = CFG.LAYERS if layers is None else layers
    out_paths: dict[str, Path] = {}

    for layer in layers:
        print(f"\n{'=' * 60}\n▶ 阶段8 训练集成模型 | 层位 {layer}\n{'=' * 60}")
        res = train_layer(layer)
        layer_dir = Path(CFG.OUT_ROOT) / layer

        df_cv = res["cv_folds"]
        df_cv.to_csv(layer_dir / f"cv_report{CFG.OUT_SUFFIX}.csv",
                     index=False, encoding="utf-8-sig")
        res["oof"].to_csv(layer_dir / f"oof_predictions{CFG.OUT_SUFFIX}.csv",
                          index=False, encoding="utf-8-sig")
        model_path = save_model(
            layer_dir / f"ensemble_models{CFG.OUT_SUFFIX}.pt",
            res["models"], res["sx"], res["sy"], res["X_cols"], res["feature_cols"],
            res["params"],
            extra={"cv_pooled": res["cv_pooled"],
                   "cv_folds": df_cv.to_dict(orient="records")},
        )
        print(f"  📄 {layer_dir / f'cv_report{CFG.OUT_SUFFIX}.csv'}")
        print(f"  📄 {model_path}")
        out_paths[layer] = model_path

    return out_paths


if __name__ == "__main__":
    main()
