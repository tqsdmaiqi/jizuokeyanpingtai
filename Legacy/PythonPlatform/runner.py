from __future__ import annotations

from .base import AlgorithmContext, AlgorithmResult
from .registry import AlgorithmRegistry, default_registry
import argparse, json
from pathlib import Path
import pandas as pd
from .model.CorrelationAnalysisUtil import cal


class AlgorithmRunner:
    def __init__(self, registry: AlgorithmRegistry | None = None) -> None:
        self._registry = registry or default_registry

    def run(self, algorithm_id: str, context: AlgorithmContext) -> AlgorithmResult:
        algorithm = self._registry.create(algorithm_id)
        return algorithm.run(context)

def main() -> int:
    parser = argparse.ArgumentParser(); parser.add_argument("--request", required=True); args = parser.parse_args()
    request = json.loads(Path(args.request).read_text(encoding="utf-8")); run_id = request["runId"]
    print(json.dumps({"runId": run_id, "eventType": "stage", "time": __import__("datetime").datetime.now(__import__("datetime").timezone.utc).isoformat(), "stage": "running", "message": "开始相关性分析"}, ensure_ascii=False), flush=True)
    source = request["input"]["path"]; fields = request["fields"]; method = fields.get("method", "Pearson").lower()
    frame = pd.read_csv(source, encoding= request["input"].get("encoding", "utf-8"), sep=request["input"].get("delimiter", ","))
    selected = fields.get("features", []); selected = selected or list(frame.select_dtypes(include="number").columns)
    result = cal(frame[selected], method=method, numeric_only=True)
    out = Path(request["outputDirectory"]); out.mkdir(parents=True, exist_ok=True); result.to_csv(out / "correlation_matrix.csv", encoding="utf-8-sig")
    (out / "result.json").write_text(json.dumps({"protocolVersion":"1.0","runId":run_id,"status":"completed","artifacts":[{"type":"csv","relativePath":"correlation_matrix.csv","purpose":"相关性矩阵"}],"warnings":[]}, ensure_ascii=False, allow_nan=False), encoding="utf-8")
    print(json.dumps({"runId": run_id, "eventType": "completed", "stage": "completed", "message": "完成"}, ensure_ascii=False), flush=True); return 0

if __name__ == "__main__":
    raise SystemExit(main())
