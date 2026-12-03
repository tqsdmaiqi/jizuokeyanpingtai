"""曲线重构（LSTM / XGBoost）。

迁移自 Legacy/PythonAlgorithms/CurveReconstructionUtil.py 的
CurveReconstructionLSTMUtil：用若干已知测井曲线，按深度顺序推断目标曲线。

旧实现的做法与本次迁移的对应关系：
- 旧：create_dataset 里找「所有曲线都有值的起点」，再按 look_back 切窗、遇 NaN 跳过。
  新：缺失值在预处理层先按界面策略（删除 / 均值 / 中位数）处理干净，
      再由 common/sequence.py 的 build_windows 统一构造窗口；
      窗口里若还剩 NaN 就直接报错，而不是悄悄跳过——跳过会改变深度方向的连续性。
- 旧：x 是三维 (样本, look_back, 特征数)，LSTM 直接吃，XGBoost 前 reshape 成二维。
  新：骨架统一给二维展平窗口，LSTM 包装类内部按 look_back 还原三维，
      等价于旧实现里 __lstm__ / __xgboost__ 各自的分支处理。
- 旧：按 train_ratio 顺序切分（未打乱）。
  新：保持一致，common/sequence.py 里明确规定顺序切分，绝不打乱。
- 旧：Optuna TPE 寻优（LSTM 分支还要反复训练网络，一次寻优几十次训练）。
  新：改为「手动参数」默认 + 可选随机搜索，只对 XGBoost 生效；
      LSTM 超参由界面显式给出，避免一次运行训练几十个网络。
- 旧：模型按 uniqued_id 存到固定目录，存在同名文件就直接加载复用。
  新：每次运行都重新训练，产物落在本次运行的 outputDir 下，避免误用旧模型。

指标口径沿用平台的回归骨架：MAE / RMSE / R²，外加「MAPE（旧口径：MAE/验证均值）」
——旧平台的 mape() 其实就是 MAE 除以验证集均值，保留同名口径便于与历史结果对比。
"""

from __future__ import annotations

from scipy.stats import randint, uniform
from sklearn.model_selection import RandomizedSearchCV
from xgboost import XGBRegressor

from common.regression import positive_float, positive_int
from common.sequence import run_sequence_regression
from common.torch_lstm import TorchLSTMRegressor

XGB_MODE = "XGBoost（推荐）"
LSTM_MODE = "LSTM（PyTorch）"
SEARCH_MODE = "随机搜索（沿用旧平台）"


def _hidden_sizes(parameters: dict) -> tuple[int, ...]:
    """解析「64,32」这种逗号分隔的层配置，空值回退到默认两层。"""
    raw = str(parameters.get("lstm_hidden_sizes", "64,32")).strip()
    sizes: list[int] = []
    for piece in raw.replace("，", ",").split(","):
        piece = piece.strip()
        if not piece:
            continue
        try:
            value = int(float(piece))
        except ValueError as exc:
            raise ValueError(f"LSTM 各层神经元数无法解析：{raw}") from exc
        if value < 1:
            raise ValueError("LSTM 每层神经元数必须为正整数")
        sizes.append(value)
    if not sizes:
        raise ValueError("LSTM 各层神经元数不能为空，示例：64,32")
    return tuple(sizes)


def _build_xgb(parameters: dict):
    if str(parameters.get("search_mode", "")).strip() != SEARCH_MODE:
        return XGBRegressor(
            random_state=42,
            verbosity=0,
            n_estimators=positive_int(parameters, "xgb_n_estimators", 200, minimum=10),
            max_depth=positive_int(parameters, "xgb_max_depth", 4, minimum=1),
            learning_rate=positive_float(parameters, "xgb_learning_rate", 0.05),
            subsample=0.8,
            colsample_bytree=0.8,
        )
    return RandomizedSearchCV(
        XGBRegressor(random_state=42, verbosity=0),
        param_distributions={
            "n_estimators": randint(100, 500),
            "max_depth": randint(2, 10),
            "learning_rate": uniform(0.01, 0.3),
            "subsample": uniform(0.6, 0.4),
            "colsample_bytree": uniform(0.6, 0.4),
        },
        n_iter=positive_int(parameters, "random_search_iter", 20, minimum=5),
        cv=3,
        scoring="neg_root_mean_squared_error",
        n_jobs=-1,
        random_state=42,
        refit=True,
    )


def _build_lstm(parameters: dict, look_back: int, n_features: int, context):
    return TorchLSTMRegressor(
        look_back=look_back,
        n_features=n_features,
        hidden_sizes=_hidden_sizes(parameters),
        epochs=positive_int(parameters, "lstm_epochs", 60, minimum=1),
        batch_size=positive_int(parameters, "lstm_batch_size", 32, minimum=1),
        learning_rate=positive_float(parameters, "lstm_learning_rate", 0.001),
        log=context.log,
        check_cancelled=context.check_cancelled,
    )


def _extra_metrics(estimator, features: list[str]) -> dict:
    if isinstance(estimator, TorchLSTMRegressor):
        return {
            "选用模型": LSTM_MODE,
            "LSTM 网络结构": " → ".join(str(size) for size in estimator.hidden_sizes),
            "LSTM 训练轮数": estimator.epochs,
            "计算设备": str(estimator.device),
        }
    metrics = {"选用模型": XGB_MODE}
    if isinstance(estimator, RandomizedSearchCV):
        metrics["交叉验证最优 RMSE"] = round(float(-estimator.best_score_), 6)
        for key, value in (estimator.best_params_ or {}).items():
            metrics[f"最优参数 · {key}"] = (
                round(value, 6) if isinstance(value, float) else value
            )
    return metrics


def run(context, inputs: dict, parameters: dict) -> dict:
    parameters = parameters or {}
    model_type = str(parameters.get("model_type", XGB_MODE)).strip()

    def build_estimator(params, window_width):
        look_back = positive_int(params, "look_back", 5, minimum=1)
        if window_width % look_back != 0:
            raise ValueError(
                f"窗口宽度 {window_width} 不是回看层数 {look_back} 的整数倍，"
                "无法还原三维序列"
            )
        if model_type == LSTM_MODE:
            return _build_lstm(params, look_back, window_width // look_back, context)
        return _build_xgb(params)

    return run_sequence_regression(
        context=context,
        inputs=inputs,
        parameters=parameters,
        build_estimator=build_estimator,
        model_label="曲线重构",
        model_description=(
            "滑窗回归模型；输入为展平后的连续 look_back 行特征，"
            "LSTM 模式会在内部还原成三维序列"
        ),
        extra_metrics=_extra_metrics,
    )
