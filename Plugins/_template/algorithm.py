"""插件模板：算法入口。

复制整个 `Plugins/_template` 目录，改名为你的插件 id，然后只改标了 TODO 的地方。
基座不需要任何 C# 改动。

契约（详见 docs/plugin-development.md）：
    run(context, inputs, parameters) -> dict
    inputs["data"]["path"]                  用户选中的数据文件绝对路径
    inputs["data"]["fields"]["target"]      目标列名
    inputs["data"]["fields"]["features"]    特征列名列表
    parameters                              已按 plugin.json 类型校验过的参数
返回的 dict 至少包含 summary / metrics / artifacts。
"""

from __future__ import annotations

from pathlib import Path

import pandas as pd
from sklearn.ensemble import GradientBoostingRegressor
from sklearn.metrics import mean_absolute_error

from common.regression import positive_float, positive_int, read_table, resolve_fields


def _fit_predict(
    train: pd.DataFrame,
    test: pd.DataFrame,
    features: list[str],
    target: str,
    rounds: int,
) -> list[float]:
    """TODO 换成你自己的模型。

    入参固定是「已切好的训练集 / 待预测集 + 列名」，出参是待预测集的预测值列表。
    保持这个签名，run() 里的流程就不用动。
    """
    model = GradientBoostingRegressor(
        random_state=42,
        n_estimators=rounds,
        learning_rate=0.05,
        max_depth=2,
    )
    model.fit(train[features], train[target])
    return [float(value) for value in model.predict(test[features])]


def run(context, inputs: dict, parameters: dict) -> dict:
    parameters = parameters or {}

    # ---- 1. 读数据 -------------------------------------------------------
    context.report_progress(5, "读取数据")
    # resolve_fields 顺带完成「路径存在 / 选了目标列 / 至少一个特征列」的校验。
    path, target, features = resolve_fields(inputs)
    frame = read_table(path)
    context.log(f"读取 {len(frame)} 行 × {len(frame.columns)} 列")
    context.check_cancelled()

    missing = [name for name in features + [target] if name not in frame.columns]
    if missing:
        raise ValueError("数据中不存在字段：" + "、".join(missing))

    # ---- 2. 取参数 -------------------------------------------------------
    rounds = positive_int(parameters, "n_estimators", 200, minimum=10)
    ratio = positive_float(parameters, "train_ratio", 0.75)
    group_column = parameters.get("group_column") or None  # column 类型，可为 None
    extra_columns = parameters.get("extra_columns") or []  # multicolumn 类型，是列表
    context.log(
        f"参数：迭代 {rounds} 次，训练集比例 {ratio}，"
        f"分组列 {group_column or '无'}，附加列 {extra_columns or '无'}"
    )

    # ---- 3. 相关性分析 ---------------------------------------------------
    # 平台统一实现，产物与指标会自动并入 result.json，不要自己写 df.corr()。
    context.report_progress(15, "相关性分析")
    context.correlation(frame, target=target, features=features, method="pearson")
    context.check_cancelled()

    # ---- 4. 切分与训练 ---------------------------------------------------
    context.report_progress(40, "训练模型")
    working = frame[features + [target]].dropna()
    if len(working) < 10:
        raise ValueError("有效数据不足 10 行")

    split = min(max(int(len(working) * ratio), 1), len(working) - 1)
    train, test = working.iloc[:split], working.iloc[split:]
    context.log(f"训练 {len(train)} 行 / 验证 {len(test)} 行")

    predicted = _fit_predict(train, test, features, target, rounds)
    context.check_cancelled()
    mae = float(mean_absolute_error(test[target], predicted))
    context.log(f"验证集 MAE = {mae:.4f}")

    # ---- 5. 写产物 -------------------------------------------------------
    # 产物只能落在 context.output_dir 里，artifacts 的 path 写相对路径。
    context.report_progress(80, "写出结果")
    output_dir = Path(context.output_dir)
    result_frame = test[features].copy()
    result_frame["实际值"] = test[target].to_numpy()
    result_frame["预测值"] = predicted
    # 附加输出列原样带过来，用户多选几列时结果表更好对照。
    for name in extra_columns:
        if name in frame.columns:
            result_frame[name] = frame.loc[test.index, name]

    result_frame.to_csv(
        output_dir / "prediction.csv", index=False, encoding="utf-8-sig"
    )
    context.log(f"已写出 {len(result_frame)} 行预测结果")

    # ---- 6. 登记结果 -----------------------------------------------------
    # type 只能是 metric / table / image / plot / log / model / file。
    preview = result_frame.head(20)
    context.add_result(
        "table",
        "预测结果预览",
        description="仅显示前 20 行，完整结果见 prediction.csv",
        columns=[str(column) for column in preview.columns],
        rows=preview.to_numpy().tolist(),
    )

    return {
        "summary": f"完成，验证 {len(result_frame)} 行，MAE={mae:.4f}",
        "metrics": {
            "训练样本数": len(train),
            "验证样本数": len(test),
            "验证集 MAE": round(mae, 4),
        },
        "artifacts": [
            {"name": "预测结果", "path": "prediction.csv", "kind": "csv"},
        ],
    }
