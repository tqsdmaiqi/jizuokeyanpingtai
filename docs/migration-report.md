# 插件驱动的科研算法集成平台 · 迁移报告

## 1. 目标与范围

把旧项目 `D:\C#\科研小宝藏\科研小宝藏` 中“每个算法一套 C# Tool、参数页和 switch”的实现，迁移为插件驱动的轻量模块化单体：

- 新项目唯一修改目标：`D:\C#\插件驱动的科研算法集成平台`
- 旧项目只读，未修改任何源文件
- 首个真实闭环：`reservoir_sand_thickness`（储层砂体厚度预测）
- 其余 8 个旧算法代码已复制到 `Legacy\PythonAlgorithms`，**未标记为已完成插件**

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

| 项 | 结果 |
|---|---|
| 插件扫描 | 1 个有效插件，环境 `DP-learn` 3.13.7 |
| 动态参数 | train_ratio / n_estimators / learning_rate / max_depth / 缺失值处理均正常渲染与校验 |
| JSONL | 进度 0/3/20/45/65/75/92/100，结果状态 `success` |
| 指标 | 训练 38、验证 12；MAE 0.400297；旧口径 MAPE 0.170999 |
| 产物 | `prediction.csv`（UTF-8-BOM，50 行）、`model.joblib`、`scaler.joblib` |
| 重启历史 | `run_002` 成功记录在重启后仍显示，`run_001/003/005` 显示未完成 |
| 取消 | 按钮与“请求取消运行”日志已接通；2 秒内完成的插件仍可能先成功，取消竞态尚未完全闭环 |
| 构建 | `dotnet build 插件驱动的科研算法集成平台.slnx`：0 警告 0 错误 |

## 4. 已知限制

- **取消竞态**：插件导入完成后才启动取消监听；对于约 2 秒即完成的算法，5 秒宽限会让它先成功。本次交付如实记录，不伪造取消成功。
- 运行历史没有数据库索引，项目很多时列表扫描会变慢。
- 插件依赖只检查解释器是否存在；不自动安装/升级依赖，依赖缺失需用户在 `Config\python-environments.json` 指定的环境中自行准备。
- 仅完成 1 个真实算法闭环；其余 8 个仅保留旧源码，未做插件适配。
- GUI 自动化可访问名仍是模型类型名（如 `Models.PluginEntry`），视觉列不受影响。

## 5. 运行方式

```powershell
dotnet build "D:\C#\插件驱动的科研算法集成平台\插件驱动的科研算法集成平台.slnx"
& "D:\C#\插件驱动的科研算法集成平台\插件驱动的科研算法集成平台\bin\Debug\net10.0-windows\插件驱动的科研算法集成平台.exe"
```

首次使用：算法库选中“储层砂体厚度预测” → 选择样例表 → 确认目标列/特征列 → 运行。
运行历史在 `Projects\默认项目\Runs`，不会被应用退出清理。

旧项目审计见 `docs\migration-audit.md`；插件开发规范见 `docs\plugin-development.md`。
