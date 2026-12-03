"""曲线重构（Transformer）。

迁移自 Legacy/PythonAlgorithms/CurveReconstructionUtil_transformer.py 的
CurveReconstructionUtil：用若干已知测井曲线，按深度顺序推断目标曲线。

旧实现的做法与本次迁移的对应关系：
- 旧：trainAndValidate 自己做 MinMaxScaler(-1, 1) 归一化、自己切窗、自己抽样。
  新：归一化与切窗交给 common/sequence.py（StandardScaler + build_windows），
      与「曲线重构（LSTM / XGBoost）」共用同一套骨架，保证两种模型的指标可比。
      MinMaxScaler 换 StandardScaler 的原因：滑窗展平后各维量纲一致，
      标准化对小样本更稳；旧代码的 (-1,1) 范围对 Transformer 并无特殊意义。
- 旧：窗口模型取 window_size 行、预测第 window_size+1 行（y 是错位的一行）。
  新：build_windows 同样按「前 look_back 行 → 当前行目标值」构造，
      因此 look_back 直接映射为旧平台的 window_size。
- 旧：hidden_space=180、num_heads=3、num_epochs=3 固定写死。
  新：全部暴露成界面参数；默认值按几百行的 Excel 表下调（64 维 / 4 头 / 60 轮）。
- 旧：没有验证集划分，直接在全量数据上训练后预测。
  新：按 train_ratio 顺序切出验证集，给出 MAE / RMSE / R²，
      避免「训练完就预测」看不出过拟合。
- 旧：模型与 scaler 按 uuid 存到固定目录复用。
  新：每次运行重新训练，产物落在本次运行 outputDir 下。

网络结构差异见 Python/common/torch_transformer.py 的模块说明。
"""

from __future__ import annotations

from common.regression import positive_float, positive_int
from common.sequence import run_sequence_regression
from common.torch_transformer import TorchTransformerRegressor

MODEL_LABEL = "曲线重构（Transformer）"


def _build_transformer(parameters: dict, window_size: int, n_features: int, context):
    return TorchTransformerRegressor(
        window_size=window_size,
        n_features=n_features,
        hidden_space=positive_int(
            parameters, "transformer_hidden_space", 64, minimum=8
        ),
        num_heads=positive_int(parameters, "transformer_num_heads", 4, minimum=1),
        num_layers=positive_int(parameters, "transformer_num_layers", 2, minimum=1),
        dropout=positive_float(parameters, "transformer_dropout", 0.1),
        epochs=positive_int(parameters, "transformer_epochs", 60, minimum=1),
        batch_size=positive_int(parameters, "transformer_batch_size", 32, minimum=1),
        learning_rate=positive_float(parameters, "transformer_learning_rate", 0.001),
        log=context.log,
        check_cancelled=context.check_cancelled,
    )


def _extra_metrics(estimator, features: list[str]) -> dict:
    return {
        "选用模型": "Transformer Encoder",
        "隐藏维度": estimator.hidden_space,
        "注意力头数": estimator.effective_heads_,
        "编码器层数": estimator.num_layers,
        "序列长度": estimator.window_size,
        "训练轮数": estimator.epochs,
        "计算设备": str(estimator.device),
    }


def run(context, inputs: dict, parameters: dict) -> dict:
    parameters = parameters or {}

    def build_estimator(params, window_width):
        window_size = positive_int(params, "look_back", 10, minimum=1)
        if window_width % window_size != 0:
            raise ValueError(
                f"窗口宽度 {window_width} 不是回看层数 {window_size} 的整数倍，"
                "无法还原三维序列"
            )
        return _build_transformer(
            params, window_size, window_width // window_size, context
        )

    return run_sequence_regression(
        context=context,
        inputs=inputs,
        parameters=parameters,
        build_estimator=build_estimator,
        model_label=MODEL_LABEL,
        model_description=(
            "Transformer Encoder 滑窗回归模型；输入为展平后的连续 look_back 行特征，"
            "内部还原成三维序列后按时间维取末位输出"
        ),
        extra_metrics=_extra_metrics,
    )
