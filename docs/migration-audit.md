# 旧项目迁移审计

- 审计日期：2026-12-01
- 旧项目：`D:\C#\科研小宝藏\科研小宝藏`（只读）
- 新项目：`D:\C#\插件驱动的科研算法集成平台`
- 审计方式：逐文件静态检查、`dotnet build`、本机 Python 环境与依赖探测。**未实际运行旧项目 GUI，未逐一运行旧算法。**

## 1. 旧项目实际状态

旧项目是一个单 WPF 工程，目标框架 `net10.0-windows`，唯一 NuGet 依赖 `MaterialDesignThemes 5.3.2`。

- `dotnet build D:\C#\科研小宝藏\科研小宝藏.slnx`：成功，0 警告、0 错误，约 12 秒。
- 解决方案只包含根项目；`科研小宝藏.Domain`、`科研小宝藏.Application`、`科研小宝藏.Infrastructure` 三个 csproj 未进入解决方案。
- 根 csproj 第 14–22 行显式 `Remove` 了上述三个目录的源码，且没有任何 `ProjectReference`，因此四层架构没有接入构建。
- `科研小宝藏.Infrastructure/PythonRunner.cs` 是 `docs/python-protocol.md` 协议 1.0 的唯一 C# 实现，但全仓没有任何调用方；`Application/Contracts.cs` 中的 `IRunExecutor/IRunStore` 同样零引用。
- 真正执行的链路是：`MainWindow.Run*Async` → `Tools/*PythonTool` → 写 `request.json` + 临时 Python 脚本 → 子进程 → `Algorithm/model/*Util.py` → 私有 `response.json`。这条链路与协议 1.0、Python `base/registry/runner/catalog` 无关。

## 2. 代码规模与界面结构

| 项目 | 实测 |
|---|---|
| `MainWindow.xaml.cs` | 2867 行（`Get-Content` 行数），算法运行、窗格、项目、导航、主题集中在一个类 |
| `AlgorithmDetailsPane.xaml.cs` | 511 行，9 套参数页事件订阅、9 个 `Create*Request`、9 路输入路径 switch |
| 参数页 | `Views/Algorithms/*ParameterView.xaml` 共 10 个（含通用 `BrtParameterView`） |
| 结果页 | `Views/Documents/*View.xaml` 9 个算法各一份 |
| 算法适配器 | `Tools/*PythonTool.cs` 9 个 |
| 算法运行分支 | `RunCurrentAlgorithmAsync` 按 `_currentAlgorithm.Id` 做 9 路 if/else 分派 |

界面由“停靠窗格（左/右/底）+ 文档标签 + 输出/任务/问题页签”组成，视觉基础是 MaterialDesign 的工业风。这个布局可以复用其信息组织方式，但算法页不能继续按“一算法一 C# 参数页 + 一 Tool”扩展。

## 3. 九个算法与真实 Python 实现

`Data/algorithm-catalog.csv` 是 UI 侧权威清单，`Algorithm/model/catalog.py` 是 Python 侧注册清单，两者字段和分类已经漂移（例如相关性分析在 CSV 是“特征工程”，在 `catalog.py` 是“数据分析”）。

| Id | 名称 | Python 实现 | 关键依赖 | 旧支持层依赖 |
|---|---|---|---|---|
| correlation_analysis | 相关性分析 | `CorrelationAnalysisUtil.py` | pandas | 无 |
| cementing_quality | 固井质量评价 | `CementingQualityUtil.py` | torch, torchvision, PIL, requests, joblib | support.py |
| curve_reconstruction | 曲线重构 | `CurveReconstructionUtil.py` | torch, xgboost, optuna, sklearn, joblib | support.py |
| curve_reconstruction_transformer | Transformer 曲线重构 | `CurveReconstructionUtil_transformer.py` | torch, sklearn, numpy | 无 |
| diagenetic_facies | 成岩相识别 | `DiageneticFaciesUtil.py` | sklearn, scipy, joblib | support.py |
| lithofacies | 岩相识别 | `LithofaciesUtil.py` | torch, xgboost, sklearn, joblib | 无 |
| reservoir_classification | 储层分类 | `ReservoirClassificationUtil.py` | sklearn, joblib | support.py |
| reservoir_properties | 储层物性预测 | `ReservoirPropertiesUtil.py` | sklearn, joblib | support.py |
| reservoir_sand_thickness | 储层砂体厚度预测 | `ReservoirSandThicknessUtil.py` | sklearn, joblib, numpy, pandas | support.py |

说明：

- 九个算法在 C# 侧都有 `Run*Async` 和 `*PythonTool`，但旧开发文档又声称只有相关性分析真正接通；两者矛盾。审计只确认“代码路径存在”，**不确认九套算法在当前数据/依赖下都能跑通**。
- `Algorithm/model/support.py` 提供 `ModelService/get_config/*Exception` 等进程内桩，依赖全局模型目录和实体对象。除相关性分析外，多数 Util 直接或间接依赖它，不能原样作为独立插件运行。
- `Algorithm/model/catalog.py` 的 `IntegratedModelAlgorithm.run()` 固定返回 `success=False`，`Algorithm/runner.py` 的 `main()` 又写死相关性分析，因此 Python 平台层只是未接线的骨架。

## 4. 旧执行链路的具体问题

1. **每个 Tool 内嵌约 100 行 Python 启动脚本**（读表、字段处理、monkey-patch 模型超参、伪造实体、写 response）。九个 Tool 共约 900 行重复胶水代码。
2. **没有统一协议**：C# 读的是各 Tool 私有 `response.json`；协议 1.0 的 JSONL 事件从未实现。
3. **stdout 被读取后丢弃**，Python 的 `print` 不能实时显示；无进度、无超时、无取消。
4. **结果生命周期很短**：启动删除整个 `Cache/runs` 根，退出删除当前 run；结果 CSV、joblib 模型、scaler 都只存活于本次运行。
5. **字段配置是全局单份**：`Services/ModelingDataConfigurationService.cs` 固定写 `AppContext.BaseDirectory/Config/modeling-data-config.json`，按单个数据源路径匹配；切换数据源即覆盖，不随项目保存。
6. **项目文件不保存运行历史**：`ProjectDocument` 只有 FormatVersion/ProjectId/Name/Description/时间/数据源列表。
7. **算法元数据散落四处**：CSV、`AlgorithmViewRegistry.BuiltInAlgorithms`、`catalog.py`、各 Tool 的隐式 id。新增算法需要改 6–7 个 switch/页面/Tool。
8. **没有测试工程、没有 DI 容器**；状态通过静态服务和 UI 字段共享。

## 5. Python 环境探测

本机可用环境（实际检查）：

| 环境 | Python | 依赖 |
|---|---|---|
| `D:\Users\yiwenWang\miniconda3\envs\DP-learn\python.exe` | 3.13.7 | pandas 2.3.3, numpy 2.4.4, scikit-learn 1.7.2, joblib 1.5.2, openpyxl 3.1.5, torch 2.8.0+cu129, xgboost 3.1.1 |
| `C:\Python314\python.exe` | 3.14.7 | 无 pandas/sklearn |
| `D:\Users\yiwenWang\miniconda3\python.exe`（base） | — | 无 pandas/sklearn |

首版环境配置选择 `DP-learn`，不自动安装依赖、不升级依赖。

## 6. 迁移决策

### 复用

- 工业风蓝白视觉语言、MaterialDesign 依赖、圆角卡片/阴影/微软雅黑字体。
- “数据文件 → 字段识别 → 训练前校验 → 结果/日志”的业务顺序。
- 储层砂体厚度算法的核心数学实现（MinMaxScaler、GradientBoostingRegressor、训练/验证切分、MAE/均值指标口径、预测结果拼接）。
- 九个原始 Python 实现完整保留在 `Legacy/PythonAlgorithms`，不运行、不标记为已完成插件。

### 重写

- 用“插件清单 + 通用表格输入 + 动态参数表单 + 统一 Runner”替代 9 套 C# 参数页/Tool/分派。
- 运行结果写入 `Projects/<项目>/Runs/<runId>/`，永久保存；`Temp/` 只放临时文件。
- 用 `plugin.json` 作为唯一算法元数据源；C# 只认识插件契约，不再认识具体算法。
- 项目/字段/参数状态按项目或插件持久化，不再使用全局单份字段配置。

### 不迁移

- Domain/Application/Infrastructure 三个未接线项目（避免把空壳带进新工程）。
- 结果缓存自删除策略、全局静态字段配置、9 路算法 switch、九个独立参数页和结果页。
- `bin/obj/.vs/发布版本/大型实验输出/原始科研数据`。

## 7. 首个样板插件

选择 `reservoir_sand_thickness`，理由：

- 旧实现完整、短小（`ReservoirSandThicknessUtil.py`），数学逻辑可逐行核对。
- 依赖 `pandas/numpy/scikit-learn/joblib` 在本机 `DP-learn` 环境全部可用。
- 参数具有代表性：`train_ratio`、`n_estimators`、`learning_rate`、`max_depth`（旧 Session 默认值分别为 0.75、200、0.01、2）。
- 输出可检查：预测 CSV、模型文件、指标。

移植时保留：

- 按 `train_ratio` 顺序切分训练/验证；
- 对 X 做 MinMaxScaler，且 scaler 只在训练集 fit；
- `GradientBoostingRegressor(random_state=42, n_estimators, learning_rate, max_depth)`；
- `validation_mape = mean_absolute_error(y_validation, y_pred) / mean(y_validation)`，结果字段名仍为 `mape`，并在 UI/文档注明这是旧实现口径；
- 预测全量数据时保留第一列（深度/索引列）并拼接预测列；
- 模型与 scaler 落盘。

为避免旧 `support.py` 的全局 ModelService，插件直接把模型/scaler 保存为 joblib 文件，不改变训练与预测公式。

## 8. 审计结论

旧项目可直接复用的是“视觉基础 + 数据字段检查经验 + 单个算法数学实现”；不可直接复用的是“以 C# 页面/Tool 为中心的扩展方式”和“以本次运行缓存为中心的结果生命周期”。新项目采用轻量模块化单体：一个 WPF 基座、一个插件扫描器、一个动态参数渲染器、一个统一 Python Runner、一个永久 Run 存储。
