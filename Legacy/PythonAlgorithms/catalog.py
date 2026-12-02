from __future__ import annotations

from dataclasses import dataclass
from importlib import import_module
from typing import Any

from ..base import AlgorithmContext, AlgorithmParameter, AlgorithmResult, BaseAlgorithm
from ..registry import AlgorithmRegistry


# 这里是桌面端算法工具箱的注册清单。
# 每个条目把“界面显示的算法名称/分类”映射到 Algorithm/model 下的具体实现文件。
# 新增算法时优先在 model 目录放实现文件，再在 MODEL_ALGORITHM_SPECS 中补一条注册信息。
@dataclass(frozen=True)
class IntegratedAlgorithmSpec:
    algorithm_id: str
    name: str
    category: str
    description: str
    module_name: str
    class_name: str | None = None


class IntegratedModelAlgorithm(BaseAlgorithm):
    spec: IntegratedAlgorithmSpec

    @classmethod
    def load_implementation(cls) -> Any:
        module = import_module(f"{__package__}.{cls.spec.module_name}")
        if cls.spec.class_name is None:
            return module

        return getattr(module, cls.spec.class_name)

    def run(self, context: AlgorithmContext) -> AlgorithmResult:
        self.validate_context(context)
        implementation = self.load_implementation()
        return AlgorithmResult(
            success=False,
            message=(
                f"{self.name} 已注册，底层实现 {implementation!r} 已加载。"
                "当前桌面端尚未接入该算法的统一运行适配器。"
            ),
        )


MODEL_ALGORITHM_SPECS: tuple[IntegratedAlgorithmSpec, ...] = (
    # 测井解释：固井质量图像/曲线评价，底层模型为 PyTorch CNN。
    IntegratedAlgorithmSpec(
        algorithm_id="cementing_quality",
        name="固井质量评价",
        category="测井解释",
        description="基于测井曲线和机器学习模型进行固井质量评价。",
        module_name="CementingQualityUtil",
        class_name="CementingQualityUtil",
    ),
    # 数据分析：计算字段相关性矩阵，用于特征初筛和数据理解。
    IntegratedAlgorithmSpec(
        algorithm_id="correlation_analysis",
        name="相关性分析",
        category="数据分析",
        description="计算输入数据字段之间的相关性矩阵。",
        module_name="CorrelationAnalysisUtil",
    ),
    # 测井曲线：LSTM/XGBoost 曲线重构主实现，已将 LSTM 改为 PyTorch。
    IntegratedAlgorithmSpec(
        algorithm_id="curve_reconstruction",
        name="曲线重构",
        category="测井曲线",
        description="面向测井曲线的重构与补全算法。",
        module_name="CurveReconstructionUtil",
        class_name="CurveReconstructionLSTMUtil",
    ),
    # 测井曲线：Transformer 曲线重构实现，底层 Transformer 已改为 PyTorch。
    IntegratedAlgorithmSpec(
        algorithm_id="curve_reconstruction_transformer",
        name="Transformer 曲线重构",
        category="测井曲线",
        description="基于 Transformer 的测井曲线重构算法。",
        module_name="CurveReconstructionUtil_transformer",
        class_name="CurveReconstructionUtil",
    ),
    # 储层表征：成岩相识别，主要使用随机森林/SVM 等分类模型。
    IntegratedAlgorithmSpec(
        algorithm_id="diagenetic_facies",
        name="成岩相识别",
        category="储层表征",
        description="基于储层与测井数据进行成岩相分类识别。",
        module_name="DiageneticFaciesUtil",
        class_name="DiageneticFaciesRF",
    ),
    # 储层表征：岩相识别，包含 PyTorch CNN 与 XGBoost 分类模型对比。
    IntegratedAlgorithmSpec(
        algorithm_id="lithofacies",
        name="岩相识别",
        category="储层表征",
        description="面向岩相分类与识别的集成算法。",
        module_name="LithofaciesUtil",
        class_name="Lithofacies",
    ),
    # 储层表征：储层类型分类，使用梯度提升分类器。
    IntegratedAlgorithmSpec(
        algorithm_id="reservoir_classification",
        name="储层分类",
        category="储层表征",
        description="基于梯度提升分类模型进行储层类型识别。",
        module_name="ReservoirClassificationUtil",
        class_name="ReservoirClassification",
    ),
    # 回归预测：储层物性预测，使用 BRT/GBRT 回归。
    IntegratedAlgorithmSpec(
        algorithm_id="reservoir_properties",
        name="储层物性预测",
        category="回归预测",
        description="基于 BRT 回归模型预测储层物性参数。",
        module_name="ReservoirPropertiesUtil",
        class_name="ReservoirProperties",
    ),
    # 回归预测：储层砂体厚度预测，使用 BRT/GBRT 回归。
    IntegratedAlgorithmSpec(
        algorithm_id="reservoir_sand_thickness",
        name="储层砂体厚度预测",
        category="回归预测",
        description="基于 BRT 回归模型预测储层砂体厚度。",
        module_name="ReservoirSandThicknessUtil",
        class_name="ReservoirSandThickness",
    ),
)


def create_registered_algorithm_type(spec: IntegratedAlgorithmSpec) -> type[IntegratedModelAlgorithm]:
    class RegisteredIntegratedAlgorithm(IntegratedModelAlgorithm):
        algorithm_id = spec.algorithm_id
        name = spec.name
        category = spec.category
        description = spec.description
        parameters: tuple[AlgorithmParameter, ...] = ()

    RegisteredIntegratedAlgorithm.__name__ = "".join(
        part.capitalize() for part in spec.algorithm_id.split("_")
    )
    RegisteredIntegratedAlgorithm.spec = spec
    return RegisteredIntegratedAlgorithm


def register_model_algorithms(registry: AlgorithmRegistry) -> None:
    for spec in MODEL_ALGORITHM_SPECS:
        registry.register(create_registered_algorithm_type(spec))
