"""桌面端算法兼容层。

用途：替代原后端工程中的 config/swpu 运行时对象，使集成算法能在当前
WPF 桌面项目中被导入、注册和逐步适配。

这里不实现真实服务端能力，只提供本地模型目录、内存模型注册、异常类型、
标签编码和空 SSE 通知等轻量替代。
"""

from __future__ import annotations

from dataclasses import dataclass, field
from enum import Enum
from pathlib import Path
from types import SimpleNamespace
from typing import Any

import pandas as pd
import joblib
import numpy as np


class ErrorCode(Enum):
    ResourceNotFound = "ResourceNotFound"
    NetworkError = "NetworkError"
    InvalidParameter = "InvalidParameter"


class KldException(Exception):
    def __init__(self, message: str, error_code: Any | None = None) -> None:
        super().__init__(message)
        self.error_code = error_code


class _KldUtil:
    ErrorCode = ErrorCode


kld = _KldUtil()


@dataclass
class _ModelConfig:
    path: str = str(Path.cwd() / "models")


@dataclass
class DesktopConfig:
    model: _ModelConfig = field(default_factory=_ModelConfig)


def get_config() -> DesktopConfig:
    model_path = Path.cwd() / "models"
    model_path.mkdir(parents=True, exist_ok=True)
    return DesktopConfig(model=_ModelConfig(path=str(model_path)))


class Model(SimpleNamespace):
    pass


class ModelTrainWell(SimpleNamespace):
    pass


class ModelService:
    _models: dict[Any, Any] = {}

    @classmethod
    def create(cls, model_entity: Any, *args: Any, **kwargs: Any) -> Any:
        model_id = getattr(model_entity, "id", None) or getattr(model_entity, "model_code", None)
        if model_id is None:
            model_id = len(cls._models) + 1
            setattr(model_entity, "id", model_id)

        cls._models[model_id] = model_entity
        model_code = getattr(model_entity, "model_code", None)
        if model_code is not None:
            cls._models[model_code] = model_entity

        return model_id

    @classmethod
    def query_by_id(cls, model_id: Any) -> Any:
        return cls._models.get(model_id)

    @classmethod
    def query_by_model_id_and_user_id(cls, model_id: Any, user_id: Any) -> Any:
        return cls._models.get(model_id)


class _SseManager:
    def send_to_user_sync(self, *args: Any, **kwargs: Any) -> None:
        return None


sse_manager = _SseManager()


class TextToNumber:
    def __init__(self) -> None:
        self.mapping: dict[Any, int] = {}
        self.inverse_mapping: dict[int, Any] = {}

    def fit_transform(self, values: Any) -> Any:
        series = pd.Series(values)
        uniques = list(series.dropna().unique())
        self.mapping = {value: index for index, value in enumerate(uniques)}
        self.inverse_mapping = {index: value for value, index in self.mapping.items()}
        return series.map(self.mapping).fillna(-1).astype(int)

    def transform(self, values: Any) -> Any:
        series = pd.Series(values)
        return series.map(self.mapping).fillna(-1).astype(int)

    def text_to_number(self, values: Any) -> Any:
        return self.fit_transform(values)

    def convert(self, values: Any, scaler_name: str | None = None) -> Any:
        result = self.fit_transform(values)
        if scaler_name:
            model_path = Path(get_config().model.path)
            model_path.mkdir(parents=True, exist_ok=True)
            joblib.dump(self, model_path / scaler_name)
        return result

    def inverse_transform(self, values: Any) -> Any:
        array = np.asarray(values).reshape(-1)
        labels = [self.inverse_mapping.get(int(value), value) for value in array]
        return np.asarray(labels).reshape(-1, 1)


class DepthToRange:
    def __init__(self, column: str = "depth") -> None:
        self.column = column

    def transform(self, data: Any) -> Any:
        return data


class AlgorithmsTypeEnum(Enum):
    CurveReconstruction = "CurveReconstruction"
    Lithofacies = "Lithofacies"


class KldDataAdapter:
    def __init__(self, *args: Any, **kwargs: Any) -> None:
        pass

    def adapt(self, data: Any) -> Any:
        return data


class CementingQualityDataReq(SimpleNamespace):
    pass
