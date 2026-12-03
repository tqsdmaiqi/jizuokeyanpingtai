# 插件驱动的科研算法集成平台 · 迁移报告

## 1. 目标与范围

把旧项目 `D:\C#\科研小宝藏\科研小宝藏` 中“每个算法一套 C# Tool、参数页和 switch”的实现，迁移为插件驱动的轻量模块化单体：

- 新项目唯一修改目标：`D:\C#\插件驱动的科研算法集成平台`
- 旧项目只读，未修改任何源文件
- 首个真实闭环：`reservoir_sand_thickness`（储层砂体厚度预测）
- 其余旧算法代码已复制到 `Legacy\PythonAlgorithms`；能在表格数据上闭环的算法已逐个本地化为插件（见第 5 节），固井质量评价与相关性分析按第 5.3 节的理由不做插件

## 2. 已完成内容

### 工程与基座

- WPF `net10.0-windows` 工程，`MaterialDesignThemes 5.3.2` 仅用于基础控件，界面为自绘样式。
- 运行目录由 `Infrastructure\AppPaths.cs` 统一解析：
  - 优先 `SCIPLATFORM_HOME`
  - 否则从程序目录向上查找同时包含 `Plugins` 与 `Python` 的目录
  - 再退回程序目录
- 插件目录是算法元数据的唯一来源；C# 不按算法 id 写 switch。

### 插件系统

- `Services\PluginManagerService.cs`：扫描 `Plugins\<dir>\plugin.json`，校验 schema、必需字段、入口文件/函数、环境、参数和输入类型、重复 id；无效插件保留并显示具体原因。
- `Services\ParameterRendererService.cs`：按 `group` 和参数类型动态生成控件，支持 integer/number/boolean/string/enum/file；无任何算法专用参数页。
- `PluginEntry` 仅作为运行时视图模型，没有额外的持久化实体。

### 执行链路

- `Services\PythonRunnerService.cs`：启动 `python -u Python\runner.py --request ... --plugin-dir ...`，三路重定向，逐行读取 stdout JSONL；取消时向 stdin 写 `cancel`，宽限后 `Kill(entireProcessTree:true)`。
- `Python\runner.py`：动态加载 `algorithm.py` 的 entryPoint；插件 `print` 被重定向到 stderr，stdout 只保留协议 JSONL；成功、取消、异常都写 `result.json`。
- 已修复的真实阻塞：stdin 监听线程必须放在插件模块导入之后启动，否则在 GUI 管道环境下会与 numpy C 扩展初始化互相卡住（导入从 60 秒以上降到约 2 秒）。

### 运行与历史

- 每次运行唯一目录：`Projects\<项目>\Runs\run_NNN`
- 目录内容：`request.json`、`parameters.json`、`result.json`、`run.log`、`artifacts\`
- 历史运行永久保留，重启后仍可查看；`Temp` 与 `Projects` 分离。
- `Services\RunManagerService.cs` 负责创建、列出、读取和打包运行；没有数据库。

### UI

- 蓝色纵向导航 + 顶部工具栏 + 算法库 + 三栏工作区 + 底部日志抽屉。
- 数据输入区由基座统一提供文件选择、格式/行列数、目标列、特征列。
- 参数区按插件元数据动态生成；结果区显示指标、artifact 入口、日志摘要、历史运行。

## 3. 真实数据验证

数据：`F:\Data\海南砂体厚度预测\处理结果_v2\LD\TH2I-黄二段一气组\04最终建模样本.xlsx`
（50 行 × 8 列；目标列 `砂厚`；特征 x、y、RMS_amplitude、Arc_length、Average_energy）

已通过 WPF 基座完成的运行（`run_012` 为修复导入阻塞后的首次完整验证）：

| 项       | 结果                                                                                |
| -------- | ----------------------------------------------------------------------------------- |
| 插件扫描 | 1 个有效插件，环境 `DP-learn` 3.13.7                                                |
| 动态参数 | train_ratio / n_estimators / learning_rate / max_depth / 缺失值处理均正常渲染与校验 |
| JSONL    | 进度 0/3/20/45/65/75/92/100，结果状态 `success`                                     |
| 指标     | 训练 38、验证 12；MAE 0.400297；旧口径 MAPE 0.170999                                |
| 产物     | `prediction.csv`（UTF-8-BOM，50 行）、`model.joblib`、`scaler.joblib`               |
| 重启历史 | `run_002` 成功记录在重启后仍显示，`run_001/003/005` 显示未完成                      |
| 取消     | 按钮与“请求取消运行”日志已接通；2 秒内完成的插件仍可能先成功，取消竞态尚未完全闭环  |
| 构建     | `dotnet build 插件驱动的科研算法集成平台.slnx`：0 警告 0 错误                       |

## 4. 已知限制

- **取消竞态**：插件导入完成后才启动取消监听；对于约 2 秒即完成的算法，5 秒宽限会让它先成功。本次交付如实记录，不伪造取消成功。
- 运行历史没有数据库索引，项目很多时列表扫描会变慢。
- 插件依赖只检查解释器是否存在；不自动安装/升级依赖，依赖缺失需用户在 `Config\python-environments.json` 指定的环境中自行准备。
- GUI 自动化可访问名仍是模型类型名（如 `Models.PluginEntry`），视觉列不受影响。
- 旧算法里的超参寻优从 Optuna TPE 改为「手动参数 + 可选随机搜索」，寻优曲线与历史结果不会与前平台逐点重合。
- 旧平台的「MAPE」实为 `MAE / 验证集均值`，新平台保留该口径并显式标注为「MAPE（旧口径：MAE/验证均值）」，不要按标准 MAPE 解读。

## 5. 旧算法本地化对照表

`Plugins\<目录>\` 的插件全部通过 `Python\runner.py` 真实运行验证，输入均为 Excel（`.xlsx` / `.xls`）表格。

| 旧算法（catalog.py）               | 插件目录                                 | 任务（当前 ID）                | 主要指标                             |
| ---------------------------------- | ---------------------------------------- | ------------------------------ | ------------------------------------ |
| `reservoir_sand_thickness`         | `Plugins\ReservoirSandThickness`         | `reservoir.sand_thickness`     | MAE、RMSE、R²、旧口径 MAPE           |
| `reservoir_properties`             | `Plugins\ReservoirProperties`            | `reservoir.properties`         | 同上                                 |
| `diagenetic_facies`                | `Plugins\DiageneticFacies`               | `reservoir.diagenetic_facies`  | 准确率、宏平均 F1、加权 F1、混淆矩阵 |
| `lithofacies`                      | `Plugins\Lithofacies`                    | `reservoir.lithofacies`        | 同上                                 |
| `reservoir_classification`         | `Plugins\ReservoirClassification`        | `reservoir.classification`     | 同上                                 |
| `curve_reconstruction`             | `Plugins\CurveReconstruction`            | `welllog.curve_reconstruction` | 滑窗顺序切分 + MAE/RMSE/R²           |
| `curve_reconstruction_transformer` | `Plugins\CurveReconstructionTransformer` | `welllog.curve_reconstruction` | 同上                                 |

> 本表为迁移完成时的口径。后来分类维度从「机器学习任务类型」改为「科研任务对象」，
> 上表第四列已同步为当前 `capabilities.json` 中的任务 ID；`tabular.regression` →
> `general.regression` / `welllog.curve_reconstruction` / `reservoir.sand_thickness` / `reservoir.properties`，
> `tabular.classification` → `reservoir.lithofacies` / `reservoir.diagenetic_facies` / `reservoir.classification`。

细分决策见 5.3 节。

### 5.1 公共 Python 骨架

迁移时把重复代码收敛到 `Python\common\`，插件本身只保留「读什么、怎么建模型、额外报什么指标」三件事：

| 模块                          | 作用                                                                                   |
| ----------------------------- | -------------------------------------------------------------------------------------- |
| `common\preprocessing.py`     | 统一缺失值策略、分类编码、目标转换，产物 `preprocessing.json` / `preprocessing.joblib` |
| `common\regression.py`        | 逐行回归骨架 `run_regression`                                                          |
| `common\classification.py`    | 分类骨架 `run_classification`，含混淆矩阵与逐类别指标                                  |
| `common\sequence.py`          | 滑窗序列回归骨架 `run_sequence_regression`（按行序切分，绝不打乱）                     |
| `common\resampling.py`        | 类别不平衡处理（RWDLS 过采样、SMOTE）                                                  |
| `common\torch_cnn.py`         | 一维 CNN 分类器 `TorchCNNClassifier`                                                   |
| `common\torch_lstm.py`        | 多层 LSTM 回归器 `TorchLSTMRegressor`                                                  |
| `common\torch_transformer.py` | Transformer Encoder 回归器 `TorchTransformerRegressor`                                 |

**PyTorch 包装类必须放在 `Python\common\`，不能写在插件目录里。** 原因：`Python\runner.py` 用 `importlib` 把插件模块注册成 `plugin_<目录>_<文件>` 这种动态名字，`joblib` 保存的 pickle 记录了该模块名，脱离 runner 的解释器无法重新导入它。放在 `common\` 下，`joblib.load` 才能按 `common.torch_cnn.TorchCNNClassifier` 之类的稳定路径还原模型。

### 5.2 相对旧实现的行为变化

- **响应与取消**：插件把 `context.log` / `context.check_cancelled` 作为构造参数注入模型包装类，不进 pickle；旧实现直接写 `print`，无进度无取消。
- **缺失值**：旧实现各自零散 `dropna`，部分算法（曲线重构）靠「找到第一个非 NaN 行」隐式跳过；新平台由 `preprocessing` 声明 + 界面参数统一处理，预处理后仍残留 NaN 直接报错。
- **模型复用**：旧实现按 `uuid` 存模型并在同名文件存在时直接加载复用；新平台每次运行重新训练，产物落在本次运行目录，避免误用旧模型。
- **随机种子**：统一 `random_state=42`，同一份数据重复运行可复现。

### 5.3 未做成插件的旧算法

| 旧算法                 | 结论         | 理由                                                                                                                                                                                                                     |
| ---------------------- | ------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `correlation_analysis` | 不单独做插件 | 平台已把它做成界面第 2 步「相关性分析」+ `context.correlation(...)`，所有回归/分类插件都会自动产出 `correlation_matrix.csv` / `correlation_report.md` / `correlation_summary.json`。再包一层插件会造成同一功能两个入口。 |
| `cementing_quality`    | 暂不迁移     | 输入是固井质量成像图片（`PIL` + `torchvision`），需要下载/裁剪深度标尺图，再按深度切图送 CNN；与「表格数据」输入模型不兼容，且依赖旧 `support.py` 的远程服务桩。                                                         |

### 5.4 禁止复用 `Legacy\PythonAlgorithms\support.py`

`support.py` 提供 `get_config` / `KldDataAdapter` / `kld` 等进程内桩，依赖旧平台的全局模型目录、实体对象和远程服务；新插件一律不导入它，需要的配置直接由界面参数传入。

### 5.5 本次冒烟验证记录

均在 `DP-learn`（Python 3.13.7）环境、`.xlsx` 输入下运行：

| 插件                             | 分支             | 指标                                                         |
| -------------------------------- | ---------------- | ------------------------------------------------------------ |
| `Lithofacies`                    | XGBoost          | 准确率 0.8，宏平均 F1 0.800809，加权 F1 0.797168             |
| `Lithofacies`                    | 一维 CNN         | 准确率 0.683333，宏平均 F1 0.611094（240 训练 / 60 验证）    |
| `DiageneticFacies`               | 随机森林 + SMOTE | 准确率 0.895833，宏平均 F1 0.904196（SMOTE 192 → 364）       |
| `ReservoirClassification`        | GBDT             | 准确率 0.805556，宏平均 F1 0.825586                          |
| `ReservoirProperties`            | GBRT             | MAE 0.966033，RMSE 1.202773，R² 0.70038                      |
| `CurveReconstruction`            | XGBoost          | MAE 0.007916，R² 0.769941（回看 6 层，311 训练 / 104 验证）  |
| `CurveReconstruction`            | LSTM             | MAE 0.007506，R² 0.799613（结构 48 → 24，计算设备 cuda）     |
| `CurveReconstructionTransformer` | Transformer      | MAE 0.01325，R² 0.465662（隐藏 64 / 4 头 / 2 层，序列长 10） |

三个 PyTorch 产物（`torch_cnn` / `torch_lstm` / `torch_transformer`）都额外验证了「脱离 runner 的独立解释器 `joblib.load` → `predict` 正常」，证明模型文件在平台之外可用。

## 6. 运行方式

```powershell
dotnet build "D:\C#\插件驱动的科研算法集成平台\插件驱动的科研算法集成平台.slnx"
& "D:\C#\插件驱动的科研算法集成平台\插件驱动的科研算法集成平台\bin\Debug\net10.0-windows\插件驱动的科研算法集成平台.exe"
```

首次使用：算法库按能力分组折叠展示（表格数据分析 / 遥感影像分析 / 空间分析 / 地学建模），展开后选中具体算法 → 选择样例表 → 确认目标列/特征列 → 运行。
运行历史在 `Projects\默认项目\Runs`，不会被应用退出清理。

旧项目审计见 `docs\migration-audit.md`；插件开发规范见 `docs\plugin-development.md`。
