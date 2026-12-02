from __future__ import annotations

from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Mapping


@dataclass(frozen=True)
class AlgorithmParameter:
    name: str
    display_name: str
    parameter_type: str
    default: Any = None
    description: str = ""
    required: bool = False


@dataclass(frozen=True)
class AlgorithmContext:
    input_path: Path | None = None
    output_path: Path | None = None
    working_directory: Path | None = None
    parameters: Mapping[str, Any] = field(default_factory=dict)


@dataclass(frozen=True)
class AlgorithmResult:
    success: bool
    message: str = ""
    output_path: Path | None = None
    metrics: Mapping[str, Any] = field(default_factory=dict)


class BaseAlgorithm:
    algorithm_id: str = ""
    name: str = ""
    category: str = ""
    description: str = ""
    parameters: tuple[AlgorithmParameter, ...] = ()

    def validate_context(self, context: AlgorithmContext) -> None:
        if context.input_path is not None and not context.input_path.exists():
            raise FileNotFoundError(f"Input path does not exist: {context.input_path}")

    def run(self, context: AlgorithmContext) -> AlgorithmResult:
        self.validate_context(context)
        raise NotImplementedError("Algorithm implementations must override run().")
