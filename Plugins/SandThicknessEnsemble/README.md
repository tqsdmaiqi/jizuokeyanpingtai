# 砂厚预测（集成 MLP · 虚拟样本 · 超参搜索）

把 `F:\Data\海南砂厚\1107` 那套离线脚本收进平台后的算法插件。
支持**一次运行多个数据集文件夹**，并自带独立界面（不复用基座通用参数表单）。

---

## 1. 数据目录结构

插件认两种文件夹，界面上可以混着加：

```
① 数据根目录（其下每个子目录是一个层位）
DF\
├── IA\               ← 层位目录
│   ├── 砂厚.csv      ← 标签表：井号,层位,x,y,砂厚
│   ├── 属性A         ← 地震属性文件（可以是无扩展名的 FSASCII）
│   ├── 属性B
│   └── ...
└── IIb\
    └── ...

② 单个层位子目录（直接选到 IA 这一层）
DF\IA\
├── 砂厚.csv
└── 属性A ...
```

判定规则：**目录内有 `砂厚.csv`（`label_file`）→ 当成层位目录，否则当成数据根目录**
并扫描其一级子目录。所以两种写法都能加，混着加也不会出错。

### 关于属性文件

- 后缀不在 `SKIP_EXT`（`.zip/.csv/.xlsx/.xls/.py/.ipynb/.md/.json/.txt`）里的文件才会被读。
- 属性文件支持两种格式，插件按**文件内容**自动识别，不看扩展名：
  - **Petrel 五列散点文本**（首行 `# Type: scattered data`，最常见）；
  - **FSASCII 网格**（首行 `FSASCI`，含 `FSLIMI/FSNROW/FSXINC` 头）。
- 同名内容的文件会按 SHA-256 去重（`skip_identical = true`）。

### 关于导出网格的几何

阶段 12 导出 Petrel 网格时需要一个「网格几何」（`xmin/xmax/ymin/ymax` + 行列数 + 间距）。
原脚本只从 FSASCII 源文件的头部读，遇到散点文本源就会失败。插件按三级顺序取几何：

1. **散点文本头部的 `# Grid_size` / `# Grid_space`**（首选，能 1:1 对齐原始网格）；
2. 若头部缺失或自相矛盾，退回**阶段 4 的 `merged/attributes_clean.csv`** 唯一坐标反推
   （此时网格范围会按清洗结果收缩，行列数可能小于原始网格）；
3. 两者都拿不到才报错。

> 该兜底通过运行时替换 `fsasci_io.grid_header` 实现，`pipeline/` 下源文件仍未改动。

---

## 2. 参数

| 参数              | 默认       | 说明                                                         |
| ----------------- | ---------- | ------------------------------------------------------------ |
| `folders`         | —          | 数据集文件夹清单，界面用列表维护，一项是根目录或层位目录     |
| `layers`          | 空         | 层位名过滤，逗号分隔；留空＝自动识别全部层位                 |
| `label_file`      | `砂厚.csv` | 标签文件名                                                   |
| `test_mode`       | **false**  | 快速自测：缩小规模 + 产物加 `_test` 后缀。**正式出图请关闭** |
| `n_models`        | 10         | 集成 MLP 的随机种子数（正式规模）                            |
| `epochs`          | 1200       | 单模型训练轮数上限（配合早停）                               |
| `n_trials`        | 12         | 超参随机搜索次数                                             |
| `skip_tune`       | false      | 跳过阶段 9 调参，直接用基础参数                              |
| `no_clean`        | **true**   | **保留全部中间文件**（默认不执行阶段 13）                    |
| `device`          | `auto`     | `auto` / `cpu` / `cuda`；`auto` 有 GPU 就用 GPU              |
| `seed`            | 2024       | 随机种子                                                     |
| `use_xy_features` | true       | 是否把 x/y 坐标也当特征                                      |
| `selected_only`   | true       | 只用特征筛选后的 top_k 属性                                  |
| `top_k`           | 5          | 保留的属性个数                                               |

> ⚠️ 正式规模（10 模型 × 1200 轮 × 12 组调参）在单机 CPU 上可能需要数十分钟到数小时，
> 建议先用 `test_mode` 跑通，再关闭它正式运行。

---

## 3. 阶段流程（13 步）

| #   | 模块                          | 做什么                                                                   |
| --- | ----------------------------- | ------------------------------------------------------------------------ |
| 1   | `read_attributes.py`          | 逐个属性文件解析成 `<层位>/single/<属性名>.csv`，SHA-256 去重            |
| 2   | `merge_by_xy.py`              | 按 `x/y` 合并所有属性 → `attributes.csv`                                 |
| 3   | `clean_missing.py`            | 去掉含缺测值的行 → `attributes_no_na.csv`                                |
| 4   | `drop_zero_values.py`         | 按 `zero_rule` 处理 0 值 → `attributes_clean.csv`                        |
| 5   | `extract_well_samples.py`     | 标签表井点 + 属性 → `train_samples.csv`                                  |
| 6   | `rank_features.py`            | 互信息 / 秩相关排序，剪枝到 `top_k` → `selected_features.json`           |
| 7   | `generate_virtual_samples.py` | 井周环状虚拟样本增强 → `virtual_samples.csv`                             |
| 8   | `train_ensemble.py`           | 多随机种子 MLP 集成 + 留一井 OOF → `cv_report.csv`、`ensemble_models.pt` |
| 9   | `tune_hyperparams.py`         | 随机搜索（可选）→ `best_params.json`、`ensemble_models_best.pt`          |
| 10  | `report_metrics.py`           | R²/RMSE/MAE + 验证散点图 + 砂厚预测图 → `figures/`                       |
| 11  | `predict_grid.py`             | 全区网格预测 → `prediction/<层位>_砂厚预测.csv`                          |
| 12  | `export_fsasci.py`            | 导出 Petrel 可直接加载的 FSASCII 网格 → `petrel/`                        |
| 13  | `cleanup_intermediate.py`     | 清理中间件（**默认不执行**，`no_clean=true`）                            |

阶段 9/13 由 `skip_tune` / `no_clean` 控制；跳过调参时阶段 11 自动退回基础模型。

---

## 4. 产物

所有产物写在本次运行的 artifacts 目录下，按数据集分子目录：

```
<artifacts>/
└── DF/                          ← 数据集名（层位目录名会加后缀去重）
    ├── IA/
    │   ├── feature_scores.csv
    │   ├── selected_features.json
    │   ├── train_samples.csv
    │   ├── virtual_samples.csv
    │   ├── cv_report.csv
    │   ├── oof_predictions.csv
    │   ├── hparam_search.csv
    │   ├── best_params.json
    │   ├── ensemble_models.pt
    │   └── ensemble_models_best.pt
    ├── IIb/ ...
    ├── figures/
    │   ├── IA_验证精度.png / .pdf
    │   ├── IA_砂厚预测图.png / .pdf
    │   └── metrics.csv          ← 精度汇总（界面读这张表）
    ├── prediction/
    │   └── IA_砂厚预测.csv
    └── petrel/
        └── IA_*                 ← FSASCII 网格
```

界面上会汇总成一张「多数据集精度对比」表：`数据集 / 层位 / R² / RMSE / MAE / 基线R² / 基线RMSE / 样本数`。

---

## 5. 与原始脚本的差异

原始工作流靠 `config.toml` + `run_pipeline.py` 驱动，切数据集要改配置文件。
插件里改成**运行时覆盖 `config` 模块的模块级常量**（`DATA_ROOT`、`OUT_ROOT`、
`FIG_DIR`、`PRED_DIR`、`PETREL_DIR`、`LAYERS`、`TEST_MODE` 等），因此：

- 不改 `config.toml`，也不依赖 `[[datasets]]` / `apply_dataset`；
- `pipeline/` 下的 13 个脚本**一行未改**，方便日后和上游同步；
- `only_first_layer` 被强制关掉，`LAYERS` 直接等于用户选的层位；
- 规模参数先用 `_apply_scale(test_mode)` 归位，再让用户显式填的
  `n_models / epochs / n_trials` 覆盖（`test_mode` 打开时不覆盖）。

进度、日志走平台的 `context.log()` / `context.report_progress()`；
`pipeline` 里的 `print` 会被重定向到插件页面的日志区（`sys.stdout` 包装）。
