# 砂厚预测集成插件（SandThicknessEnsemble）落地报告

> 来源算法：`F:\Data\海南砂厚\1107`（离线脚本 + `config.toml` + `run_pipeline.py` 驱动）
> 交付形态：平台插件 + **独立 WPF 界面**（`ui.mode = "custom"`，不复用基座通用参数表单）+ **多文件夹运行**

---

## 1. 交付清单

```
Plugins/SandThicknessEnsemble/
├── plugin.json                                    # 清单：14 个参数、custom UI、环境绑定
├── algorithm.py                                   # 平台适配层（唯一有改动的地方）
├── requirements.txt
├── README.md                                      # 数据布局 / 参数 / 阶段 / 产物
├── pipeline/                                      # 16 个文件，与源目录逐字节一致
│   ├── config.py  config.toml
│   ├── read_attributes.py   merge_by_xy.py   clean_missing.py
│   ├── drop_zero_values.py  extract_well_samples.py  rank_features.py
│   ├── generate_virtual_samples.py  train_ensemble.py  tune_hyperparams.py
│   ├── report_metrics.py    predict_grid.py  export_fsasci.py
│   ├── fsasci_io.py         cleanup_intermediate.py
└── UI/
    ├── SandThicknessEnsemble.Plugin.UI.csproj
    ├── SandThicknessPage.xaml
    ├── SandThicknessPage.xaml.cs
    └── SandThicknessEnsemble.Plugin.UI.dll         # 构建产物（31,744 B）
```

`插件驱动的科研算法集成平台.slnx` 已登记该 UI 类库工程。

---

## 2. 为什么是"新 UI"

基座通用表单只能渲染 `plugin.json` 里的参数控件（slider / path / folder / combo…），
表达不了这个算法的两个真实需求：

| 需求             | 通用表单的做法 | 实际需要                                                           |
| ---------------- | -------------- | ------------------------------------------------------------------ |
| 多个数据集文件夹 | 一个 path 控件 | 可增删的**文件夹清单**，且每项要标出它是"数据根目录"还是"层位目录" |
| 正式/自测切换    | 一个 checkbox  | 打开自测时要**明确提示精度无意义**；关闭时要提示耗时风险           |

所以走 `ui.mode = "custom"`：

```json
"ui": {
  "mode": "custom",
  "assembly": "UI/SandThicknessEnsemble.Plugin.UI.dll",
  "entryType": "SandThicknessEnsemble.Plugin.UI.SandThicknessPageProvider"
}
```

`SandThicknessPageProvider : IPluginPageProvider` → `CreateView(context)` 返回 `SandThicknessPage`，
页面**只依赖** `IPluginContext`（`PickFolder` / `RunAsync` / `CancelAsync` / `LogReceived` /
`ProgressChanged` / `RunCompleted` / `NavigateTo` / `GoHome`），跟基座零耦合。

---

## 3. 多文件夹运行（核心改造）

### 3.1 参数通道

```json
"parameters": [
  { "id": "folders", "type": "string", ... }
]
```

`folders` 在 `plugin.json` 里声明为 `string`（清单要过白名单校验），但界面实际传的是
**JSON 数组**。这条路是通的，因为 `Python/runner.py` 把 `request["parameters"]` **原样**交给
插件的 `run()`（无白名单过滤），`algorithm.py` 侧用 `_parse_folders()` 兼容三种形态：

```python
def _parse_folders(parameters, inputs):
    # 1) 数组：["D:\\…\\DF", "D:\\…\\DF\\IA"]
    # 2) 字符串：分号 / 逗号 / 中文逗号 / 换行 分隔
    # 3) 都没有 → 退回 inputs[*]["path"]（基座的数据集输入）
```

去重时按 **大小写不敏感** 的绝对路径比较（Windows 盘符大小写不一致的坑）。

### 3.2 每个文件夹的语义自动判定

```python
def _resolve_dataset(entry, label_file, layers_filter):
    if (entry / label_file).is_file():
        return 数据根目录 = entry.parent, 层位 = [entry.name], kind = "层位目录"
    else:
        return 数据根目录 = entry, 层位 = 含 label_file 的一级子目录, kind = "数据根目录"
```

于是用户在界面里既可以加 `…\DF`（数据根目录，自动扫出 IA、IIb），
也可以加 `…\DF\IA`（层位子目录），还能混着加；`layers` 参数再作为二次过滤。

**同一批文件夹里重复加同一个层位不会重跑**——`_parse_folders` 已去重，
`_resolve_dataset` 扫出的层位集合再去重一次。

### 3.3 逐数据集隔离

每个数据集独立跑完整 13 个阶段：

```python
for plan in plans:                     # 一个 plan = 一个数据集 × 其层位列表
    _apply_settings(cfg, plan, out_root, options)   # 重绑 config 常量
    for name, module, func, layers in stages:
        ...
```

任何一个数据集抛异常只记日志（`❌ 数据集 {label} 失败：…` + traceback）并继续下一个；
**全部失败**才 `RuntimeError`。产物按 `<artifacts>/<数据集名>/…` 分目录，互不覆盖。

---

## 4. 参数 → `config.py` 常量映射

`pipeline/` 一行未改，靠运行时改写 `config` 模块的模块级常量实现参数化：

| 界面参数                           | 写入的 config 常量                                                                |
| ---------------------------------- | --------------------------------------------------------------------------------- |
| 文件夹（自动判定后）               | `DATA_ROOT` / `LAYERS` / `ALL_LAYERS`                                             |
| —                                  | `OUT_ROOT` / `FIG_DIR` / `PRED_DIR` / `PETREL_DIR`（= `<artifacts>/<数据集>` 下） |
| `label_file`                       | `LABEL_FILE`                                                                      |
| `test_mode`                        | `TEST_MODE` → 再调 `_apply_scale(test_mode)`                                      |
| `n_models` / `epochs` / `n_trials` | `N_MODELS` / `EPOCHS` / `N_TRIALS`（**test_mode 时不覆盖**）                      |
| `seed`                             | `SEED`                                                                            |
| `device`                           | `DEVICE`                                                                          |
| `use_xy_features`                  | `USE_XY_FEATURES`                                                                 |
| `selected_only` / `top_k`          | `SELECTED_ONLY` / `TOP_K`                                                         |
| `no_clean`                         | `CLEAN_INTERMEDIATE = not no_clean`                                               |
| 固定                               | `ONLY_FIRST_LAYER = False`（必须关掉，否则只跑第一个层位）                        |

顺序很关键：**先** `_apply_scale(test_mode)` 把规模归位，**再**用用户显式填的规模覆盖
（`test_mode` 打开时不覆盖，保证自测真的快）。

---

## 5. 工程侧要处理的三个坑

### 5.1 `print` 吞掉 JSONL → `_LogStream`

`runner.py` 在调 `run()` 前把 `sys.stdout = sys.stderr`，stdout 只留 JSONL 走 `_emit`。
但 `pipeline/` 里到处是 `print`，用户的进度就全被丢进 stderr（平台只当普通日志行处理，
而且没有"阶段"语义）。

处理：`run()` 期间把 `sys.stdout` 换成 `_LogStream`，逐行 `context.log()`，
结束时 `flush()` 再恢复。于是 13 个阶段的输出都能在插件页日志区看到，且带上阶段名。

### 5.2 matplotlib 抢后端 → 前置 Agg

`pipeline` 里是延迟 `import matplotlib`，所以只要在 **`algorithm.py` 的 import 段**
（早于任何 stage 被 import）写 `os.environ.setdefault("MPLBACKEND", "Agg")` 就能生效。
否则平台是 WinExe，无控制台环境，绘图阶段会尝试开交互后端。

### 5.3 产物必须落在 `outputDir` 内

`runner.py` 的 `_normalize_artifacts` 要求 `full_path.relative_to(output_dir.resolve())`，
`_normalize_results` 要求 `image/plot/model/file` 的 `path` 是 outputDir 内的真实文件。
所以 `OUT_ROOT / FIG_DIR / PRED_DIR / PETREL_DIR` 全部重绑到 `output_dir/<数据集>/…` 下面，
不能沿用原脚本的 `DF_OUTput`。

---

## 6. 数据格式兼容：散点文本 → FSASCII 网格

### 6.1 现场数据长什么样

`F:\Data\海南砂厚\1107\DF\IA` 里那些无扩展名的"属性文件"其实是
**Petrel 导出的五列散点文本**：

```
# Type: scattered data
# Version: 6
# Format: free
# Field: 1 x
# Field: 2 y
# Field: 3 z meters
# Field: 4 column
# Field: 5 row
# Grid_size: 240 x 327
# Grid_space: 136250.000000,148200.000000,2041900.000000,2058200.000000
136300.000000 2041950.000000 6806.542480 2 2
...
```

### 6.2 失败点

- 阶段 1 `read_attributes.list_attribute_files()` 只按后缀过滤，`load_attribute()` 有
  `parse_scattered()` 兜底 → **阶段 1~11 全部正常**。
- 阶段 12 `export_fsasci.export_layer()` 调 `fsasci_io.grid_header()`，而 `grid_header()`
  用 `is_fsasci()`（`首行.strip().startswith("FSASCI")`）筛文件 → 一个都筛不出来 →
  `FileNotFoundError: … 下找不到 FSASCI 属性文件`。

实测确认：`F:\Data\海南砂厚\1107` 全目录 **FSASCI 文件数为 0**。

### 6.3 解决方案：运行时替换 `grid_header`（不动 `pipeline/`）

```python
def _patch_fsasci_geometry(cfg):
    import fsasci_io
    if getattr(fsasci_io, "_sand_thickness_patched", False):
        return
    original = fsasci_io.grid_header
    def grid_header(layer):
        try:
            return original(layer)
        except FileNotFoundError:
            return _geometry_from_grid(cfg, layer)   # 兜底
    fsasci_io.grid_header = grid_header
    fsasci_io._sand_thickness_patched = True
```

能生效是因为 `export_fsasci` 是 **阶段 12 才** `from fsasci_io import grid_header`。

几何取值三级顺序：

1. **`_geometry_from_scatter_header()`** —— 从散点头部读 `# Grid_size` 与 `# Grid_space`。
   `Grid_size` 是"第一维×第二维"，`Grid_space` 是"起1,止1,起2,止2"；不同导出里两个方向
   的先后可能互换，用「按两种映射算出的间距是否自洽（相对误差 ≤ 1e-6）」来判定哪一维是 x。
   **命中时导出的网格与原始网格 1:1 对齐。**
2. `_geometry_from_grid()` —— 头部缺失 / 自相矛盾时，退回阶段 4 的
   `merged/attributes_clean.csv`，取唯一 x/y 反推 `dx/dy` 与行列数
   （网格范围会按清洗结果收缩，行列数可能小于原始网格）。
3. 两者都失败才报错。

---

## 7. 验证证据

### 7.1 构建

| 目标         | 命令                                                                                            | 结果   |
| ------------ | ----------------------------------------------------------------------------------------------- | ------ |
| 基座         | `dotnet build "…\插件驱动的科研算法集成平台\插件驱动的科研算法集成平台.csproj" -v q`            | EXIT 0 |
| 插件 UI 类库 | `dotnet build "…\Plugins\SandThicknessEnsemble\UI\SandThicknessEnsemble.Plugin.UI.csproj" -v q` | EXIT 0 |
| 语法         | `python -m py_compile Plugins\SandThicknessEnsemble\algorithm.py`                               | EXIT 0 |

产物 `UI\SandThicknessEnsemble.Plugin.UI.dll`（31,744 B）路径与 `plugin.json` 的
`ui.assembly` 一致；`plugin.json` 的 `ValidateUi` 要求该文件**构建时已存在**。

### 7.2 冒烟运行（`Temp\_smoke.py` → `Python/runner.py`）

请求：`Temp/smoke_sandthickness/request.json`，数据集 `Temp/smoke_sandthickness/DF`，
`test_mode=true / skip_tune=true / no_clean=true / device=cpu / n_models=2 / epochs=60`。

```
退出码: 0
状态: success
摘要: 完成 1/1 个数据集，共 1 条层位精度记录；最佳 R²=-0.681（DF / IA）
指标: DF_IA_R2 = -0.6811 | DF_IA_RMSE = 21.4864 | DF_IA_MAE = 19.1166
结果项: 5
  [table] 多数据集精度对比
  [table] DF 精度指标
  [image] DF · IA 验证精度
  [image] DF · IA 砂厚预测图
  [file]  DF · IA 砂厚预测网格
产物: 21 个文件 / 20.25 MB，全部位于 outputDir 内
      DF/IA/{feature_scores.csv, selected_features.json, train_samples_test.csv,
             virtual_samples.csv, cv_report_test.csv, oof_predictions_test.csv,
             ensemble_models_test.pt}
      DF/figures/{IA_砂厚预测图_test.png/.pdf, IA_验证精度_test.png/.pdf, metrics_test.csv}
      DF/prediction/IA_砂厚预测_test.csv
      DF/petrel/{IA_砂厚预测_test, IA_砂厚不确定度_test}
```

导出网格头部（与源数据 1:1 对齐）：

```
FSASCI 0 1 COMPUTED 0 0.1E+31
FSATTR 0 0
FSLIMI 136250.000000 148200.000000 2041900.000000 2058200.000000 0.000000 42.006000
FSNROW 327 240
FSXINC 50.000000 50.000000
```

> `test_mode` 只验证"能跑通、能出图、能落盘"，其中 R² 为负属正常
> （2 个模型 / 60 轮 / 跳过调参），**不代表算法精度**。

### 7.3 目录结构确认

```
Temp/smoke_sandthickness/output/
└── DF/
    ├── IA/{merged, single}
    ├── figures/
    ├── petrel/
    └── prediction/
```

---

## 8. 已知限制

1. `_apply_scale()` 是 `config.py` 的**私有函数**（下划线开头）。上游若重命名，
   `algorithm.py` 会 ImportError 失败——已通过 `getattr` 存在性检查给出明确报错。
2. `test_mode` 下的精度指标无物理意义，正式成果必须关闭。
3. 散点文本头部若是 `Grid_size` 与 `Grid_space` 自相矛盾（极少见），会退到阶段 4 反推，
   此时网格范围按清洗结果收缩。
4. 正式规模（10 模型 × 1200 轮 × 12 组调参）在 CPU 上需要数十分钟到数小时；
   多个数据集会串行累加。
5. 中间文件默认**不清理**（`no_clean=true`），一个层位约 20 MB / 自测规模，
   正式规模会更大——需要清理时在界面上取消勾选即可执行阶段 13。

---

## 9. 人工验收步骤

1. 双击 `启动图形增强版.cmd`。
2. 侧边导航 → **储层预测** → 「砂厚预测（集成 MLP · 虚拟样本 · 超参搜索）」。
3. 「添加数据根目录…」选 `F:\Data\海南砂厚\1107\DF`；或「添加层位子目录…」选 `…\DF\IA`。
   列表项会显示 `层位目录 / 数据根目录` 标签与完整路径，重复项自动忽略。
4. 先勾选「快速自测」跑通，看日志区 13 个阶段是否依次完成、结果区是否出表出图。
5. 取消勾选「快速自测」，确认参数后正式运行。
6. 完成后「打开产物目录」核对 `petrel/` 下的 FSASCI 网格能否被 Petrel 直接加载。
