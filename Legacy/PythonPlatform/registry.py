from __future__ import annotations

from collections.abc import Iterable

from .base import BaseAlgorithm


class AlgorithmRegistry:
    def __init__(self) -> None:
        self._algorithms: dict[str, type[BaseAlgorithm]] = {}

    def register(self, algorithm_type: type[BaseAlgorithm]) -> None:
        algorithm_id = algorithm_type.algorithm_id.strip()
        if not algorithm_id:
            raise ValueError("Algorithm id cannot be empty.")

        if algorithm_id in self._algorithms:
            raise ValueError(f"Algorithm already registered: {algorithm_id}")

        self._algorithms[algorithm_id] = algorithm_type

    def get(self, algorithm_id: str) -> type[BaseAlgorithm]:
        try:
            return self._algorithms[algorithm_id]
        except KeyError as exc:
            raise KeyError(f"Algorithm is not registered: {algorithm_id}") from exc

    def create(self, algorithm_id: str) -> BaseAlgorithm:
        return self.get(algorithm_id)()

    def all(self) -> Iterable[type[BaseAlgorithm]]:
        return self._algorithms.values()

    def categories(self) -> list[str]:
        return sorted({algorithm.category for algorithm in self._algorithms.values()})


default_registry = AlgorithmRegistry()

# Algorithm extension point:
# Register concrete algorithm classes here, or import a package-level registration
# module that calls default_registry.register(...). MainWindow should not know
# concrete algorithm parameters.
