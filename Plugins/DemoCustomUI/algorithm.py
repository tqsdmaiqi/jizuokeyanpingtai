"""自定义界面示例插件：普通最小二乘线性回归。

这个插件的目的不是提供新算法，而是演示「插件自带 WPF 界面」的完整写法：
界面类库（UI/ 目录下的 .NET 类库）只负责画控件和收集输入，
真正的执行、日志、进度、取消全部由基座的统一运行管线完成。

科学说明
--------
模型：y = X w + b，用最小二乘求解 w、b，目标是最小化残差平方和
      ||y - Xw - b||^2（fit_intercept=False 时 b = 0）。
假设：特征与目标近似线性关系；特征间不存在严重共线性（否则 w 不稳定）。
局限：对非线性关系、强异常值、量纲差异极大的特征都较弱；
      本示例不做标准化，仅按训练集比例随机划分后直接拟合。
数据来源：调用方通过 inputs["data"]["path"] 指定的表格。
"""

import json

import numpy as np


def _read_table(path):
    """读表格。基座已按扩展名选择读取方式，这里只处理 csv / excel 两类。"""
    import os

    ext = os.path.splitext(path)[1].lower()
    if ext in (".xlsx", ".xls"):
        import pandas as pd

        return pd.read_excel(path)
    import pandas as pd

    return pd.read_csv(path)


def run(context, inputs, parameters):
    data = inputs.get("data") or {}
    path = data.get("path")
    if not path:
        raise ValueError("未提供数据表路径。")

    fields = data.get("fields") or {}
    target = fields.get("target")
    features = fields.get("features") or []
    if not target:
        raise ValueError("未指定目标列。")
    if not features:
        raise ValueError("未指定特征列。")

    train_ratio = float(parameters.get("train_ratio", 0.8))
    fit_intercept = bool(parameters.get("fit_intercept", True))

    context.log(f"读取数据：{path}")
    context.report_progress(5, "读取数据表")
    frame = _read_table(path)
    context.check_cancelled()

    missing = [name for name in [target, *features] if name not in frame.columns]
    if missing:
        raise ValueError("数据表缺少列：" + "、".join(missing))

    subset = frame[[target, *features]].apply(lambda col: _to_numeric(col))
    subset = subset.dropna()
    if len(subset) < 5:
        raise ValueError(f"有效样本只有 {len(subset)} 行，至少需要 5 行。")

    context.report_progress(25, "准备训练数据")
    x = subset[features].to_numpy(dtype=float)
    y = subset[target].to_numpy(dtype=float)

    # 固定随机种子，保证同样的数据得到同样的划分，便于复核。
    rng = np.random.default_rng(20240101)
    order = rng.permutation(len(y))
    split = int(len(y) * train_ratio)
    if split <= 0 or split >= len(y):
        raise ValueError("训练集比例导致切分后没有样本，请调整参数。")

    train_idx, test_idx = order[:split], order[split:]
    context.report_progress(40, "拟合模型")

    if fit_intercept:
        design_train = np.column_stack([np.ones(len(train_idx)), x[train_idx]])
        design_test = np.column_stack([np.ones(len(test_idx)), x[test_idx]])
    else:
        design_train = x[train_idx]
        design_test = x[test_idx]

    # 最小二乘：解正规方程 design^T design w = design^T y。
    # 用 lstsq 而不是显式求逆，避免秩亏时数值爆炸。
    coef, *_ = np.linalg.lstsq(design_train, y[train_idx], rcond=None)
    context.check_cancelled()

    context.report_progress(70, "评估模型")
    pred_train = design_train @ coef
    pred_test = design_test @ coef

    metrics = {
        "train_rmse": float(np.sqrt(np.mean((pred_train - y[train_idx]) ** 2))),
        "test_rmse": float(np.sqrt(np.mean((pred_test - y[test_idx]) ** 2))),
        "train_mae": float(np.mean(np.abs(pred_train - y[train_idx]))),
        "test_mae": float(np.mean(np.abs(pred_test - y[test_idx]))),
        "train_r2": float(_r2(y[train_idx], pred_train)),
        "test_r2": float(_r2(y[test_idx], pred_test)),
        "sample_count": int(len(subset)),
        "feature_count": int(len(features)),
    }

    # 系数表作为结果表输出，便于判断特征方向是否合理。
    offset = 1 if fit_intercept else 0
    rows = []
    if fit_intercept:
        rows.append(["截距", float(coef[0])])
    for i, name in enumerate(features):
        rows.append([name, float(coef[offset + i])])

    context.add_result(
        "table",
        "回归系数",
        description="最小二乘拟合得到的系数，符号表示特征与目标的增减方向。",
        columns=["项", "系数"],
        rows=rows,
    )
    context.add_result(
        "metric",
        "模型摘要",
        description="训练集/测试集误差，用于判断是否过拟合。",
        value=json.dumps(metrics, ensure_ascii=False),
    )

    context.report_progress(100, "完成")
    context.log("线性回归拟合完成。")
    return {
        "summary": (
            f"样本 {len(subset)} 行、特征 {len(features)} 个；"
            f"测试集 RMSE={metrics['test_rmse']:.4f}，R²={metrics['test_r2']:.4f}。"
        ),
        "metrics": metrics,
        "artifacts": [],
    }


def _to_numeric(col):
    """把列尽量转成数值，无法转换的记作缺失（NaN）。"""
    import pandas as pd

    return pd.to_numeric(col, errors="coerce")


def _r2(actual, predicted):
    """决定系数 R² = 1 - SS_res / SS_tot。"""
    total = float(np.sum((actual - np.mean(actual)) ** 2))
    if total == 0.0:
        return 0.0
    return 1.0 - float(np.sum((actual - predicted) ** 2)) / total
