# -*- coding: utf-8 -*-
"""
砂厚预测（集成 MLP · 虚拟样本 · 超参搜索）
==========================================
功能：
    把 pipeline/ 下 13 个阶段脚本串成一条完整流程，并支持**一次运行多个数据集文件夹**：
        阶段 1  属性解析        read_attributes        属性文件 → 单属性 CSV
        阶段 2  按坐标合并      merge_by_xy            多属性 → attributes.csv
        阶段 3  缺失值清洗      clean_missing          去掉含缺测的行
        阶段 4  零值/异常清洗   drop_zero_values       按 zero_rule 去零
        阶段 5  井点取样        extract_well_samples   标签表 + 属性 → train_samples
        阶段 6  特征筛选        rank_features          互信息 / 秩相关 → top_k
        阶段 7  虚拟样本        generate_virtual_samples 井周环状虚拟样本
        阶段 8  集成训练        train_ensemble         多随机种子 MLP + 留一井 OOF
        阶段 9  超参搜索        tune_hyperparams       随机搜索 + 最优参数重训
        阶段 10 精度与图件      report_metrics         R²/RMSE/MAE + 图件
        阶段 11 网格预测        predict_grid           全区砂厚预测网格
        阶段 12 FSASCII 导出    export_fsasci          Petrel 可直接加载的网格
        阶段 13 中间件清理      cleanup_intermediate   （默认不执行）

入参（来自 request.json 的 parameters，全部可选）：
    folders          数据集文件夹清单（数组，或换行/分号分隔的字符串）。
                     每一项既可以是「数据根目录」（其下每个子目录是一个层位），
                     也可以是「单个层位子目录」（目录内直接有标签表）。
    layers           层位名过滤（逗号分隔），留空自动识别
    label_file       标签文件名，默认 砂厚.csv
    test_mode        快速自测（缩小规模 + 产物 _test 后缀），默认 False（正式规模）
    n_models         集成模型数，正式规模默认 10
    epochs           训练轮数上限，正式规模默认 1200
    n_trials         超参搜索次数，正式规模默认 12
    skip_tune        跳过阶段 9 超参搜索
    no_clean         保留全部中间文件（默认 True，即不执行阶段 13）
    device           计算设备 auto / cpu / cuda
    seed             随机种子
    use_xy_features  是否把 x/y 坐标当特征
    selected_only    是否只用筛选后的 top_k 特征
    top_k            保留特征数

出参：
    run(context, inputs, parameters) -> dict
        {status, summary, metrics, artifacts, results}
    产物一律落在 context.output_dir（本次运行 artifacts 目录）下的
    `<数据集名>/` 子目录里，登记时用相对路径，满足 runner 的路径约束。

数据流：
    1) 解析参数 → 逐个文件夹探测「根目录 / 层位目录」；
    2) 覆盖 config 模块的路径与规模常量（不改 config.toml，不动外部项目）；
    3) 把 sys.stdout 重定向到 context.log，让 pipeline 的 print 出现在插件页面；
    4) 顺序跑 13 个阶段，每阶段前检查取消、上报进度；
    5) 读 metrics CSV 汇总精度，登记图件/表格/产物；
    6) 跨数据集汇总一张对比表。

约定：
    · 不修改 pipeline/ 下任何脚本，只覆盖 config 模块的模块级常量；
    · 单数据集失败不拖垮其它数据集，最后再统一汇报；
    · 取消通过 runner 的 context.check_cancelled() 传递，不吞掉 Cancelled。
"""

from __future__ import annotations

import csv
import os
import sys
import traceback
from pathlib import Path

# 无界面运行：绘图只 savefig，强制 Agg 后端，避免抢前台窗口或依赖 tkinter。
os.environ.setdefault("MPLBACKEND", "Agg")

# ======================================================================
# 0. 路径常量
# ======================================================================
PLUGIN_DIR = Path(__file__).resolve().parent
PIPELINE_DIR = PLUGIN_DIR / "pipeline"

_CFG = None  # 缓存 config 模块，避免重复 import
_BASE_MODEL_PARAMS = None  # config.MODEL_PARAMS 的初始快照，供多次覆盖前归位
_BAD_NAME_CHARS = '<>:"/\\|?*'  # Windows 目录名非法字符


# ======================================================================
# 1. 参数解析小工具
# ======================================================================
def _as_bool(value, default: bool) -> bool:
    """把 JSON 里的布尔/字符串/数字统一成 bool"""
    if value is None:
        return default
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return value != 0
    return str(value).strip().lower() in {"1", "true", "yes", "y", "on", "是"}


def _as_int(value, default: int) -> int:
    """把 JSON 里的整数/浮点/字符串统一成 int，非法值退回默认值"""
    if value is None or value == "":
        return default
    try:
        return int(float(str(value).strip()))
    except (TypeError, ValueError):
        return default


def _split_list(value) -> list[str]:
    """把数组或「逗号/分号/换行分隔的字符串」拆成去空的字符串列表"""
    if value is None:
        return []
    if isinstance(value, (list, tuple)):
        raw = [str(item) for item in value]
    else:
        text = str(value).replace(";", "\n").replace(",", "\n").replace("，", "\n")
        raw = text.splitlines()
    return [item.strip() for item in raw if str(item).strip()]


def _parse_folders(parameters: dict, inputs: dict) -> list[Path]:
    """解析数据集文件夹清单，兼容「界面传数组」与「手填字符串」两种写法"""
    items = _split_list(parameters.get("folders"))
    if not items:
        # 界面没填 folders 时，退回 plugin.json 里声明的 datasets 输入项。
        for key, payload in (inputs or {}).items():
            if not isinstance(payload, dict):
                continue
            path = str(payload.get("path") or "").strip()
            if path:
                items.append(path)
        items = [item for item in items if item.strip()]

    seen: set[str] = set()
    folders: list[Path] = []
    for item in items:
        path = Path(item).expanduser()
        try:
            resolved = path.resolve()
        except OSError:
            resolved = path
        marker = str(resolved).lower()
        if marker in seen:
            continue
        seen.add(marker)
        folders.append(resolved)
    return folders


# ======================================================================
# 2. stdout 重定向：把 pipeline 的 print 转成 context.log
# ======================================================================
class _LogStream:
    """按行把写入内容转交 context.log 的文本流。

    runner.py 在调用插件前已经把 sys.stdout 指向 stderr，而基座只把 `log`
    事件转发给插件页面、`stderr` 只写进主窗口日志。因此这里接手 stdout，
    逐行调用 context.log，用户在插件页面上就能看到阶段进度。
    """

    encoding = "utf-8"
    errors = "replace"

    def __init__(self, context, passthrough):
        self._context = context
        self._passthrough = passthrough
        self._buffer = ""

    def write(self, text) -> int:  # noqa: D401 - 模拟文件对象
        if not text:
            return 0
        self._buffer += str(text)
        while "\n" in self._buffer:
            line, self._buffer = self._buffer.split("\n", 1)
            self._emit(line)
        return len(text)

    def flush(self) -> None:
        if self._buffer:
            self._emit(self._buffer)
            self._buffer = ""

    def isatty(self) -> bool:
        return False

    def writable(self) -> bool:
        return True

    def readable(self) -> bool:
        return False

    def fileno(self):
        return self._passthrough.fileno()

    def _emit(self, line: str) -> None:
        text = line.rstrip()
        if not text:
            return
        try:
            self._context.log(text)
        except Exception:  # noqa: BLE001 - 日志失败绝不能影响计算
            pass


# ======================================================================
# 3. 进度
# ======================================================================
class _Progress:
    """把「第几个数据集的第几个阶段」折算成整体百分比。"""

    def __init__(self, context, total_steps: int):
        self._context = context
        self._total = max(1, total_steps)
        self._done = 0

    def tick(self, message: str) -> None:
        self._done += 1
        # 留 1% 给收尾登记，避免 100% 之后还在写文件。
        percent = min(99.0, self._done / self._total * 100.0)
        try:
            self._context.report_progress(percent, message)
            self._context.log(f"[{self._done}/{self._total}] {message}")
        except Exception:  # noqa: BLE001
            pass


# ======================================================================
# 4. 数据集探测
# ======================================================================
def _safe_name(text: str) -> str:
    """把任意字符串压成合法的目录名"""
    cleaned = "".join("_" if ch in _BAD_NAME_CHARS else ch for ch in str(text))
    cleaned = cleaned.strip(" .")
    return cleaned or "dataset"


def _unique_name(base: str, used: set[str]) -> str:
    """在已分配名字集合里取一个不冲突的目录名（不依赖磁盘是否已存在）"""
    candidate = base
    index = 2
    while candidate.lower() in used:
        candidate = f"{base}_{index}"
        index += 1
    used.add(candidate.lower())
    return candidate


def _resolve_dataset(entry: Path, label_file: str, layers_filter: list[str]) -> dict:
    """判断一个文件夹是「数据根目录」还是「单个层位目录」。

    Args:
        entry: 用户添加的文件夹
        label_file: 标签文件名，例如 砂厚.csv
        layers_filter: 用户指定的层位白名单，空表示不过滤
    Returns:
        dict(data_root, layers, kind)
    Raises:
        FileNotFoundError: 目录不存在，或找不到任何含标签表的层位
    """
    if not entry.exists():
        raise FileNotFoundError(f"文件夹不存在：{entry}")
    if not entry.is_dir():
        raise NotADirectoryError(f"不是文件夹：{entry}")

    if (entry / label_file).is_file():
        # 单个层位子目录：DATA_ROOT 取父目录，层位就是自己的名字。
        data_root, layers, kind = entry.parent, [entry.name], "层位目录"
    else:
        data_root = entry
        layers = [
            child.name
            for child in sorted(data_root.iterdir())
            if child.is_dir() and (child / label_file).is_file()
        ]
        kind = "数据根目录"
        if not layers:
            raise FileNotFoundError(
                f"{entry} 下没有任何子目录包含标签表「{label_file}」；"
                f"请选择数据根目录（其下每个子目录是一层位）或直接选择层位子目录。"
            )

    if layers_filter:
        filtered = [name for name in layers if name in layers_filter]
        if not filtered:
            raise FileNotFoundError(
                f"{entry} 中找不到层位 {layers_filter}（可用层位：{layers}）"
            )
        layers = filtered

    return {"data_root": data_root, "layers": layers, "kind": kind}


# ======================================================================
# 5. config 模块加载与逐数据集重绑
# ======================================================================
def _load_config():
    """首次调用时把 pipeline/ 加进 sys.path 并 import config"""
    global _CFG
    if _CFG is not None:
        return _CFG
    if str(PIPELINE_DIR) not in sys.path:
        sys.path.insert(0, str(PIPELINE_DIR))
    toml_path = PIPELINE_DIR / "config.toml"
    if not toml_path.is_file():
        raise FileNotFoundError(f"缺少算法配置文件：{toml_path}")
    import config as cfg  # noqa: N813 - 保持与 pipeline 脚本一致的别名风格

    _CFG = cfg
    return cfg


def _apply_model_params(cfg, options: dict) -> None:
    """把界面/优化下发模型超参写进 config.MODEL_PARAMS。

    参数优化时基座会把每次试验的 hidden_dim/dropout/lr/weight_decay 合并进
    parameters，这里负责真正让它们生效；未提供的键保持 config.toml 的默认值。
    每次调用都先回到初始快照，避免上一次试验的取值污染下一次试验。
    """
    global _BASE_MODEL_PARAMS
    if _BASE_MODEL_PARAMS is None:
        _BASE_MODEL_PARAMS = dict(getattr(cfg, "MODEL_PARAMS", {}))
    merged = dict(_BASE_MODEL_PARAMS)
    for key in ("hidden_dim", "dropout", "lr", "weight_decay"):
        value = options.get(key)
        if value is None:
            continue
        try:
            merged[key] = int(value) if key == "hidden_dim" else float(value)
        except (TypeError, ValueError):
            continue
    cfg.MODEL_PARAMS = merged


def _apply_settings(cfg, plan: dict, out_root: Path, options: dict) -> None:
    """把一个数据集的路径/开关写进 config 模块的模块级常量。

    只改属性，不碰 config.toml，也不依赖 [[datasets]]/apply_dataset。
    """
    layers = list(plan["layers"])
    cfg.DATA_ROOT = plan["data_root"]
    cfg.OUT_ROOT = out_root
    cfg.FIG_DIR = out_root / "figures"
    cfg.PRED_DIR = out_root / "prediction"
    cfg.PETREL_DIR = out_root / "petrel"

    cfg.LABEL_FILE = options["label_file"]
    cfg.ALL_LAYERS = layers
    cfg.LAYERS = layers
    cfg.ONLY_FIRST_LAYER = False

    cfg.TEST_MODE = options["test_mode"]
    cfg.SEED = options["seed"]
    cfg.DEVICE = options["device"]
    cfg.USE_XY_FEATURES = options["use_xy_features"]
    cfg.SELECTED_ONLY = options["selected_only"]
    cfg.TOP_K = options["top_k"]
    cfg.CLEAN_INTERMEDIATE = not options["no_clean"]

    # 先按 test_mode 回到「正式值快照」再套缩放，最后才允许用户显式覆盖规模。
    scale = getattr(cfg, "_apply_scale", None)
    if scale is None:
        raise AttributeError(
            "pipeline/config.py 里找不到 _apply_scale()，无法按 test_mode 归位运行规模；"
            "请检查 config.py 是否被上游改过。"
        )
    scale(options["test_mode"])
    if not options["test_mode"]:
        cfg.N_MODELS = options["n_models"]
        cfg.EPOCHS = options["epochs"]
        cfg.N_TRIALS = options["n_trials"]

    # 模型超参（hidden_dim/dropout/lr/weight_decay）：常规运行时取界面值，
    # 参数优化时由基座把每次试验的取值合并进 parameters，一并生效。
    _apply_model_params(cfg, options)


# ======================================================================
# 5b. FSASCI 网格几何兜底（源属性是散点文本时）
# ======================================================================
_GRID_SIZE_RE = None
_GRID_SPACE_RE = None


def _geometry_from_scatter_header(cfg, layer: str) -> dict | None:
    """从 Petrel 散点文本头部解析网格几何（``# Grid_size`` / ``# Grid_space``）。

    导出的散点文件头部形如::

        # Grid_size: 240 x 327
        # Grid_space: 136250.000000,148200.000000,2041900.000000,2058200.000000

    ``Grid_size`` 是「第一维 × 第二维」，``Grid_space`` 是
    「起1, 止1, 起2, 止2」（单位与工程一致）。不同版本导出时两个方向的先后
    可能互换，所以这里用「两个方向算出的间距是否相等」来判定哪一维是 x。

    Args:
        cfg:   pipeline 的 config 模块
        layer: 层位名
    Returns:
        read_fsasci 兼容的 meta；头部缺失或自相矛盾时返回 None
    """
    global _GRID_SIZE_RE, _GRID_SPACE_RE
    if _GRID_SIZE_RE is None:
        import re

        _GRID_SIZE_RE = re.compile(r"#\s*Grid_size\s*:\s*(\d+)\s*[xX*]\s*(\d+)")
        _GRID_SPACE_RE = re.compile(r"#\s*Grid_space\s*:\s*([-\d.eE+,\s]+)")

    layer_dir = Path(cfg.DATA_ROOT) / layer
    if not layer_dir.is_dir():
        return None

    for fp in sorted(layer_dir.iterdir()):
        if not fp.is_file() or fp.suffix.lower() in cfg.SKIP_EXT:
            continue
        try:
            with open(fp, encoding="utf-8", errors="ignore") as handle:
                head = "".join(next(handle, "") for _ in range(40))
        except OSError:
            continue

        size = _GRID_SIZE_RE.search(head)
        space = _GRID_SPACE_RE.search(head)
        if not size or not space:
            continue

        dim_a, dim_b = int(size.group(1)), int(size.group(2))
        try:
            nums = [float(t) for t in space.group(1).split(",") if t.strip()]
        except ValueError:
            continue
        if len(nums) < 4:
            continue

        p0, p1, p2, p3 = nums[0], nums[1], nums[2], nums[3]
        span_a, span_b = abs(p1 - p0), abs(p3 - p2)
        if span_a <= 0 or span_b <= 0:
            continue

        # 判定哪一维落在 x 方向：看两种假设下算出的间距是否自洽
        straight_ok = abs(span_a / (dim_a - 1) - span_b / (dim_b - 1)) <= 1e-6 * max(
            span_b / (dim_b - 1), 1.0
        )
        swapped_ok = abs(span_b / (dim_a - 1) - span_a / (dim_b - 1)) <= 1e-6 * max(
            span_a / (dim_b - 1), 1.0
        )
        if straight_ok:
            ncol, nrow = dim_a, dim_b
            xmin, xmax = min(p0, p1), max(p0, p1)
            ymin, ymax = min(p2, p3), max(p2, p3)
        elif swapped_ok:
            ncol, nrow = dim_b, dim_a
            xmin, xmax = min(p2, p3), max(p2, p3)
            ymin, ymax = min(p0, p1), max(p0, p1)
        else:
            continue

        if nrow < 2 or ncol < 2:
            continue
        dx = (xmax - xmin) / (ncol - 1)
        dy = (ymax - ymin) / (nrow - 1)
        if dx <= 0 or dy <= 0:
            continue

        print(
            f"  ℹ️ 源属性是散点文本（{fp.name} 头部含 Grid_size/Grid_space），"
            f"按原始网格导出：\n"
            f"     x {xmin:.2f}~{xmax:.2f} / y {ymin:.2f}~{ymax:.2f}，"
            f"间距 {dx:.3f}×{dy:.3f}，网格 {nrow}×{ncol}"
        )
        return {
            "lim": [xmin, xmax, ymin, ymax, 0.0, 0.0],
            "inc": [dx, dy],
            "nrow": nrow,
            "ncol": ncol,
            "n_total": nrow * ncol,
            "n_valid": nrow * ncol,
        }
    return None


def _geometry_from_grid(cfg, layer: str) -> dict:
    """从阶段 4 产出的全区网格坐标反推 FSASCI 网格几何（头部不可用时的兜底）。

    背景：pipeline 里的 ``fsasci_io.grid_header()`` 只认 FSLIMI/FSNROW/FSXINC 头，
    即只支持「FSASCI 网格」作为源属性；而现场数据常见的是 Petrel 导出的
    「五列散点文本」（首行 ``# Type: scattered data``），此时阶段 1~11 全靠
    ``parse_scattered()`` 正常跑完，但阶段 12 会因找不到 FSASCI 文件而抛
    ``FileNotFoundError``。

    先尝试 ``_geometry_from_scatter_header()`` 对齐原始网格；头部缺失时才退到
    ``merged/attributes_clean.csv`` 的唯一坐标反推（此时网格按清洗后范围收缩）。

    Args:
        cfg:   pipeline 的 config 模块（已按当前数据集重绑过路径）
        layer: 层位名
    Returns:
        与 ``read_fsasci()`` 兼容的 meta：lim=[xmin,xmax,ymin,ymax,zmin,zmax]
        （zmin/zmax 由 export_fsasci 自行计算，这里填 0）、inc=[dx,dy]、
        nrow / ncol / n_total / n_valid
    Raises:
        FileNotFoundError: 阶段 4 产物不存在（说明流程没跑到该阶段）
        ValueError:        网格少于 2×2，无法确定间距
    """
    meta = _geometry_from_scatter_header(cfg, layer)
    if meta is not None:
        return meta

    import numpy as np  # 延迟 import：只有走到阶段 12 才需要
    import pandas as pd

    merged_dir = Path(cfg.OUT_ROOT) / layer / "merged"
    candidates = [
        merged_dir / "attributes_clean.csv",  # 阶段 4 产物（首选）
        merged_dir / "attributes_no_na.csv",  # 阶段 3 产物
        merged_dir / "attributes.csv",  # 阶段 2 产物
    ]
    grid_path = next((p for p in candidates if p.is_file()), None)
    if grid_path is None:
        raise FileNotFoundError(
            f"{merged_dir} 下没有 attributes_clean.csv，无法反推网格几何"
        )

    df_xy = pd.read_csv(grid_path, usecols=["x", "y"])
    xs = np.unique(df_xy["x"].to_numpy(dtype=float))
    ys = np.unique(df_xy["y"].to_numpy(dtype=float))
    if xs.size < 2 or ys.size < 2:
        raise ValueError(
            f"{layer} 网格坐标只有 {xs.size}×{ys.size} 个点，无法确定网格间距"
        )

    dx = float(np.min(np.diff(xs)))
    dy = float(np.min(np.diff(ys)))
    xmin, xmax = float(xs[0]), float(xs[-1])
    ymin, ymax = float(ys[0]), float(ys[-1])
    ncol = int(round((xmax - xmin) / dx)) + 1
    nrow = int(round((ymax - ymin) / dy)) + 1

    print(
        f"  ℹ️ 属性文件头部没有 Grid_size/Grid_space，改用阶段 4 网格反推几何：\n"
        f"     x {xmin:.2f}~{xmax:.2f} / y {ymin:.2f}~{ymax:.2f}，"
        f"间距 {dx:.3f}×{dy:.3f}，网格 {nrow}×{ncol}"
    )
    return {
        "lim": [xmin, xmax, ymin, ymax, 0.0, 0.0],
        "inc": [dx, dy],
        "nrow": nrow,
        "ncol": ncol,
        "n_total": nrow * ncol,
        "n_valid": int(len(df_xy)),
    }


def _patch_fsasci_geometry(cfg) -> None:
    """给 ``fsasci_io.grid_header`` 套一层兜底：找不到 FSASCI 文件时反推几何。

    只在内存里替换模块属性，不动 pipeline/ 下的源文件；``export_fsasci`` 是在
    阶段 12 才 ``from fsasci_io import grid_header``，所以能拿到打过补丁的版本。
    """
    import fsasci_io

    if getattr(fsasci_io, "_sand_thickness_patched", False):
        return

    original = fsasci_io.grid_header

    def grid_header(layer: str) -> dict:
        try:
            return original(layer)
        except FileNotFoundError:
            # 层位目录里确实没有 FSASCI 网格 → 走散点文本的几何反推
            return _geometry_from_grid(cfg, layer)

    fsasci_io.grid_header = grid_header
    fsasci_io._sand_thickness_patched = True


# ======================================================================
# 6. 阶段调度
# ======================================================================
def _build_stages(cfg, layers: list[str], options: dict) -> list[tuple[str, callable]]:
    """按当前开关拼出本次要执行的阶段列表（标签, 可调用体）。

    阶段模块在函数内部才 import：这样第一次 import 失败会落进单数据集的
    异常处理里，报错信息能带上具体阶段名。
    """
    skip_tune = options["skip_tune"]
    no_clean = options["no_clean"]

    def stage(name: str, module: str, func: str, *args, **kwargs):
        def _call():
            mod = __import__(module)
            return getattr(mod, func)(*args, **kwargs)

        return (name, _call)

    stages = [
        stage("阶段1 读取属性文件", "read_attributes", "main", layers),
        stage("阶段2 按坐标合并属性", "merge_by_xy", "main", layers),
        stage("阶段3 缺失值清洗", "clean_missing", "main", layers),
        stage("阶段4 零值/异常值清洗", "drop_zero_values", "main", layers),
        stage("阶段5 井点取样", "extract_well_samples", "main", layers),
        stage("阶段6 特征筛选", "rank_features", "main", layers),
        stage("阶段7 生成虚拟样本", "generate_virtual_samples", "main", layers),
        stage("阶段8 训练集成模型", "train_ensemble", "main", layers),
    ]
    if not skip_tune:
        stages.append(stage("阶段9 超参搜索", "tune_hyperparams", "main", layers))
    stages += [
        stage("阶段10 精度评估与图件", "report_metrics", "main", layers),
        # 跳过调参时只能用基础模型预测，避免去读不存在的 best 模型文件。
        stage("阶段11 全区网格预测", "predict_grid", "main", layers, not skip_tune),
        stage("阶段12 导出 FSASCII 网格", "export_fsasci", "main", layers),
    ]
    if not no_clean:
        stages.append(
            stage("阶段13 清理中间文件", "cleanup_intermediate", "main", layers)
        )
    return stages


# ======================================================================
# 7. 产物与结果收集
# ======================================================================
_LAYER_FILES = (
    "feature_scores.csv",
    "selected_features.json",
    "train_samples{suf}.csv",
    "virtual_samples.csv",
    "cv_report{suf}.csv",
    "oof_predictions{suf}.csv",
    "hparam_search{suf}.csv",
    "best_params{suf}.json",
    "ensemble_models{suf}.pt",
    "ensemble_models_best{suf}.pt",
)


def _rel(output_dir: Path, path: Path) -> str | None:
    """把绝对路径转成相对 artifacts 目录的 posix 路径，越界返回 None。

    runner 明确要求 results / artifacts 的 path 必须位于 output_dir 内部，
    否则整次运行会被判为失败，所以这里做一次统一换算与过滤。
    """
    try:
        return Path(path).resolve().relative_to(Path(output_dir).resolve()).as_posix()
    except (OSError, ValueError):
        return None


def _collect_artifacts(
    cfg, layers: list[str], prefix: str, output_dir: Path
) -> list[dict]:
    """挑选值得展示的产物（中间件保留在磁盘上，但不全部塞进结果区）。"""
    suffix = getattr(cfg, "OUT_SUFFIX", "")
    items: list[dict] = []
    seen: set[str] = set()
    root = Path(output_dir)

    def add(path: Path, name: str | None = None, kind: str | None = None) -> None:
        if not path.is_file():
            return
        rel = _rel(root, path)
        if rel is None or rel.lower() in seen:
            return
        seen.add(rel.lower())
        items.append(
            {
                "name": f"{prefix}/{name or path.name}",
                "path": rel,
                "kind": kind or (path.suffix.lstrip(".") or "file"),
            }
        )

    for layer in layers:
        layer_dir = Path(cfg.OUT_ROOT) / layer
        for pattern in _LAYER_FILES:
            file_name = pattern.format(suf=suffix)
            add(layer_dir / file_name, f"{layer}/{file_name}")

    for directory, kind in (
        (Path(cfg.FIG_DIR), None),
        (Path(cfg.PRED_DIR), None),
        (Path(cfg.PETREL_DIR), "fsasci"),
    ):
        if directory.is_dir():
            for path in sorted(directory.iterdir()):
                if path.is_file():
                    add(path, kind=kind)
    return items


def _read_metrics(csv_path: Path) -> list[dict]:
    """读 report_metrics 产出的精度汇总表"""
    if not csv_path.is_file():
        return []
    with csv_path.open("r", encoding="utf-8-sig", newline="") as handle:
        return [dict(row) for row in csv.DictReader(handle)]


def _format_float(text, digits: int = 3) -> str:
    """把指标单元格格式化成固定小数位字符串，失败时原样返回"""
    try:
        return f"{float(text):.{digits}f}"
    except (TypeError, ValueError):
        return "" if text is None else str(text)


def _layer_metrics(rows: list[dict], layer: str) -> dict:
    """从精度表里挑出「本项目集成MLP」与「基线-最近邻井」两行"""
    ours = next(
        (
            row
            for row in rows
            if str(row.get("层位")) == layer and "集成" in str(row.get("方法", ""))
        ),
        None,
    )
    base = next(
        (
            row
            for row in rows
            if str(row.get("层位")) == layer and "基线" in str(row.get("方法", ""))
        ),
        None,
    )
    return {"ours": ours, "baseline": base}


def _build_results(
    cfg,
    plan: dict,
    output_dir: Path,
    metrics_rows: list[dict],
) -> tuple[list[dict], list[list[str]], dict]:
    """为一个数据集生成结果项、跨数据集对比行、以及平台指标字典"""
    results: list[dict] = []
    compare_rows: list[list[str]] = []
    metrics: dict = {}
    prefix = plan["label"]
    root = Path(output_dir)
    suffix = getattr(cfg, "OUT_SUFFIX", "")

    for layer in plan["layers"]:
        picked = _layer_metrics(metrics_rows, layer)
        ours, base = picked["ours"], picked["baseline"]
        if not ours:
            continue
        compare_rows.append(
            [
                prefix,
                layer,
                _format_float(ours.get("R2")),
                _format_float(ours.get("RMSE"), 2),
                _format_float(ours.get("MAE"), 2),
                _format_float(base.get("R2")) if base else "",
                _format_float(base.get("RMSE"), 2) if base else "",
                _format_float(ours.get("n"), 0),
            ]
        )
        for key in ("R2", "RMSE", "MAE"):
            try:
                metrics[f"{prefix}_{layer}_{key}"] = round(float(ours.get(key)), 4)
            except (TypeError, ValueError):
                continue
        # 图件登记成 image，界面可以直接预览。
        for name, title in (
            (f"{layer}_验证精度{suffix}.png", f"{prefix} · {layer} 验证精度"),
            (f"{layer}_砂厚预测图{suffix}.png", f"{prefix} · {layer} 砂厚预测图"),
        ):
            rel = _rel(root, Path(cfg.FIG_DIR) / name)
            if rel:
                results.append(
                    {"type": "image", "title": title, "path": rel, "kind": "png"}
                )
        # 网格预测 CSV 以 file 类型登记，界面可点击定位。
        rel = _rel(root, Path(cfg.PRED_DIR) / f"{layer}_砂厚预测{suffix}.csv")
        if rel:
            results.append(
                {
                    "type": "file",
                    "title": f"{prefix} · {layer} 砂厚预测网格",
                    "description": "逐网格点的砂厚预测值（CSV）",
                    "path": rel,
                    "kind": "csv",
                }
            )

    metrics.pop("__notes__", None)
    if compare_rows:
        results.insert(
            0,
            {
                "type": "table",
                "title": f"{prefix} 精度指标",
                "description": "留一井交叉验证（pooled），基线与本项目方法对比",
                "columns": [
                    "数据集",
                    "层位",
                    "R²",
                    "RMSE",
                    "MAE",
                    "基线R²",
                    "基线RMSE",
                    "样本数",
                ],
                "rows": compare_rows,
            },
        )
    return results, compare_rows, metrics


# ======================================================================
# 8. 主流程
# ======================================================================
def _cancelled_types() -> tuple:
    """拿到 runner 里定义的 Cancelled 异常类，用于「取消必须往上抛」的判断"""
    main_module = sys.modules.get("__main__")
    cls = getattr(main_module, "Cancelled", None)
    if isinstance(cls, type) and issubclass(cls, BaseException):
        return (cls,)
    return ()


def _is_cancelled(exc: BaseException) -> bool:
    types = _cancelled_types()
    if types and isinstance(exc, types):
        return True
    return type(exc).__name__ == "Cancelled"


def run(context, inputs, parameters):  # noqa: C901 - 主流程线性展开更易读
    """插件入口：串起全部阶段并支持多数据集。"""
    parameters = parameters or {}
    inputs = inputs or {}

    options = {
        "label_file": str(parameters.get("label_file") or "砂厚.csv").strip()
        or "砂厚.csv",
        "test_mode": _as_bool(parameters.get("test_mode"), False),
        "no_clean": _as_bool(parameters.get("no_clean"), True),
        "skip_tune": _as_bool(parameters.get("skip_tune"), False),
        "device": str(parameters.get("device") or "auto").strip() or "auto",
        "seed": _as_int(parameters.get("seed"), 2024),
        "use_xy_features": _as_bool(parameters.get("use_xy_features"), True),
        "selected_only": _as_bool(parameters.get("selected_only"), True),
        "top_k": _as_int(parameters.get("top_k"), 5),
        "n_models": _as_int(parameters.get("n_models"), 10),
        "epochs": _as_int(parameters.get("epochs"), 1200),
        "n_trials": _as_int(parameters.get("n_trials"), 12),
        # 模型超参：常规运行取界面值，参数优化时由基座按试验清单逐次覆盖。
        "hidden_dim": parameters.get("hidden_dim"),
        "dropout": parameters.get("dropout"),
        "lr": parameters.get("lr"),
        "weight_decay": parameters.get("weight_decay"),
    }
    layers_filter = _split_list(parameters.get("layers"))

    folders = _parse_folders(parameters, inputs)
    if not folders:
        raise ValueError("请至少添加一个数据集文件夹（数据根目录或层位子目录）。")

    output_dir = Path(context.output_dir)
    output_dir.mkdir(parents=True, exist_ok=True)

    context.log(f"数据集文件夹：{[str(item) for item in folders]}")
    context.log(
        "运行规模："
        + (
            "快速自测（test_mode，产物带 _test 后缀）"
            if options["test_mode"]
            else "正式规模"
        )
        + f" | 模型数 {options['n_models']} | 轮数 {options['epochs']} | 调参 {options['n_trials']} 次"
        + (" | 跳过调参" if options["skip_tune"] else "")
        + (" | 保留中间文件" if options["no_clean"] else " | 运行结束清理中间文件")
    )
    if options["test_mode"]:
        context.log(
            "提示：test_mode 下模型数/轮数/调参次数会被缩放，界面上的规模参数不生效。"
        )

    # ---- 先探测全部数据集，避免跑到一半才发现路径不对 ----
    plans: list[dict] = []
    failures: list[str] = []
    used_names: set[str] = set()
    for index, entry in enumerate(folders, start=1):
        try:
            plan = _resolve_dataset(Path(entry), options["label_file"], layers_filter)
        except Exception as exc:  # noqa: BLE001
            context.log(f"[跳过] {entry}：{exc}")
            failures.append(f"{entry}：{exc}")
            continue
        base = _safe_name(Path(entry).name or f"dataset{index}")
        plan["entry"] = Path(entry)
        plan["label"] = _unique_name(base, used_names)
        plan["out_root"] = output_dir / plan["label"]
        plan["out_root"].mkdir(parents=True, exist_ok=True)
        context.log(
            f"识别 {plan['kind']}：{entry} → 层位 {plan['layers']}（数据根目录 {plan['data_root']}）"
        )
        plans.append(plan)

    if not plans:
        raise FileNotFoundError("没有任何可用的数据集文件夹：\n" + "\n".join(failures))

    cfg = _load_config()
    # 源属性若是散点文本（非 FSASCI 网格），阶段 12 需要几何兜底。
    _patch_fsasci_geometry(cfg)

    steps_per_plan = (
        12 + (0 if options["skip_tune"] else 1) + (0 if options["no_clean"] else 1)
    )
    progress = _Progress(context, steps_per_plan * len(plans))

    original_stdout = sys.stdout
    sys.stdout = _LogStream(context, original_stdout)
    all_artifacts: list[dict] = []
    all_results: list[dict] = []
    all_compare: list[list[str]] = []
    all_metrics: dict = {}

    try:
        for plan in plans:
            prefix = plan["label"]
            context.log("=" * 60)
            context.log(f"▶ 数据集 {prefix} | 层位 {plan['layers']}")
            try:
                _apply_settings(cfg, plan, plan["out_root"], options)
                stages = _build_stages(cfg, plan["layers"], options)
                for name, action in stages:
                    context.check_cancelled()
                    progress.tick(f"{prefix} · {name}")
                    action()

                metrics_csv = (
                    Path(cfg.FIG_DIR) / f"metrics{getattr(cfg, 'OUT_SUFFIX', '')}.csv"
                )
                metrics_rows = _read_metrics(metrics_csv)
                artifacts = _collect_artifacts(cfg, plan["layers"], prefix, output_dir)
                results, compare_rows, metrics = _build_results(
                    cfg, plan, output_dir, metrics_rows
                )

                all_artifacts.extend(artifacts)
                all_results.extend(results)
                all_compare.extend(compare_rows)
                all_metrics.update(metrics)

                plan["ok"] = True
                plan["compare_rows"] = compare_rows
                context.log(
                    f"✅ 数据集 {prefix} 完成：{len(artifacts)} 个产物，"
                    f"{len(compare_rows)} 条精度记录"
                )
            except Exception as exc:  # noqa: BLE001
                if _is_cancelled(exc):
                    raise
                context.log(f"❌ 数据集 {prefix} 失败：{type(exc).__name__}: {exc}")
                context.log(traceback.format_exc())
                failures.append(f"{prefix}：{type(exc).__name__}: {exc}")
                plan["ok"] = False
    finally:
        try:
            sys.stdout.flush()
        except Exception:  # noqa: BLE001
            pass
        sys.stdout = original_stdout

    succeeded = [plan for plan in plans if plan.get("ok")]
    if not succeeded:
        raise RuntimeError("全部数据集都运行失败：\n" + "\n".join(failures))

    # ---- 跨数据集汇总表 ----
    summary_table = {
        "type": "table",
        "title": "多数据集精度对比",
        "description": "留一井交叉验证 pooled 指标；R² 越接近 1 越好，RMSE/MAE 单位为米",
        "columns": [
            "数据集",
            "层位",
            "R²",
            "RMSE",
            "MAE",
            "基线R²",
            "基线RMSE",
            "样本数",
        ],
        "rows": all_compare,
    }
    if all_compare:
        all_results.insert(0, summary_table)

    best = None
    for row in all_compare:
        try:
            r2 = float(row[2])
        except (TypeError, ValueError):
            continue
        if best is None or r2 > best[0]:
            best = (r2, row[0], row[1])

    summary = (
        f"完成 {len(succeeded)}/{len(plans)} 个数据集，"
        f"共 {len(all_compare)} 条层位精度记录"
    )
    if best is not None:
        summary += f"；最佳 R²={best[0]:.3f}（{best[1]} / {best[2]}）"
    if failures:
        summary += f"；{len(failures)} 处失败，详见运行日志"
    if options["test_mode"]:
        summary += "（test_mode 仅供跑通流程，正式成果请关闭后重跑）"

    return {
        "status": "success",
        "summary": summary,
        "metrics": all_metrics,
        "artifacts": all_artifacts,
        "results": all_results,
    }
