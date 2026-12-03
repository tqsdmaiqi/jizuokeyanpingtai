#!/usr/bin/env python
"""统一插件运行器：只通过 JSONL 与 stdin 和 C# 基座通信。

算法插件入口签名：run(context, inputs, parameters) -> dict
返回 dict 至少包含 status/summary/metrics/artifacts。
"""

from __future__ import annotations

import argparse
import csv
import importlib.util
import json
import math
import os
import random
import shutil
import sys
import threading
import time
import traceback
from pathlib import Path

# Windows 控制台默认是 GBK，协议里会出现 R²、±、中文单位等字符，
# 直接写 stdout 会抛 UnicodeEncodeError。这里统一把协议流切到 UTF-8，
# C# 基座本来也按 UTF-8 解码，双方口径一致。
for _stream in (sys.stdout, sys.stderr):
    try:
        _stream.reconfigure(encoding="utf-8", errors="replace")
    except (AttributeError, ValueError):
        pass

_PROTOCOL_STDOUT = sys.stdout
_CANCELLED = threading.Event()
_STDIN_READY = threading.Event()
_RUN_ID = "unknown"

# 让插件可以直接 import common.preprocessing，无需自己拼绝对路径。
_PLATFORM_PYTHON_DIR = Path(__file__).resolve().parent
if str(_PLATFORM_PYTHON_DIR) not in sys.path:
    sys.path.insert(0, str(_PLATFORM_PYTHON_DIR))


class Cancelled(Exception):
    """由基座 cancel 命令触发。"""


_CORRELATION_MODULE = None


def _correlation_module():
    """按文件路径加载平台级相关性分析模块，避免被同名插件模块遮蔽。"""
    global _CORRELATION_MODULE
    if _CORRELATION_MODULE is not None:
        return _CORRELATION_MODULE
    module_path = Path(__file__).resolve().parent / "correlation_analysis.py"
    if not module_path.is_file():
        raise FileNotFoundError(f"平台相关性分析模块缺失：{module_path}")
    spec = importlib.util.spec_from_file_location(
        "platform_correlation_analysis", module_path
    )
    if spec is None or spec.loader is None:
        raise ImportError(f"无法加载平台相关性分析模块：{module_path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules["platform_correlation_analysis"] = module
    spec.loader.exec_module(module)
    _CORRELATION_MODULE = module
    return module


def _emit(event: dict) -> None:
    # 每条事件都带上 runId，C# 基座据此丢弃属于旧任务的事件。
    event.setdefault("runId", _RUN_ID)
    _PROTOCOL_STDOUT.write(json.dumps(event, ensure_ascii=False) + "\n")
    _PROTOCOL_STDOUT.flush()


def _listen_stdin() -> None:
    _STDIN_READY.set()
    try:
        for raw in sys.stdin:
            # 上游可能写入 BOM（某些 StreamWriter 会补 UTF-8 前导码），先滤掉
            # 零宽字符再比对，避免 "\ufeffcancel" 这种粘着 BOM 的指令被当成无效输入。
            text = raw.replace("\ufeff", "").strip()
            if not text:
                continue
            if text == "cancel":
                _CANCELLED.set()
                return
            try:
                payload = json.loads(text)
                if payload.get("type") == "cancel":
                    _CANCELLED.set()
                    return
            except json.JSONDecodeError:
                continue
    except Exception:
        return


class PluginContext:
    def __init__(self, run_id: str, output_dir: Path):
        self.run_id = run_id
        self.output_dir = output_dir
        # 平台 API 自动产生的产物与指标，由 runner 统一并入 result.json。
        self._extra_artifacts: list[dict] = []
        self._extra_metrics: dict = {}
        # 插件通过 add_result() 登记的结构化结果项（metric/table/image/...）。
        self._extra_results: list[dict] = []
        # 结构化分析结果，C# 界面会单独渲染成“相关性分析”面板。
        self._extra_correlation: dict | None = None

    def add_result(
        self,
        type: str,
        title: str,
        description: str | None = None,
        value=None,
        columns=None,
        rows=None,
        path: str | None = None,
        kind: str | None = None,
    ) -> None:
        """登记一条结构化结果项，与 run() 返回的 results 合并。"""
        item: dict = {"type": type, "title": title}
        if description:
            item["description"] = description
        if value is not None:
            item["value"] = value
        if columns is not None:
            item["columns"] = list(columns)
        if rows is not None:
            item["rows"] = [list(row) for row in rows]
        if path:
            item["path"] = path
        if kind:
            item["kind"] = kind
        self._extra_results.append(item)

    def log(self, message: str) -> None:
        _emit({"type": "log", "message": str(message)})

    def report_progress(self, percent: float, message: str | None = None) -> None:
        value = max(0.0, min(100.0, float(percent)))
        event = {"type": "progress", "percent": value}
        if message:
            event["message"] = str(message)
        _emit(event)

    def check_cancelled(self) -> None:
        if _CANCELLED.is_set():
            raise Cancelled("用户取消了运行")

    # ---- 平台级公共 API -------------------------------------------------

    def correlation(
        self,
        data,
        target: str | None = None,
        features=None,
        method: str = "pearson",
        prefix: str = "correlation",
        write: bool = True,
        register: bool = True,
    ) -> dict:
        """平台统一的相关性分析，所有插件共用同一份实现。

        params
        ------
        data      DataFrame、DataFrame 可构造的二维数据，或 csv/xlsx 文件路径
        target    目标列名（可选），给了就会输出“各字段与目标列”的相关性表
        features  参与计算的字段（可选），不给则用全部数值列
        method    pearson（默认）/ spearman / kendall
        prefix    产物文件名前缀，默认 correlation
        write     是否把矩阵/报告/摘要写入本次运行的 artifacts 目录
        register  是否自动把产物与指标并入 result.json

        返回包含 matrix（DataFrame）、target_correlations、top_pairs、
        metrics、warnings 的 dict。
        """
        if _CANCELLED.is_set():
            raise Cancelled("用户取消了运行")
        report = _correlation_module().correlation_report(
            data,
            target=target,
            features=list(features) if features else None,
            method=method,
        )
        if write:
            artifacts = _correlation_module().write_report(
                report, self.output_dir, prefix=prefix
            )
            if register:
                self._extra_artifacts.extend(artifacts)
        if register:
            self._extra_correlation = _correlation_module().serialize_report(report)
            for key, value in report.get("metrics", {}).items():
                self._extra_metrics.setdefault(key, value)
            for message in report.get("warnings", []):
                self.log(f"相关性分析：{message}")
            self.log(
                f"相关性分析完成（{report['method_label']}）："
                f"{len(report['columns'])} 个字段、{report['sample_count']} 行样本。"
            )
        return report


# ---- 参数优化（runMode = optimization） ---------------------------------
#
# 约定：基座负责生成搜索方案（每次试验的具体取值），runner 只负责在**同一个进程**
# 里顺序执行这些试验，不额外启动子进程。这样既复用插件的 run() 实现，
# 也能让取消命令、日志、进度走同一条 JSONL 通道。
# 每次试验写入独立的 trials/trial_NNN 目录，避免互相覆盖产物。

# 指标字典说明：
#   regression 家族的 common/regression.py 输出 "R²"/"RMSE"/"MAE"；
#   classification 家族的 common/classification.py 输出 "准确率"/"宏平均F1"/"加权F1"；
#   砂厚集成插件按层位输出带前缀的 "DF_IA_R2" 这类键。
# 因此这里既登记全部指标键，也登记别名，取值时先精确匹配、再退化为后缀匹配，
# 保证同一套基座优化入口能覆盖回归、分类与自定义算法三类插件。
_OPTIMIZATION_METRIC_KEYS = {
    "r2": "R²",
    "rmse": "RMSE",
    "mae": "MAE",
    "accuracy": "准确率",
    "macro_f1": "宏平均F1",
    "weighted_f1": "加权F1",
}
_OPTIMIZATION_METRIC_LABELS = {
    "r2": "R²",
    "rmse": "RMSE",
    "mae": "MAE",
    "accuracy": "准确率",
    "macro_f1": "宏平均F1",
    "weighted_f1": "加权F1",
}
_OPTIMIZATION_GOALS = {
    "r2": "maximize",
    "rmse": "minimize",
    "mae": "minimize",
    "accuracy": "maximize",
    "macro_f1": "maximize",
    "weighted_f1": "maximize",
}
# 每个指标的候选键（含英文写法与无上标写法），用于宽松匹配。
_OPTIMIZATION_METRIC_ALIASES = {
    "r2": ("R²", "R2"),
    "rmse": ("RMSE",),
    "mae": ("MAE",),
    "accuracy": ("准确率", "Accuracy"),
    "macro_f1": ("宏平均F1", "MacroF1", "Macro F1"),
    "weighted_f1": ("加权F1", "WeightedF1", "Weighted F1"),
}


def _normalize_metric_key(text) -> str:
    """把指标键归一化：上标 ² 还原成 2，去掉空白并统一小写。"""
    return str(text).replace("²", "2").replace(" ", "").replace("_", "").lower()


def _optimization_find_metric(metrics: dict, metric_id: str):
    """在插件指标里定位目标指标对应的原始值，找不到时返回 None。"""
    aliases = _OPTIMIZATION_METRIC_ALIASES.get(metric_id) or ()
    if not aliases or not isinstance(metrics, dict):
        return None
    targets = {_normalize_metric_key(item) for item in aliases}
    # 第一轮：精确匹配（最常见，回归/分类插件都走这里）。
    for key, raw in metrics.items():
        if _normalize_metric_key(key) in targets:
            return raw
    # 第二轮：后缀匹配，兼容 "DF_IA_R2" 这类带数据集/层位前缀的键。
    for key, raw in metrics.items():
        normalized = _normalize_metric_key(key)
        for target in targets:
            if normalized.endswith(target) and len(normalized) > len(target):
                return raw
    return None


def _optimization_metric_value(metrics: dict, metric_id: str):
    """从插件返回的指标里取优化目标值，取不到或非有限数时返回 None。"""
    if metric_id not in _OPTIMIZATION_METRIC_KEYS:
        return None
    raw = _optimization_find_metric(metrics, metric_id)
    if raw is None:
        return None
    try:
        value = float(raw)
    except (TypeError, ValueError):
        return None
    if not math.isfinite(value):
        return None
    return value


def _run_optimization(context, request: dict, function, output_dir: Path) -> dict:
    """顺序执行基座下发的试验清单，返回可直接写入 result.json 的载荷。"""
    spec = request.get("optimization") or {}
    trials = list(spec.get("trials") or [])
    if not trials:
        raise ValueError("优化请求缺少 trials 试验清单")

    metric_id = str(spec.get("metric") or "rmse").strip().lower()
    if metric_id not in _OPTIMIZATION_METRIC_KEYS:
        raise ValueError(f"不支持的优化指标：{metric_id}")
    goal = str(
        spec.get("goal") or _OPTIMIZATION_GOALS.get(metric_id, "minimize")
    ).lower()

    base_parameters = dict(request.get("parameters") or {})
    inputs = request.get("inputs") or {}
    total = len(trials)
    trials_root = output_dir / "trials"
    trials_root.mkdir(parents=True, exist_ok=True)

    history: list[dict] = []
    best: dict | None = None
    started_at = time.time()

    for position, trial in enumerate(trials):
        context.check_cancelled()
        index = int(trial.get("index") or (position + 1))
        values = dict(trial.get("parameters") or {})
        parameters = dict(base_parameters)
        parameters.update(values)

        trial_dir = trials_root / f"trial_{index:03d}"
        trial_dir.mkdir(parents=True, exist_ok=True)
        trial_context = PluginContext(context.run_id, trial_dir)

        _emit(
            {
                "type": "trial_started",
                "index": index,
                "total": total,
                "parameters": values,
            }
        )
        context.report_progress(
            position / total * 100.0, f"参数优化：第 {index}/{total} 次试验"
        )

        trial_started_at = time.time()
        entry: dict = {"index": index, "parameters": values, "status": "success"}
        try:
            result = function(trial_context, inputs, parameters)
            if not isinstance(result, dict):
                raise TypeError("插件 run() 必须返回 dict")
            metrics = dict(trial_context._extra_metrics)
            plugin_metrics = result.get("metrics") or {}
            if not isinstance(plugin_metrics, dict):
                raise TypeError("插件 metrics 必须是 dict")
            metrics.update(plugin_metrics)
            entry["metrics"] = metrics
            entry["summary"] = str(result.get("summary", ""))
            entry["raw_artifacts"] = list(result.get("artifacts") or []) + list(
                trial_context._extra_artifacts
            )
            entry["raw_results"] = list(result.get("results") or []) + list(
                trial_context._extra_results
            )
            entry["visualizations"] = list(result.get("visualizations") or [])
            entry["preprocessing"] = result.get("preprocessing") or {}
            entry["correlation"] = trial_context._extra_correlation
        except Cancelled:
            raise
        except Exception as exc:
            # 单次试验失败不应终止整个搜索，记录后继续下一次。
            traceback.print_exc()
            entry["status"] = "error"
            entry["error"] = f"{type(exc).__name__}: {exc}"
            context.log(f"第 {index} 次试验失败：{entry['error']}")

        entry["value"] = _optimization_metric_value(
            entry.get("metrics") or {}, metric_id
        )
        entry["duration_ms"] = int((time.time() - trial_started_at) * 1000)
        history.append(entry)

        _emit(
            {
                "type": "trial_completed",
                "index": index,
                "total": total,
                "status": entry["status"],
                "metric": metric_id,
                "value": entry["value"],
                "parameters": values,
                "durationMs": entry["duration_ms"],
                "error": entry.get("error"),
            }
        )

        if entry["status"] == "success" and entry["value"] is not None:
            better = best is None
            if not better:
                better = (
                    entry["value"] > best["value"]
                    if goal == "maximize"
                    else entry["value"] < best["value"]
                )
            if better:
                best = entry
                _emit(
                    {
                        "type": "best_updated",
                        "index": index,
                        "total": total,
                        "metric": metric_id,
                        "value": entry["value"],
                        "parameters": values,
                    }
                )
                context.log(
                    f"当前最优：第 {index} 次试验 "
                    f"{_OPTIMIZATION_METRIC_LABELS[metric_id]}={entry['value']:.4f}"
                )

    if best is None:
        raise RuntimeError(
            f"全部 {total} 次试验都没有得到可用的 {_OPTIMIZATION_METRIC_LABELS[metric_id]} 指标"
        )

    metric_label = _OPTIMIZATION_METRIC_LABELS[metric_id]
    parameter_names: list[str] = []
    for item in trials:
        for name in item.get("parameters") or {}:
            if name not in parameter_names:
                parameter_names.append(name)

    # 搜索记录同时落盘（csv + json），与 C# 侧保存的优化记录互为备份。
    history_columns = ["试验", "状态"] + parameter_names + [metric_label, "耗时(ms)"]
    history_rows = []
    for entry in history:
        history_rows.append(
            [entry["index"], entry["status"]]
            + [entry["parameters"].get(name, "") for name in parameter_names]
            + [
                "NA" if entry["value"] is None else round(entry["value"], 6),
                entry["duration_ms"],
            ]
        )
    try:
        with (output_dir / "optimization_history.csv").open(
            "w", newline="", encoding="utf-8-sig"
        ) as handle:
            writer = csv.writer(handle)
            writer.writerow(history_columns)
            writer.writerows(history_rows)
    except OSError as exc:
        context.log(f"搜索记录写入失败：{exc}")

    optimization_block = {
        "method": str(spec.get("method") or "random"),
        "metric": metric_id,
        "metricLabel": metric_label,
        "goal": goal,
        "validation": str(spec.get("validation") or "holdout"),
        "trialCount": total,
        "seed": spec.get("seed"),
        "durationMs": int((time.time() - started_at) * 1000),
        "bestTrial": best["index"],
        "bestValue": best["value"],
        "bestParameters": best["parameters"],
        "history": [
            {
                "index": entry["index"],
                "status": entry["status"],
                "parameters": entry["parameters"],
                "value": entry["value"],
                "durationMs": entry["duration_ms"],
                "error": entry.get("error"),
            }
            for entry in history
        ],
    }
    try:
        _write_result(output_dir / "optimization.json", optimization_block)
    except OSError as exc:
        context.log(f"优化摘要写入失败：{exc}")

    # 最优试验的产物、结果、图件作为本次运行的主结果对外呈现。
    # 试验产物原本落在 trials/trial_NNN 下，这里复制到 best_trial，
    # 让结果面板、导出与绘图都只依赖输出目录下的一层相对路径。
    best_dir = trials_root / f"trial_{best['index']:03d}"
    staging = output_dir / "best_trial"
    try:
        if staging.exists():
            shutil.rmtree(staging)
        shutil.copytree(best_dir, staging)
    except OSError as exc:
        context.log(f"最优试验产物复制失败：{exc}")

    artifacts = _normalize_artifacts(staging, best.get("raw_artifacts") or [])
    for item in artifacts:
        item["path"] = f"best_trial/{item['path']}"
    artifacts.append(
        {
            "name": "optimization_history.csv",
            "path": "optimization_history.csv",
            "kind": "csv",
        }
    )
    artifacts.append(
        {"name": "optimization.json", "path": "optimization.json", "kind": "json"}
    )
    results = _normalize_results(staging, best.get("raw_results") or [])
    for item in results:
        if item.get("path"):
            item["path"] = f"best_trial/{item['path']}"
    results.append(
        {
            "type": "table",
            "title": "参数搜索记录",
            "description": f"共 {total} 次试验，按试验顺序记录每次的参数与指标。",
            "columns": history_columns,
            "rows": history_rows,
        }
    )
    results.append(
        {
            "type": "table",
            "title": "最优参数",
            "description": f"第 {best['index']} 次试验给出最优 {metric_label}。",
            "columns": ["参数", "取值"],
            "rows": [
                [name, best["parameters"].get(name, "")] for name in parameter_names
            ]
            + [[metric_label, round(best["value"], 6)]],
        }
    )
    visualizations = _normalize_visualizations(
        staging, best.get("visualizations") or []
    )
    for item in visualizations:
        item["data"] = f"best_trial/{item['data']}"

    metrics = dict(best.get("metrics") or {})
    metrics["优化试验次数"] = total
    metrics["优化指标"] = metric_label
    metrics["最优试验序号"] = best["index"]

    preprocessing = best.get("preprocessing")
    if not isinstance(preprocessing, dict) or not preprocessing:
        preprocessing = request.get("preprocessing") or {}

    payload = {
        "runId": context.run_id,
        "status": "success",
        "summary": (
            f"参数优化完成：共 {total} 次试验，最优 {metric_label} = "
            f"{best['value']:.4f}（第 {best['index']} 次试验）"
        ),
        "metrics": metrics,
        "artifacts": artifacts,
        "results": results,
        "visualizations": visualizations,
        "preprocessing": dict(preprocessing),
        "optimization": optimization_block,
    }
    if best.get("correlation") is not None:
        payload["correlation"] = best["correlation"]

    _emit(
        {
            "type": "optimization_completed",
            "total": total,
            "metric": metric_id,
            "value": best["value"],
            "bestTrial": best["index"],
            "parameters": best["parameters"],
        }
    )
    return payload


def _write_result(result_path: Path, payload: dict) -> None:
    result_path.parent.mkdir(parents=True, exist_ok=True)
    temp_path = result_path.with_suffix(result_path.suffix + ".tmp")
    temp_path.write_text(
        json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    os.replace(temp_path, result_path)


def _load_callable(plugin_dir: Path, entry_point: str):
    parts = entry_point.split(":", 1)
    if len(parts) != 2:
        raise ValueError("entryPoint 必须形如 algorithm.py:run")
    relative_file, function_name = parts[0], parts[1]
    file_path = (plugin_dir / relative_file).resolve()
    try:
        file_path.relative_to(plugin_dir)
    except ValueError as exc:
        raise ValueError("entryPoint 不能离开插件目录") from exc
    if not file_path.is_file():
        raise FileNotFoundError(f"插件入口文件不存在：{relative_file}")

    sys.path.insert(0, str(plugin_dir))
    module_name = f"plugin_{plugin_dir.name}_{file_path.stem}"
    spec = importlib.util.spec_from_file_location(module_name, file_path)
    if spec is None or spec.loader is None:
        raise ImportError(f"无法加载插件模块：{relative_file}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    function = getattr(module, function_name, None)
    if not callable(function):
        raise AttributeError(f"插件入口不可调用：{entry_point}")
    return function


def _normalize_artifacts(output_dir: Path, raw_artifacts) -> list[dict]:
    artifacts: list[dict] = []
    for item in raw_artifacts or []:
        if isinstance(item, str):
            name, path, kind = Path(item).name, item, Path(item).suffix.lstrip(".")
        elif isinstance(item, dict):
            path = str(item.get("path", ""))
            name = str(item.get("name") or Path(path).name)
            kind = str(item.get("kind") or Path(path).suffix.lstrip("."))
        else:
            raise TypeError("artifacts 必须是字符串或对象")
        if not path:
            raise ValueError("artifact 缺少 path")
        full_path = (
            (output_dir / path).resolve()
            if not os.path.isabs(path)
            else Path(path).resolve()
        )
        try:
            full_path.relative_to(output_dir.resolve())
        except ValueError as exc:
            raise ValueError(f"artifact 必须位于输出目录：{path}") from exc
        if not full_path.is_file():
            raise FileNotFoundError(f"artifact 不存在：{path}")
        artifacts.append(
            {
                "name": name,
                "path": os.path.relpath(full_path, output_dir.resolve()).replace(
                    os.sep, "/"
                ),
                "kind": kind,
            }
        )
    return artifacts


_RESULT_TYPES = {
    "metric",
    "table",
    "image",
    "plot",
    "log",
    "model",
    "file",
}


def _normalize_results(output_dir: Path, raw_results) -> list[dict]:
    """把插件返回的结果清单规范化，路径一律落回本次运行的 artifacts 目录。

    结果项协议：{type, title, description?, value?, columns?/rows?, path?, kind?}
    类型只能是 metric/table/image/plot/log/model/file，插件不自报类型时按字段推断。
    """
    results: list[dict] = []
    for index, item in enumerate(raw_results or []):
        if not isinstance(item, dict):
            raise TypeError(f"results[{index}] 必须是对象")
        item_type = str(item.get("type") or "").strip().lower()
        if not item_type:
            # 未声明类型时按内容推断，避免插件因缺字段直接失败。
            if item.get("columns") and item.get("rows"):
                item_type = "table"
            elif item.get("path"):
                item_type = "file"
            elif item.get("value") is not None:
                item_type = "metric"
            else:
                item_type = "log"
        if item_type not in _RESULT_TYPES:
            raise ValueError(
                f"results[{index}] 类型不受支持：{item_type}，"
                f"可选：{'、'.join(sorted(_RESULT_TYPES))}"
            )

        normalized: dict = {"type": item_type}
        title = str(item.get("title") or "").strip()
        if title:
            normalized["title"] = title
        description = str(item.get("description") or "").strip()
        if description:
            normalized["description"] = description

        if item_type in {"metric", "log"}:
            if item_type == "log":
                normalized["value"] = str(item.get("value") or item.get("text") or "")
            elif "value" in item:
                normalized["value"] = item["value"]
            else:
                raise ValueError(f"results[{index}]（{item_type}）缺少 value")

        if item_type == "table":
            columns = [str(column) for column in (item.get("columns") or [])]
            rows = [
                [("" if cell is None else cell) for cell in row]
                for row in (item.get("rows") or [])
            ]
            if not columns and not rows:
                raise ValueError(f"results[{index}]（table）缺少 columns 或 rows")
            normalized["columns"] = columns
            normalized["rows"] = rows

        path_text = str(item.get("path") or "").strip()
        if path_text:
            full_path = (
                (output_dir / path_text).resolve()
                if not os.path.isabs(path_text)
                else Path(path_text).resolve()
            )
            try:
                full_path.relative_to(output_dir.resolve())
            except ValueError as exc:
                raise ValueError(
                    f"results[{index}] 的 path 必须位于输出目录：{path_text}"
                ) from exc
            if not full_path.is_file():
                raise FileNotFoundError(f"results[{index}] 的 path 不存在：{path_text}")
            normalized["path"] = os.path.relpath(
                full_path, output_dir.resolve()
            ).replace(os.sep, "/")
            kind = str(item.get("kind") or full_path.suffix.lstrip(".")).strip()
            if kind:
                normalized["kind"] = kind
        elif item_type in {"image", "plot", "model", "file"}:
            raise ValueError(f"results[{index}]（{item_type}）缺少 path")

        results.append(normalized)
    return results


def _normalize_visualizations(output_dir: Path, raw_visualizations) -> list[dict]:
    """把插件声明的图件描述规范化。

    图件协议：{id?, title?, template, data, mapping?, options?, note?}
    - template 必须写全模板 ID（如 builtin.scatter-fit），由基座注册表解析。
    - data 是相对本次运行产物目录的数据文件路径，越界或缺失的图件直接丢弃，
      不影响其余结果，也不让一次绘图声明失败拖垮整个运行。
    """
    if raw_visualizations is None:
        return []
    if not isinstance(raw_visualizations, (list, tuple)):
        raise TypeError("visualizations 必须是数组")

    root = output_dir.resolve()
    normalized: list[dict] = []
    for index, item in enumerate(raw_visualizations):
        if not isinstance(item, dict):
            raise TypeError(f"visualizations[{index}] 必须是对象")
        template = str(item.get("template") or "").strip()
        data_text = str(item.get("data") or "").strip()
        if not template or not data_text:
            raise ValueError(f"visualizations[{index}] 缺少 template 或 data")
        full_path = (
            (root / data_text).resolve()
            if not os.path.isabs(data_text)
            else Path(data_text).resolve()
        )
        try:
            relative = full_path.relative_to(root)
        except ValueError as exc:
            raise ValueError(
                f"visualizations[{index}] 的 data 必须位于输出目录：{data_text}"
            ) from exc
        # 数据文件由插件自己产出，缺失通常意味着声明写错，直接跳过并在日志里说明。
        if not full_path.is_file():
            continue

        entry: dict = {"template": template, "data": relative.as_posix()}
        identifier = str(item.get("id") or "").strip()
        if identifier:
            entry["id"] = identifier
        title = str(item.get("title") or "").strip()
        if title:
            entry["title"] = title
        note = str(item.get("note") or "").strip()
        if note:
            entry["note"] = note
        mapping = item.get("mapping")
        if isinstance(mapping, dict):
            entry["mapping"] = {
                str(key): str(value).strip()
                for key, value in mapping.items()
                if str(value).strip()
            }
        options = item.get("options")
        if isinstance(options, dict):
            entry["options"] = options
        normalized.append(entry)
    return normalized


def main() -> int:
    parser = argparse.ArgumentParser(description="插件驱动的科研算法集成平台统一运行器")
    parser.add_argument("--request", required=True, help="request.json 路径")
    parser.add_argument("--plugin-dir", required=True, help="插件目录")
    args = parser.parse_args()

    request_path = Path(args.request).resolve()
    plugin_dir = Path(args.plugin_dir).resolve()
    request = json.loads(request_path.read_text(encoding="utf-8-sig"))

    run_id = str(request.get("runId", "unknown"))
    global _RUN_ID
    _RUN_ID = run_id
    output_dir = Path(
        request.get("outputDir", str(request_path.parent / "artifacts"))
    ).resolve()
    output_dir.mkdir(parents=True, exist_ok=True)
    result_path = Path(
        request.get("resultPath", str(request_path.parent / "result.json"))
    ).resolve()

    context = PluginContext(run_id, output_dir)

    # 插件中的 print 一律走 stderr，stdout 只保留协议 JSONL。
    sys.stdout = sys.stderr
    try:
        context.report_progress(0, "准备运行")
        context.log("正在加载插件模块…")
        function = _load_callable(
            plugin_dir, str(request.get("entryPoint", "algorithm.py:run"))
        )
        # 模块加载完成后再监听取消，避免阻塞式 stdin 读取干扰 C 扩展初始化。
        threading.Thread(target=_listen_stdin, daemon=True).start()
        _STDIN_READY.wait(timeout=1.0)
        context.log("插件模块加载完成。")
        run_mode = str(request.get("runMode") or "normal").strip().lower()
        if run_mode == "optimization":
            # 参数优化：同一进程内顺序执行多次试验，不额外起子进程。
            payload = _run_optimization(context, request, function, output_dir)
            context.report_progress(100, "优化完成")
            _write_result(result_path, payload)
            _emit({"type": "result", **payload})
            return 0
        result = function(
            context, request.get("inputs", {}), request.get("parameters", {})
        )
        if not isinstance(result, dict):
            raise TypeError("插件 run() 必须返回 dict")

        context.check_cancelled()
        metrics = dict(context._extra_metrics)
        plugin_metrics = result.get("metrics") or {}
        if not isinstance(plugin_metrics, dict):
            raise TypeError("插件 metrics 必须是 dict")
        # 插件自己的指标优先，不会被平台自动指标覆盖。
        metrics.update(plugin_metrics)
        raw_artifacts = list(result.get("artifacts") or [])
        raw_artifacts.extend(context._extra_artifacts)
        artifacts = _normalize_artifacts(output_dir, raw_artifacts)
        # 结果清单：插件 run() 返回的 results 与 context.add_result() 登记的合并。
        raw_results = list(result.get("results") or [])
        raw_results.extend(context._extra_results)
        results = _normalize_results(output_dir, raw_results)
        # 图件声明：与 results/artifacts 并列，由基座按模板 ID 渲染，插件不写界面代码。
        visualizations = _normalize_visualizations(
            output_dir, result.get("visualizations")
        )
        payload = {
            "runId": run_id,
            "status": "success",
            "summary": str(result.get("summary", "运行完成")),
            "metrics": metrics,
            "artifacts": artifacts,
            "results": results,
            "visualizations": visualizations,
        }
        # 实际使用的预处理策略：插件返回优先，否则回落基座声明的声明值。
        preprocessing = result.get("preprocessing")
        if not isinstance(preprocessing, dict) or not preprocessing:
            preprocessing = request.get("preprocessing") or {}
        payload["preprocessing"] = dict(preprocessing)
        # 界面用的结构化分析结果（目前只有相关性分析），插件不返回时留空。
        if context._extra_correlation is not None:
            payload["correlation"] = context._extra_correlation
        context.report_progress(100, "完成")
        _write_result(result_path, payload)
        _emit({"type": "result", **payload})
        return 0
    except Cancelled:
        payload = {
            "runId": run_id,
            "status": "cancelled",
            "summary": "用户取消了运行",
            "metrics": {},
            "artifacts": [],
            "results": [],
            "visualizations": [],
        }
        _write_result(result_path, payload)
        _emit({"type": "cancelled", "message": payload["summary"]})
        return 0
    except Exception as exc:
        traceback.print_exc()
        payload = {
            "runId": run_id,
            "status": "error",
            "summary": f"{type(exc).__name__}: {exc}",
            "metrics": {},
            "artifacts": [],
            "results": [],
            "visualizations": [],
        }
        _write_result(result_path, payload)
        _emit({"type": "error", "message": payload["summary"]})
        return 1
    finally:
        sys.stdout = _PROTOCOL_STDOUT


if __name__ == "__main__":
    sys.exit(main())
