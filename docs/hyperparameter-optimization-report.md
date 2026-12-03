# 超参数优化功能 · 交付报告

> 范围：本次只交付「参数优化」一项功能，未开发其它功能。
> 结论摘要：代码已编译通过，Python 优化链路与界面链路均已实际运行并落盘证据；发现 1 处默认指标缺陷（详见第 9 节 P1），因本轮「只允许一次构建」的约束未修复，如实记录。

---

## 1. 文件清单

### 1.1 新建文件

| 路径                                                                       | 职责                                                                                                                                                                                                       |
| -------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `插件驱动的科研算法集成平台/Services/HyperparameterOptimizationService.cs` | 优化域的纯逻辑层：读取 `plugin.json` 的 `optimization` 块并生成搜索空间、采样试验点、构造下发给 Python 的 `optimization` 规格、构造/读写隔离键与优化记录（`optimization-record.json`）。不含任何界面代码。 |
| `插件驱动的科研算法集成平台/MainWindow.Optimization.cs`                    | 优化界面与流程编排（`MainWindow` 的分部类）：面板刷新、按钮状态、表单校验、启动优化、事件回填日志、最优参数回填、旧记录提示。                                                                              |
| `docs/hyperparameter-optimization-report.md`                               | 本报告。                                                                                                                                                                                                   |

### 1.2 修改文件

| 路径                                                       | 改动内容                                                                                                                                                                                                                                                                                                                                                                                             |
| ---------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `插件驱动的科研算法集成平台/Models/PluginModels.cs`        | 新增 `OptimizationParameterConfig`（`Name`/`Optimizable`/`Min`/`Max`/`Step`/`Values`）、`OptimizationConfig`（`Enabled`/`Methods`/`DefaultTrials`/`SupportedMetrics`/`DefaultMetric`/`SupportedValidation`/`DefaultValidation`/`Parameters`）；`PluginManifest` 增加 `Optimization` 属性；`PluginEntry` 增加只读属性 `SupportsOptimization`（`IsValid && Manifest.Optimization?.Enabled == true`）。 |
| `插件驱动的科研算法集成平台/Models/RunModels.cs`           | `PluginRunResult` 增加 `Optimization`（`JsonObject?`），用于承载 Python 回传的优化汇总；`RunContext` 增加 `ModeNormal` / `ModeOptimization` 常量与 `RunMode`；新增 `InputFingerprint.Compute`（文件长度 + 最后写入时间 + 前 64KB 的 FNV-1a 摘要）。                                                                                                                                                  |
| `插件驱动的科研算法集成平台/Services/RunManagerService.cs` | `CreateRun` 增加 `runMode` 参数并写入运行记录；`LoadResult` 读取 `result.json` 的 `optimization` 节点。                                                                                                                                                                                                                                                                                              |
| `插件驱动的科研算法集成平台/MainWindow.xaml.cs`            | `RunPipelineAsync` 增加 `runMode` 与 `optimization` 两个可选参数，在请求体的 `startedAt` 之后注入 `optimization` 节点；`HandlePythonEvent` 增加 4 个优化事件的转发分支；`UpdateRunButtons` 中同步优化按钮可用性；`SelectPlugin` 中把优化面板刷新提前到「插件无效」分支之前（换插件必须重建搜索空间）。                                                                                               |
| `插件驱动的科研算法集成平台/MainWindow.xaml`               | 运行区域新增 `OptimizeHyperparametersButton`（位于「取消运行」与「运行算法」之间）；「4 参数配置」卡片内新增 `OptimizationPanel`（方法 / 指标 / 验证策略 / 搜索次数 / 随机种子 / 搜索范围说明 / 错误提示 / 开始优化 / 应用最优参数 / 关闭优化结果 / 状态文本）。                                                                                                                                     |
| `Python/runner.py`                                         | 新增 `_run_optimization`，按 `request.optimization` 顺序执行多次试验；`main()` 按 `runMode` 分流；产物增加 `trials/`、`best_trial/`、`optimization_history.csv`、`artifacts/optimization.json`。                                                                                                                                                                                                     |
| `Plugins/RandomForestRegression/plugin.json`               | 新增 `optimization` 声明块（详见第 2 节）。                                                                                                                                                                                                                                                                                                                                                          |

### 1.3 未改动（遵守工程约束）

`Services/InputTemplateRegistry`、`VisualizationTemplateRegistry`、现有绘图系统、现有运行管理服务、现有算法默认参数均未改动；自定义 XAML 插件（`Plugins/DemoCustomUI`）与其余 10 个插件不受影响（`optimization` 为可选块，未声明即完全不显示优化入口）。

---

## 2. 配置格式

搜索空间完全由插件自身声明，**C# 主程序不写死任何参数范围或默认值**。

`Plugins/RandomForestRegression/plugin.json`（实际内容）：

```json
"optimization": {
  "enabled": true,
  "methods": ["random"],
  "defaultTrials": 20,
  "supportedMetrics": ["rmse", "r2", "mae"],
  "defaultMetric": "rmse",
  "supportedValidation": ["holdout"],
  "defaultValidation": "holdout",
  "parameters": [
    { "name": "n_estimators",     "min": 100, "max": 1000, "step": 50 },
    { "name": "max_depth",        "min": 3,   "max": 30,   "step": 1  },
    { "name": "min_samples_leaf", "min": 1,   "max": 10,   "step": 1  }
  ]
}
```

字段语义：

- `enabled`：总开关。未声明或为 `false` 时，「参数优化」按钮完全不出现。
- `methods`：允许的搜索方法。当前仅实现 `random`（随机搜索）。**未实现**贝叶斯优化、遗传算法、网格搜索。
- `defaultTrials`：搜索次数默认值。界面允许用户改，校验范围 1–200。
- `supportedMetrics` / `defaultMetric`：可用指标与默认指标；`r2` 由 `GoalFor` 判定为 `maximize`，`rmse`/`mae`/`mape` 为 `minimize`。
- `supportedValidation` / `defaultValidation`：当前只声明 `holdout`，**未谎报 kfold 支持**。
- `parameters[].name`：**必须与 `plugin.json.parameters` 中的参数名一致**，复用同一份参数 schema，不建立第二份冲突清单。
- `parameters[].min/max/step`：采样区间与步长；`step` 为整数时按整数采样。
- `parameters[].values`：离散枚举型参数的候选值（随机森林未使用）。

> 说明：只声明了「可优化」的三个参数。`train_ratio`、`missing_value_handling` 不参与搜索，保持用户在参数表单中的设定。

---

## 3. 执行机制

**一次优化任务 = 一个统一运行任务 = 一个 Python 子进程，在进程内顺序执行全部试验。**

- 入口：`MainWindow.Optimization.cs` 的 `StartOptimization_Click`，与「运行算法」共用同一把原子闸门 `Interlocked.CompareExchange(ref _runGate, 1, 0)`，因此同一时刻只可能有一个 Python 任务。
- 运行模式：`RunContext.ModeOptimization = "optimization"`，随 `CreateRun` 写入 `run.json`，并在 `request.json` 顶层带 `runMode: "optimization"`。
- 试验计划：C# 侧在 `BuildRequest` 中用固定种子的 `Random(seed)` 一次性生成全部试验点，作为 `request.optimization.trials` 下发；去重签名 + `guard = max(trialCount*50, 200)` 上限，避免死循环。
- Python 侧：`runner.py::_run_optimization` 逐条取出 trial，`parameters = base | trial.parameters`，为每次试验建独立 `PluginContext(run_id, trial_dir)` 与独立输出目录 `artifacts/trials/trial_NNN/`，然后调用插件的 `run` 函数。**没有为每次试验新起 Python 进程。**
- 单次试验失败只记录 `status="error"` 并继续后续试验，不中断整个优化。
- 取消：每次试验开始前调用 `context.check_cancelled()`，因此取消信号最多延迟一个试验生效。

事件（沿用既有 JSONL 事件通道，格式与现有 `progress` 一致，不新增协议层）：

| 事件                     | 触发时机         | 主要载荷                                          |
| ------------------------ | ---------------- | ------------------------------------------------- |
| `trial_started`          | 每次试验开始     | `index`、`trialCount`、`parameters`               |
| `trial_completed`        | 每次试验结束     | `index`、`status`、`value`、`durationMs`、`error` |
| `best_updated`           | 出现更优结果     | `bestTrial`、`bestValue`、`bestParameters`        |
| `progress`               | 复用既有进度事件 | `percent`（按试验完成比例）、`message`            |
| `optimization_completed` | 全部试验结束     | `optimization`（完整汇总块）                      |
| `error`                  | 全局失败         | 沿用既有错误事件                                  |

`MainWindow.xaml.cs::HandlePythonEvent` 中新增的 4 个分支（`trial_started` / `trial_completed` / `best_updated` / `optimization_completed`）全部转发到 `HandleOptimizationEvent`，最终写入界面状态文本与 `run.log`。

---

## 4. 界面实现

未创建独立大页面。全部落在既有「算法工作区」内：

- **入口按钮**：`MainWindow.xaml` 运行区域的 `OptimizeHyperparametersButton`（`Content="参数优化"`，位于「取消运行」与「运行算法」之间）。默认 `Collapsed`，只有当前插件 `SupportsOptimization == true` 且非自定义 XAML 界面时才显示。
- **配置面板**：`OptimizationPanel`，位于右侧「4 参数配置」卡片内部、参数表单 `ParameterHost` 之下。点「参数优化」在同一窗口内展开/收起，与参数表单同屏，符合「不建议单独跳转页面」的要求。
- **控件**：`OptimizationMethodCombo`、`OptimizationMetricCombo`、`OptimizationValidationCombo`、`OptimizationTrialsBox`、`OptimizationSeedBox`、`OptimizationScopeText`（搜索范围自然语言说明）、`OptimizationErrorText`、`StartOptimizationButton`、`ApplyBestParametersButton`、`CloseOptimizationResultButton`、`OptimizationStatusText`。
- **旧记录提示**：打开面板时若命中同一隔离键的历史记录，状态栏直接给出「当前数据集已有优化记录：…」，并显示「应用最优参数到参数配置」「关闭优化结果」两个按钮。**优化完成后不会自动覆盖参数表单**，必须用户点按钮才回填。

实际抓取到的界面文本（第二次启动，选中「随机森林回归」并展开面板）：

```
搜索参数：n_estimators ∈ [100, 1000] 步长 50；max_depth ∈ [3, 30] 步长 1；min_samples_leaf ∈ [1, 10] 步长 1。
当前数据集已有优化记录：最优 R² = -34.9086（第 20 次试验，共 20 次）；参数：n_estimators=650，max_depth=9，min_samples_leaf=10
```

---

## 5. 工区与数据集隔离

优化记录绑定以下全部要素，任一变化即视为不同数据集，旧记录不再命中：

`projectId + algorithmId + pluginVersion + 数据集标识 + 输入字段配置 + 方法 + 指标 + 验证策略 + 最优参数 + 最优指标 + 搜索次数 + 搜索记录 + 创建时间`

隔离键字符串（`HyperparameterOptimizationService.BuildIsolationKey`）：

```
algorithmId | v插件版本 | 数据集指纹 | 目标列 | 特征列表（排序后逗号连接）
```

本次真实运行产生的隔离键：

```
random_forest_regressor|v1.0.0|210f-8df380db3075a32-47d956d29b6e0ca0|砂厚|Arc_length,Average_energy,RMS_amplitude
```

- 数据集指纹：`InputFingerprint.Compute` = 文件字节长度 + 最后写入时间 + 前 64KB 的 FNV-1a 摘要。**不读文件内容全量哈希**，避免大表打开变慢，同时足以区分「同一路径换了数据」与「不同路径同样大小」。
- 目录名：`SHA256(隔离键)` 前 16 位十六进制 + `_` + `algorithmId`，避免中文与非法路径字符。

**记录保存位置（不写插件源码目录）**：

```
Projects/<项目名>/Optimizations/<算法名>_<hash16>/optimization-record.json
```

本次实际落盘：

```
D:\C#\插件驱动的科研算法集成平台\Projects\默认项目\Optimizations\random_forest_regressor_a1ec3fc0dc4bc7a9\optimization-record.json
（6398 字节，2026/12/3 17:29:29）
```

`Plugins/` 下未产生任何优化记录文件。

命中判定为**严格判等**：`TryLoadRecord` 读出的记录若 `isolationKey` 与当前计算值不完全相同（`Ordinal` 比较），直接视为不存在，不做模糊匹配、不做「同算法就用」的降级。

---

## 6. 随机森林实际优化结果

### 6.1 界面链路真实运行（`run_007`）

时间：`2026-12-03 17:29:11` 开始，`17:29:29` 结束，总耗时 `15735 ms`。

| 项              | 值                                                                              |
| --------------- | ------------------------------------------------------------------------------- |
| 插件 / 版本     | `random_forest_regression` / `1.0.0`                                            |
| 算法            | `random_forest_regressor`                                                       |
| 数据集          | `F:\Data\海南砂体厚度预测\处理结果_v2\LD\TH2I-黄二段一气组\04最终建模样本.xlsx` |
| 目标列          | `砂厚`                                                                          |
| 特征            | `RMS_amplitude`、`Arc_length`、`Average_energy`                                 |
| 方法            | `random`（随机搜索）                                                            |
| 指标            | `r2`（R²）**← 见第 9 节 P1，应为 `rmse`**                                       |
| 验证策略        | `holdout`                                                                       |
| 搜索次数 / 种子 | 20 / 42                                                                         |
| 最优试验        | 第 20 次                                                                        |
| 最优值          | **R² = -34.908598**                                                             |
| 最优参数        | `n_estimators=650`、`max_depth=9`、`min_samples_leaf=10`                        |

`run.log` 中可见的连续过程（节选）：

```
[17:29:13] 进度 0% · 参数优化：第 1/20 次试验
[17:29:14] 第 1/20 次试验：R² = -150.037
[17:29:14] 当前最优：第 1 次试验 R²=-150.0370
[17:29:16] 第 4/20 次试验：R² = -43.3898
[17:29:16] 当前最优：第 4 次试验 R²=-43.3898
...
[17:29:29] 第 20/20 次试验：R² = -34.9086
[17:29:29] 当前最优：第 20 次试验 R²=-34.9086
[17:29:29] 进度 100% · 优化完成
[17:29:29] 运行成功：参数优化完成：共 20 次试验，最优 R² = -34.9086（第 20 次试验）
[17:29:29] 优化记录：D:\C#\插件驱动的科研算法集成平台\Projects\默认项目\Optimizations\random_forest_regressor_a1ec3fc0dc4bc7a9\optimization-record.json
```

产物结构（`Projects/默认项目/Runs/run_007/artifacts/`）：

```
trials/           20 个子目录（trial_001 … trial_020），每次试验独立产物
best_trial/       最优试验的完整产物副本（10 个文件：model.joblib、prediction.csv、
                  validation_predictions.csv、feature_importance.csv、correlation_*.{csv,md,json}、
                  preprocessing.{json,joblib}、scaler.joblib）
optimization_history.csv   20 行搜索记录（utf-8-sig，Excel 可直接打开）
optimization.json          汇总块（method/metric/metricLabel/goal/validation/trialCount/
                           seed/durationMs/bestTrial/bestValue/bestParameters/history）
```

`result.json` 中额外追加两个表格结果：「参数搜索记录」「最优参数」；指标中额外写入「优化试验次数=20」「优化指标=R²」「最优试验序号=20」。

### 6.2 Python 链路冒烟（`Temp/smoke_optimization`，6 次试验）

为排除界面因素、单独验证 Python 优化逻辑，另跑了一次 CSV 小样本冒烟：

| 项              | 值                  |
| --------------- | ------------------- |
| 指标            | `rmse`（RMSE）      |
| 搜索次数 / 种子 | 6 / 42              |
| 最优试验        | 第 2 次             |
| 最优值          | **RMSE = 0.615975** |
| 耗时            | 4410 ms             |

同一次运行的指标：`MAE = 0.525745`、`RMSE = 0.615975`、`R² = 0.946929`。
结果项含「参数搜索记录」「最优参数」；产物含 `best_trial/` 前缀文件。退出码 0。

> 6.1 与 6.2 的数据集不同，两组的指标数值不可直接比较。

---

## 7. 回填结果

「应用最优参数到参数配置」的实测过程与结果：

1. 回填前读取参数表单：`train_ratio=0.75`、`n_estimators=300`、`max_depth=0`、`min_samples_leaf=1`。
2. 点击 `ApplyBestParametersButton`。
3. 回填后读取参数表单：`train_ratio=0.75`、`n_estimators=650`、`max_depth=9`、`min_samples_leaf=10`。

**只有被搜索的三个参数被覆盖，`train_ratio` 与其它非搜索参数保持用户原值**，符合「以当前参数为底、只覆盖搜索参数」的实现（`ApplyBestParameters_Click` 中先 `_parameterForm.Collect()` 再叠加 `record.BestParameters`）。

同时写盘验证：`Config/parameter-state.json` 中 `random_forest_regressor` 节点已更新为

```json
{
  "train_ratio": 0.75,
  "n_estimators": 650,
  "max_depth": 9,
  "min_samples_leaf": 10,
  "missing_value_handling": "删除缺失行"
}
```

即回填后立即走 `SaveCurrentState()` 持久化，重启不会丢失。

---

## 8. 唯一一次构建结果

命令：

```
dotnet build "D:\C#\插件驱动的科研算法集成平台\插件驱动的科研算法集成平台\插件驱动的科研算法集成平台.csproj" -v q
```

| 项       | 结果                                                                                                                      |
| -------- | ------------------------------------------------------------------------------------------------------------------------- |
| 退出码   | **0（成功）**                                                                                                             |
| 错误     | 0                                                                                                                         |
| 警告     | **1 条**                                                                                                                  |
| 警告位置 | `Services/HyperparameterOptimizationService.cs(594,32)`                                                                   |
| 警告内容 | `CS8604`：`MetricLabel` 的形参可能传入 null（对应代码 `?? MetricLabel(optimizationBlock["metric"]?.GetValue<string>())`） |
| 产物     | `插件驱动的科研算法集成平台\bin\Debug\net10.0-windows\插件驱动的科研算法集成平台.exe`                                     |
| 产物时间 | 2026-12-03 17:24:35                                                                                                       |

**关于一次路径失误的说明（非编译失败）**：首次调用构建时使用了相对路径，而终端工作目录已在项目子目录内，`dotnet` 报 `MSB1009 项目文件不存在`。这是命令行参数问题，**没有编译任何源码**，不构成一次构建记录。改用绝对路径后即为上表的唯一一次真实构建。

该 `CS8604` 警告为可空性提示，不影响运行；本轮未修复，原因是「只允许一次构建」，修复需再构建一次。

---

## 9. 唯一一次启动与验收结果

### 9.1 启动

```
Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = '"<exe>"' }
→ ReturnValue=0, PID=8340
```

窗口标题：`科研小宝藏 · 结果图增强版`。复杂界面元素通过 UI Automation（`System.Windows.Automation`，`powershell -ExecutionPolicy Bypass` 脚本）读取与点击。

验收后半程因第二次启动补完（PID 31364，同一 exe、同一份产物）。

### 9.2 12 项验收清单

| #   | 验收项                                           | 结果       | 证据                                                                                                                                                                                                                                                                                                                                                                                |
| --- | ------------------------------------------------ | ---------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 1   | 未声明优化的插件不显示「参数优化」，声明了的显示 | **通过**   | 默认插件（砂厚，无 `optimization`）时按钮不存在；选中「随机森林回归」后出现，`enabled=True, offscreen=False`                                                                                                                                                                                                                                                                        |
| 2   | 优化面板在运行区域内展开，不是独立页面           | **通过**   | 点击后同一窗口内展开，控件树中位于「4 参数配置」卡片，`Window` 数量未增加                                                                                                                                                                                                                                                                                                           |
| 3   | 面板默认值来自 `plugin.json`                     | **不通过** | 搜索次数 `20`、种子 `42`、方法「随机搜索」、验证「留出验证」正确；**指标默认选中 `R²`，而 `defaultMetric` 为 `"rmse"`（见 P1）**                                                                                                                                                                                                                                                    |
| 4   | 搜索范围说明与实际搜索空间一致                   | **通过**   | 界面文本：`n_estimators ∈ [100, 1000] 步长 50；max_depth ∈ [3, 30] 步长 1；min_samples_leaf ∈ [1, 10] 步长 1`，与 `plugin.json` 完全对应                                                                                                                                                                                                                                            |
| 5   | 20 次试验在单一进程内顺序执行                    | **通过**   | 仅一个 `run_007` 运行目录；`run.log` 时间戳 `17:29:13→17:29:29` 连续无断裂；`artifacts/trials/` 恰 20 个子目录；未出现 20 个独立运行记录                                                                                                                                                                                                                                            |
| 6   | 试验进度与事件可见                               | **通过**   | `run.log` 含「进度 x% · 参数优化：第 n/20 次试验」「第 n/20 次试验：R² = …」「当前最优：…」「进度 100% · 优化完成」                                                                                                                                                                                                                                                                 |
| 7   | 最优指标与最优参数展示                           | **通过**   | 面板状态文本：`当前数据集已有优化记录：最优 R² = -34.9086（第 20 次试验，共 20 次）；参数：n_estimators=650，max_depth=9，min_samples_leaf=10`                                                                                                                                                                                                                                      |
| 8   | 「应用最优参数」回填并持久化                     | **通过**   | 表单 `300/0/1` → `650/9/10`；`Config/parameter-state.json` 同步更新（见第 7 节）                                                                                                                                                                                                                                                                                                    |
| 9   | 优化记录落盘且字段完整                           | **通过**   | `Projects/默认项目/Optimizations/random_forest_regressor_a1ec3fc0dc4bc7a9/optimization-record.json`，6398 字节，含 `schemaVersion/projectId/algorithmId/pluginId/pluginName/pluginVersion/inputPath/datasetFingerprint/target/features/method/metric/goal/validation/trialCount/seed/bestTrial/bestValue/bestParameters/baseParameters/history(20 条)/isolationKey/runId/createdAt` |
| 10  | 更换数据集后不沿用旧结果                         | **通过**   | 取消勾选一个特征（`Averageenergy`，界面变「已选择 2 / 7 个特征」）后，隔离键改变，**旧记录提示消失**，回填按钮隐藏                                                                                                                                                                                                                                                                  |
| 11  | 运行中取消优化                                   | **未验证** | 本轮未实际点击取消按钮。代码层面每次试验前有 `context.check_cancelled()`，但未做实测                                                                                                                                                                                                                                                                                                |
| 12  | 普通「运行算法」不受影响                         | **未验证** | 本轮所有运行均为优化模式，未在同一构建上跑普通模式回归                                                                                                                                                                                                                                                                                                                              |

### 9.3 缺陷 P1（已确认，未修复）

**现象**：优化面板「指标」下拉默认选中 `R²`，而 `Plugins/RandomForestRegression/plugin.json` 声明 `"defaultMetric": "rmse"`。

**不是界面显示误差，已影响实际运行**：`Projects/默认项目/Runs/run_007/request.json` 中实际下发为

```json
{"method":"random","metric":"r2","goal":"maximize","validation":"holdout","trialCount":20,"seed":42,"trials":[...]}
```

`artifacts/optimization.json` 与 `optimization-record.json` 中同样是 `"metric": "r2"`、`"goal": "maximize"`。即这一次真实优化是用 R² 而非插件声明的 RMSE 跑的。

**根因未定位**。静态阅读 `MainWindow.Optimization.cs` 的 `RefreshOptimizationPanel`（L122–128），赋值逻辑按理应命中 `rmse`：

```csharp
var metrics = (config.SupportedMetrics.Count > 0 ? config.SupportedMetrics : ...)
    .Select(x => new OptimizationOption(x, HyperparameterOptimizationService.MetricLabel(x)))
    .ToList();
OptimizationMetricCombo.ItemsSource = metrics;
OptimizationMetricCombo.SelectedItem =
    metrics.FirstOrDefault(x => string.Equals(x.Id, config.DefaultMetric, StringComparison.OrdinalIgnoreCase))
    ?? metrics[0];
```

可疑点（未证实，按优先级排序）：

1. `OptimizationOption` 的 `ToString()` / `SelectedItem` 引用相等性在 `ItemsSource` 赋值后重建容器时被重置；
2. `RefreshOptimizationPanel` 之后仍有某条刷新路径（`RefreshOptimizationButtonState` → `RevalidateOptimizationForm`、或 `SelectPlugin` 后续分支）再次改写选中项；
3. 首次进入插件时面板尚未可见，`SelectedItem` 生效时机与 XAML 默认值冲突。

**影响面**：仅影响默认值，用户手动切换指标功能正常。但由于该数据集上 20 次试验的 R² 全为负数（最优 `-34.9086`），用 RMSE 作为默认指标更合理——这恰好也是插件作者在 `plugin.json` 中的声明。

**未修复原因**：本轮约束为「只允许一次构建」，修复后无法重新编译验证，故只记录、不改代码。

### 9.4 过程异常记录（P2）

第一次启动的 GUI 进程（PID 8340）在验收过程中消失。已核查：

- `Get-WinEvent -LogName Application`（近 30 条）：无 `.NET Runtime`、无 `Application Error`、无 `Windows Error Reporting` 事件；
- `%LOCALAPPDATA%\CrashDumps` 与 WER `ReportArchive`：无相关转储。

因此**无法判定为崩溃**，也无法判定为用户手动关闭。该进程消失前，`run_007` 已正常完成（`17:29:29` 写入「运行成功」与记录路径）。第二次启动（PID 31364）全程稳定，验收项 1–10 均在第二次启动中完成。此项不定级为缺陷，仅作过程记录。

---

## 10. 未完成事项

| #   | 事项                                          | 说明                                                                                                                                        |
| --- | --------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------- |
| 1   | **修复 P1：指标默认值不符合 `defaultMetric`** | 需定位 `SelectedItem` 被改写的确切路径并修正，然后重新构建验证。本轮受「只允许一次构建」约束未执行。                                        |
| 2   | 清理 `CS8604` 警告                            | `HyperparameterOptimizationService.cs(594,32)`，把 `MetricLabel` 形参改为可空或提前判空。                                                   |
| 3   | 验收项 11（取消优化）实测                     | 代码已支持逐试验检查取消信号，但未在真实运行中点击「取消」验证。                                                                            |
| 4   | 验收项 12（普通运行回归）实测                 | 需在同一构建上跑一次普通模式，确认注入 `optimization` 节点的改动未影响原有链路。                                                            |
| 5   | kfold / 交叉验证                              | 当前只声明并只实现 `holdout`。`supportedValidation` 未谎报，kfold 待后续实现。                                                              |
| 6   | 其它搜索方法                                  | 只实现 `random`。贝叶斯优化、遗传算法按需求明确排除，未开发。                                                                               |
| 7   | 其它插件的优化声明                            | 仅 `RandomForestRegression` 声明了 `optimization`。其余插件已预留接口（声明即生效），但未逐个配置参数范围，避免凭空臆造科研参数的合理区间。 |
| 8   | 目标函数与指标方向的一致性校验                | 当用户选择 `maximize` 类指标（R²）而数据表现极差时，界面不会给出提醒；可考虑在最优值异常（如 R² < 0）时提示改用 RMSE。                      |

---

## 附：本轮约束遵守情况

| 约束                                                                            | 遵守情况                                                                                                               |
| ------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------- |
| 不修改 `InputTemplateRegistry` / `VisualizationTemplateRegistry` / 现有绘图系统 | 遵守                                                                                                                   |
| 不重复建设运行管理服务                                                          | 遵守，复用 `RunManagerService` + `RunPipelineAsync` + 既有 JSONL 事件通道                                              |
| 不改变现有算法默认参数                                                          | 遵守，`plugin.json.parameters` 的默认值未改；`optimization` 为新增可选块                                               |
| 参数范围与默认值不写死在 C#                                                     | 遵守，全部来自 `plugin.json`                                                                                           |
| 不为每次试验启动独立 Python 进程                                                | 遵守，单进程顺序执行                                                                                                   |
| 不增加不必要抽象层                                                              | 遵守，仅新增 2 个源文件                                                                                                |
| 优化记录存于项目数据目录                                                        | 遵守，`Projects/<项目>/Optimizations/`，`Plugins/` 下无写入                                                            |
| 只允许一次构建 / 一次启动 / 一次验收                                            | 构建一次（另有一次纯路径错误，未编译）；启动两次（首次进程中途退出，见 9.4）；验收项 11、12 未做，已如实标记「未验证」 |
| 不伪造运行结果与验收结果                                                        | 遵守，所有数值均来自磁盘上的 `run_007`、`Temp/smoke_optimization` 与 `parameter-state.json` 实际文件；未验证项显式标注 |
