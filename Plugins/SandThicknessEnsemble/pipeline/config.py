# -*- coding: utf-8 -*-
"""
全局参数与路径配置（读取 code/config.toml）
==========================================
功能：
    1) 从 code/config.toml 读取路径、层位、清洗阈值、虚拟样本、模型与超参；
    2) 支持**多数据集**：`[[datasets]]` 里定义若干数据集，用 apply_dataset() 切换；
    3) 允许用环境变量覆盖关键项（优先级高于 toml）；
    4) 把结果暴露成模块级常量，供 code/ 下所有脚本 `import config` 使用。

入参：
    · 配置文件：环境变量 SAND_CONFIG 指定的 toml；未指定时取 code/config.toml
    · 环境变量：SAND_TEST_MODE / SAND_LAYERS / SAND_USE_XY …（见 config.toml 末尾）
    · apply_dataset(name)：切换到某个数据集（改 DATA_ROOT / OUT_ROOT / LAYERS 等）

出参：
    模块级常量（DATA_ROOT、OUT_ROOT、MODEL_PARAMS、SEARCH_SPACE、LAYERS …）

数据流：
    1) 解析 toml → 嵌套 dict；
    2) 按「段」取各阶段参数 → 落到同名常量（脚本写法不变，只是取值来源变了）；
    3) 套用 [test_mode_overrides] 与自测后缀；
    4) 解析 [[datasets]]，得到可切换的数据集列表；
    5) apply_dataset(name) 时重新绑定路径 / 层位 / 数据集级覆盖。

约定：
    · 路径统一 pathlib.Path，相对路径一律相对于**项目根目录**（code/ 的上一级）；
    · 脚本里出现任何魔法数字都算 bug，参数只能来自 config.toml 或环境变量。
"""
from __future__ import annotations

import os
from pathlib import Path

try:                                   # Python 3.11+ 自带
    import tomllib
except ModuleNotFoundError:            # 兼容 3.10
    try:
        import tomli as tomllib       # type: ignore
    except ModuleNotFoundError as exc:
        raise SystemExit("需要 Python ≥3.11（内置 tomllib）或先安装 tomli") from exc


# ======================================================================
# 0. 环境变量小工具
# ======================================================================
def _env_str(key: str, default: str) -> str:
    """读取字符串型环境变量，未设置则返回默认值"""
    value = os.getenv(key)
    return default if value is None or value == "" else value


def _env_bool(key: str, default: bool) -> bool:
    """读取布尔型环境变量，接受 1/0、true/false、yes/no"""
    value = os.getenv(key)
    if value is None or value == "":
        return default
    return value.strip().lower() in {"1", "true", "yes", "y", "on"}


def _env_int(key: str, default: int) -> int:
    """读取整型环境变量，非法值退回默认值"""
    value = os.getenv(key)
    try:
        return int(value) if value not in (None, "") else default
    except ValueError:
        return default


def _resolve(path_like: str | Path) -> Path:
    """把相对路径解析为相对项目根目录的绝对路径"""
    p = Path(path_like)
    return p if p.is_absolute() else PROJECT_ROOT / p


# ======================================================================
# 1. 加载 toml
# ======================================================================
PROJECT_ROOT = Path(__file__).resolve().parent.parent
CONFIG_PATH = Path(_env_str("SAND_CONFIG", str(Path(__file__).with_name("config.toml"))))
if not CONFIG_PATH.is_file():
    raise SystemExit(f"找不到配置文件：{CONFIG_PATH}\n"
                     f"可从 code/config.toml 复制一份，或用环境变量 SAND_CONFIG 指定路径")

with open(CONFIG_PATH, "rb") as _f:
    CONFIG: dict = tomllib.load(_f)


def _sec(name: str) -> dict:
    """取 toml 的某一「段」，缺失时给出明确报错

    Args:
        name: 段名，如 "paths" / "model"
    Returns:
        该段对应的 dict
    Raises:
        KeyError: toml 中缺少该段
    """
    if name not in CONFIG:
        raise KeyError(f"{CONFIG_PATH.name} 缺少 [{name}] 段")
    return CONFIG[name]


# ======================================================================
# 2. 路径（[paths]）
# ======================================================================
_p = _sec("paths")
DATA_ROOT = _resolve(_env_str("SAND_DATA_ROOT", _p["data_root"]))
OUT_ROOT = _resolve(_env_str("SAND_OUT_ROOT", _p["out_root"]))

LABEL_FILE = _p["label_file"]
LABEL_TARGET = _p["label_target"]
KEY_COLS = list(_p["key_cols"])

# 派生目录（脚本不要自己拼路径）
FIG_DIR = OUT_ROOT / "figures"
PRED_DIR = OUT_ROOT / "prediction"
PETREL_DIR = OUT_ROOT / "petrel"

# ======================================================================
# 3. 运行开关（[run]）
# ======================================================================
_r = _sec("run")
ALL_LAYERS = list(_r["layers"])
ONLY_FIRST_LAYER = _env_bool("SAND_ONLY_FIRST_LAYER", bool(_r["only_first_layer"]))

_layers_env = os.getenv("SAND_LAYERS")          # 环境变量优先于 toml
if _layers_env:
    ALL_LAYERS = [s.strip() for s in _layers_env.split(",") if s.strip()]
LAYERS = ALL_LAYERS[:1] if ONLY_FIRST_LAYER else ALL_LAYERS

SEED = _env_int("SAND_SEED", int(_r["seed"]))
DEVICE = _env_str("SAND_DEVICE", str(_r["device"]))
TEST_MODE = _env_bool("SAND_TEST_MODE", bool(_r["test_mode"]))
TEST_SUFFIX = str(_r["test_suffix"])

# 多数据集开关
RUN_ALL_DATASETS = _env_bool("SAND_RUN_ALL_DATASETS", bool(_r.get("run_all_datasets", False)))
DATASETS_TO_RUN = list(_r.get("datasets_to_run", []))

# ======================================================================
# 4. 阶段 1：属性解析（[attributes]）
# ======================================================================
_a = _sec("attributes")
ROW0_AT_YMAX = _env_bool("SAND_ROW0_AT_YMAX", bool(_a["row0_at_ymax"]))
SKIP_IDENTICAL = _env_bool("SAND_SKIP_IDENTICAL", bool(_a["skip_identical"]))
NODATA_THRESHOLD = float(_a["nodata_threshold"])
SURFACE_TOL = float(_a["surface_tol"])
SKIP_EXT = set(_a["skip_ext"])
RAW_COLS = list(_a["raw_cols"])

# ======================================================================
# 5. 阶段 2~4：合并与清洗（[merge]）
# ======================================================================
_m = _sec("merge")
ROUND_DIGITS = int(_m["round_digits"])
MERGE_HOW = str(_m["merge_how"])
OUT_DECIMALS = int(_m["out_decimals"])
ZERO_RULE = str(_m["zero_rule"])

# ======================================================================
# 6. 阶段 5：井点取样（[wells]）
# ======================================================================
_w = _sec("wells")
SAMPLE_METHOD = str(_w["sample_method"])
SEARCH_VALID_RADIUS_M = float(_w["search_valid_radius_m"])

# ======================================================================
# 7. 阶段 6：特征筛选（[features]）
# ======================================================================
_f = _sec("features")
TOP_K = int(_f["top_k"])
MI_RANDOM_STATE = int(_f["mi_random_state"])
MI_N_NEIGHBORS = int(_f["mi_n_neighbors"])
MIN_SAMPLES_FOR_SELECTION = int(_f["min_samples_for_selection"])
SELECTED_ONLY = _env_bool("SAND_SELECTED_ONLY", bool(_f["selected_only"]))

# ======================================================================
# 8. 阶段 7：虚拟样本（[virtual_samples]）
# ======================================================================
_v = _sec("virtual_samples")
RADIUS_BASE = float(_v["radius_base"])
RADIUS_MODE = str(_v["radius_mode"])
RING_SCALES = tuple(float(s) for s in _v["ring_scales"])
ANGLE_STEP = float(_v["angle_step"])
RING_WEIGHT_DECAY = float(_v["ring_weight_decay"])
IDW_POWER = float(_v["idw_power"])
K_SEARCH = int(_v["k_search"])
MAX_NEIGHBOR_DIST_M = float(_v["max_neighbor_dist_m"])
MIN_SPACING_M = float(_v["min_spacing_m"])

# ======================================================================
# 9. 阶段 8：模型与训练（[model]）
# ======================================================================
_mo = _sec("model")
USE_XY_FEATURES = _env_bool("SAND_USE_XY", bool(_mo["use_xy_features"]))
FULL_BATCH = bool(_mo["full_batch"])
BATCH_SIZE = int(_mo["batch_size"])
VAL_FRAC = float(_mo["val_frac"])
USE_SAMPLE_WEIGHT = _env_bool("SAND_SAMPLE_WEIGHT", bool(_mo["use_sample_weight"]))

MODEL_PARAMS = {
    "hidden_dim": int(_mo["params"]["hidden_dim"]),
    "dropout": float(_mo["params"]["dropout"]),
    "lr": float(_mo["params"]["lr"]),
    "weight_decay": float(_mo["params"]["weight_decay"]),
}

# ======================================================================
# 10. 阶段 9：超参搜索（[search]）
# ======================================================================
_s = _sec("search")
SEARCH_SEEDS_BASE = [int(x) for x in _s["seeds"]]
RETRAIN_WITH_BEST = bool(_s["retrain_with_best"])
SEARCH_SPACE = {k: list(v) for k, v in _s["space"].items()}

# ======================================================================
# 11. 图件（[figure]）
# ======================================================================
_fig = _sec("figure")
FIG_DPI = int(_fig["dpi"])
CN_FONTS = list(_fig["cn_fonts"])
FILL_MAX_CELLS = int(_fig["fill_max_cells"])

# ======================================================================
# 12. 清理（[cleanup]）
# ======================================================================
_c = _sec("cleanup")
CLEAN_INTERMEDIATE = _env_bool("SAND_CLEAN_INTERMEDIATE", bool(_c["enabled"]))
CLEAN_DIRS = list(_c["dirs"])
CLEAN_FILES = list(_c["files"])

# ======================================================================
# 13. 规模参数：正式值 vs 自测值（可重复套用，供 apply_dataset 复用）
# ======================================================================
# 「正式值」快照：切换 test_mode 时先回到这里，再按需缩放
_SCALE_BASE = {
    "n_models": int(_mo["n_models"]),
    "cv_n_models": int(_mo["cv_n_models"]),
    "epochs": int(_mo["epochs"]),
    "early_stop_patience": int(_mo["early_stop_patience"]),
    "n_trials": int(_s["n_trials"]),
    "search_epochs": int(_s["epochs"]),
    "search_patience": int(_s["patience"]),
    "search_seeds": list(SEARCH_SEEDS_BASE),
}


def _apply_scale(test_mode: bool) -> None:
    """按 test_mode 重置训练/搜索规模（先回正式值，再套 [test_mode_overrides]）

    Args:
        test_mode: True 时套用缩小配置
    """
    global N_MODELS, CV_N_MODELS, EPOCHS, EARLY_STOP_PATIENCE
    global N_TRIALS, SEARCH_EPOCHS, SEARCH_PATIENCE, SEARCH_SEEDS, OUT_SUFFIX

    N_MODELS = _SCALE_BASE["n_models"]
    CV_N_MODELS = _SCALE_BASE["cv_n_models"]
    EPOCHS = _SCALE_BASE["epochs"]
    EARLY_STOP_PATIENCE = _SCALE_BASE["early_stop_patience"]
    N_TRIALS = _SCALE_BASE["n_trials"]
    SEARCH_EPOCHS = _SCALE_BASE["search_epochs"]
    SEARCH_PATIENCE = _SCALE_BASE["search_patience"]
    SEARCH_SEEDS = list(_SCALE_BASE["search_seeds"])

    if test_mode and "test_mode_overrides" in CONFIG:
        o = CONFIG["test_mode_overrides"]
        N_MODELS = int(o.get("n_models", N_MODELS))
        CV_N_MODELS = int(o.get("cv_n_models", CV_N_MODELS))
        EPOCHS = int(o.get("epochs", EPOCHS))
        EARLY_STOP_PATIENCE = int(o.get("early_stop_patience", EARLY_STOP_PATIENCE))
        N_TRIALS = int(o.get("n_trials", N_TRIALS))
        SEARCH_EPOCHS = int(o.get("search_epochs", SEARCH_EPOCHS))
        SEARCH_PATIENCE = int(o.get("search_patience", SEARCH_PATIENCE))
        SEARCH_SEEDS = [int(x) for x in o.get("search_seeds", SEARCH_SEEDS)]

    OUT_SUFFIX = TEST_SUFFIX if test_mode else ""


_apply_scale(TEST_MODE)

# 全局默认快照：apply_dataset 切换数据集时先回到这里，避免上一个数据集的覆盖残留
_DEFAULT_TEST_MODE = TEST_MODE
_DEFAULT_USE_XY = USE_XY_FEATURES
_DEFAULT_SELECTED_ONLY = SELECTED_ONLY

# ======================================================================
# 14. 多数据集（[[datasets]]）
# ======================================================================
_DATASET_DEFAULTS = {
    "enabled": True,
    "data_root": _p["data_root"],
    "out_root": _p["out_root"],
    "layers": list(_r["layers"]),
    "test_mode": None,          # None = 沿用全局
    "use_xy_features": None,
    "selected_only": None,
}

DATASETS: list[dict] = []
for _i, _d in enumerate(CONFIG.get("datasets", [])):
    _item = {**_DATASET_DEFAULTS, **_d}
    _item["name"] = str(_d.get("name", f"dataset{_i + 1}"))
    DATASETS.append(_item)

ACTIVE_DATASET = DATASETS[0]["name"] if DATASETS else "default"


def dataset_names(only_enabled: bool = False) -> list[str]:
    """列出可用数据集名

    Args:
        only_enabled: 只返回 enabled=True 的
    Returns:
        名字列表；若 toml 未配置 [[datasets]]，返回 ["default"]
    """
    if not DATASETS:
        return ["default"]
    return [d["name"] for d in DATASETS if (d["enabled"] or not only_enabled)]


def resolve_datasets(selector: list[str] | None = None) -> list[str]:
    """决定本轮要跑哪些数据集

    Args:
        selector: 显式指定的数据集名列表（如命令行 --dataset a,b）
    Returns:
        待运行的数据集名列表；优先级：selector > [run].datasets_to_run > enabled
    """
    if selector:
        return selector
    if DATASETS_TO_RUN:
        return DATASETS_TO_RUN
    return dataset_names(only_enabled=True)


def apply_dataset(name: str) -> dict:
    """切换到指定数据集：重新绑定路径 / 层位 / 数据集级覆盖

    Args:
        name: 数据集名（[[datasets]].name）；"default" 表示保持当前全局配置
    Returns:
        该数据集的配置 dict
    Raises:
        KeyError: 名字不存在
    """
    global DATA_ROOT, OUT_ROOT, FIG_DIR, PRED_DIR, PETREL_DIR
    global ALL_LAYERS, LAYERS, TEST_MODE, OUT_SUFFIX, USE_XY_FEATURES, SELECTED_ONLY
    global ACTIVE_DATASET

    if name == "default" and not DATASETS:
        ACTIVE_DATASET = "default"
        return {"name": "default", "layers": list(LAYERS),
                "data_root": str(DATA_ROOT), "out_root": str(OUT_ROOT)}

    ds = next((d for d in DATASETS if d["name"] == name), None)
    if ds is None:
        raise KeyError(f"未知数据集 '{name}'，可选：{dataset_names()}")

    ACTIVE_DATASET = name
    # 先回到全局默认，再套本数据集的覆盖项
    TEST_MODE = _DEFAULT_TEST_MODE
    USE_XY_FEATURES = _DEFAULT_USE_XY
    SELECTED_ONLY = _DEFAULT_SELECTED_ONLY

    DATA_ROOT = _resolve(ds["data_root"])
    OUT_ROOT = _resolve(ds["out_root"])
    FIG_DIR = OUT_ROOT / "figures"
    PRED_DIR = OUT_ROOT / "prediction"
    PETREL_DIR = OUT_ROOT / "petrel"

    ALL_LAYERS = list(ds["layers"])
    LAYERS = ALL_LAYERS[:1] if ONLY_FIRST_LAYER else ALL_LAYERS

    # 数据集级覆盖：None 表示沿用全局
    if ds.get("test_mode") is not None:
        TEST_MODE = bool(ds["test_mode"])
    _apply_scale(TEST_MODE)

    if ds.get("use_xy_features") is not None:
        USE_XY_FEATURES = bool(ds["use_xy_features"])
    if ds.get("selected_only") is not None:
        SELECTED_ONLY = bool(ds["selected_only"])

    return ds


def describe() -> str:
    """返回一行配置摘要，方便每个脚本在开头打印

    Returns:
        形如 "config=config.toml | 数据集=df_ia | 层位=['IA'] | TEST_MODE=True | …"
    """
    return (f"config={CONFIG_PATH.name} | 数据集={ACTIVE_DATASET} | 层位={LAYERS} | "
            f"TEST_MODE={TEST_MODE} | 特征含坐标={USE_XY_FEATURES} | "
            f"只用入选属性={SELECTED_ONLY} | 设备={DEVICE} | 输出={OUT_ROOT}")
