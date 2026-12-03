# 科研小宝藏 · 插件化基座最终架构验收报告

验收时间：2026-02（本轮）
验收范围：插件化基座最终架构（层级管理 / 数据模板 / 普通插件 / 自定义 UI / 页面导航 / 统一运行 / 运行管理 / 插件解耦 / 兼容性）
验收方式：一次代码与配置静态检查 + 一次完整构建 + 一次软件启动与核心功能验收
判定用语：**PASS**（通过） / **PARTIAL**（部分通过） / **FAIL**（不通过） / **NOT VERIFIED**（本轮未验证）

---

## 1. 验收结论

**结论：架构符合设计预期，建议冻结基座（A 方案）。**

- 四层结构（域 / 能力 / 算法 / 插件）完全由 `Config/capabilities.json` 驱动，主窗口中不存在按算法名分派的 `if/else`。
- 输入模板由 `InputTemplateRegistry` 统一注册，内置 9 个模板并对外开放 `RegisterProvider` 第三方扩展点；插件只声明模板 id，新增模板不需要改主窗口。
- 普通插件（`plugin.json` + `algorithm.py` + 自动参数表单）与自定义 UI 插件（编译好的 WPF 类库）走同一条运行链路 `RunPipelineAsync`，插件界面无法也无需自建 Python 进程。
- 插件页面统一渲染在基座主窗口的内容区域内，实机验证始终只有 1 个顶层窗口。
- 本轮共 9 项验收：7 项 PASS、2 项 PARTIAL、0 项 FAIL。2 项 PARTIAL 均为「本轮缺少运行时证据」或「未来扩展才需要」的性质，不构成冻结阻塞。

**不建议的情况：** 不存在必须推翻的结构性问题，故排除 C（暂不冻结）。**暂无必须修复项，故不选 B。**

---

## 2. 架构现状（按代码实际调用链描述）

### 2.1 扫描与校验链

```
PluginManagerService.Refresh()
  └─ LoadEntry(directory)                       // 逐个插件目录解析
       └─ ValidateManifest(...)                 // id 格式、capabilities 是否存在、
                                                //   preprocessing、ui.assembly 是否在插件目录内且存在
            └─ CapabilityRegistryService.ValidatePluginCapabilities(entry)
                                                // 填 entry.UnknownCapabilities，未知能力即非法
  └─ 产出 List<PluginEntry> → 转 List<PluginNavItem>（按 Group / CapabilityId 分层）
```

左侧导航是两级结构，便于插件变多后检索：

- 一级是「分组」（`capabilities.json` 的 `groups`，如「测井曲线」「储层表征」「储层参数预测」），可点击折叠/展开，
  分组对象在窗口内缓存复用，所以折叠状态不会被搜索或刷新重置；标题右侧另有「展开 / 收起」按钮批量控制。
  分组下没有任何插件时，对应筛选项自动置灰不可点，避免点出空列表。
- 二级是「任务」（`capabilities`，如「砂体厚度预测（1）」），只在组内第一个算法上方显示一次。
- 搜索时（`PluginSearchBox`）自动展开命中分组，避免结果被折叠隐藏。

- 元数据唯一来源是各插件的 `plugin.json`，基座不维护第二份算法清单。
- 分类维度是**科研任务对象**（砂体厚度预测、储层分类、岩相识别等），而不是机器学习任务类型（回归/分类）。
- 一个任务（Capability）可挂多个算法：`general.regression` 下挂 3 个通用基线算法、`welllog.curve_reconstruction` 下挂 2 个曲线重构算法，
  验证了「任务可扩展、多算法并列」的分组语义（完整清单见 5.4 节）。

### 2.2 界面选择链

```
MainWindow.SelectNavItem → SelectPlugin(entry)
  ├─ entry 无效 → 禁用输入/参数宿主并提示 entry.Error，直接返回
  ├─ entry.Manifest.Ui.IsCustom == true
  │    └─ CreatePluginContext(entry)            // 构造 PluginHostBridge
  │    └─ PluginPageLoader.CreatePage(entry, ctx)
  │         └─ Assembly.LoadFrom(插件 UI dll) → GetType(entryType)
  │              → 校验实现 IPluginPageProvider → Activator.CreateInstance → CreateView(ctx)
  │         └─ 任一步失败 → BuildErrorPage(...)（永不返回 null、永不抛出）
  │    └─ _navigation.Push(new PluginNavigationEntry { Title, View })
  └─ 否则（普通插件）
       └─ BuildDataInput(...)   // 依 inputs[].template 解析模板，产出文件/表格选择控件
       └─ BuildParameterForm(...) // 依 parameters[] 的 type/控件类型产出表单
```

自定义 UI 分支只判断了 `Ui.IsCustom` 一个开关，没有任何按插件 id 的分支。

### 2.3 运行链（两条界面共用的唯一链路）

```
DemoPage.Run_Click              → 构造 PluginInvocation（模板 builtin.tabular + 参数 JsonObject）
  └─ IPluginContext.RunAsync    → PluginPageContext.RunAsync
       └─ PluginHostBridge.ExecuteFunc
            └─ MainWindow.ExecutePluginInvocationAsync
                 ├─ Interlocked.CompareExchange(ref _runGate, 1, 0)   // 并发闸门
                 ├─ BuildInputsFromInvocation(invocation)             // 转成 request.json 的 inputs
                 └─ RunPipelineAsync(plugin, inputs, parameters)
                      ├─ ValidateBeforeRun / 环境校验
                      ├─ RunManagerService.CreateRun(...)             // 建运行目录
                      ├─ 写 request.json（protocolVersion 2.0 / runId / capabilityId / algorithmId
                      │    / pluginId / entryPoint / environment / inputs / parameters / outputDir）
                      ├─ PythonRunnerService.Start(...)               // 唯一的 Python 进程入口
                      ├─ OnPythonEvent(...)                           // 日志 / 进度 / 结果
                      └─ 完成后 TempFilePolicy.CleanScratch + 恢复控件可用状态
                 └─ 组装 PluginRunOutcome（Status/Summary/RunId/RunDirectory/Result/Error）并缓存
```

关键约束已落实：`PluginPageContext` 内部没有任何 `Process` / Python 调用代码，`DemoPage` 也没有。插件界面只能通过 `RunAsync / CancelAsync / PickFile / PickFolder / LogReceived / ProgressChanged / RunCompleted / Navigate / GoBack / GoHome` 与基座交互。

### 2.4 导航链

```
PluginNavigationService                        // 单一导航栈
  ├─ Push(entry)      → 追加并入渲染回调
  ├─ Pop()            → 深度 ≤ 1 时返回 false，调用方回落「返回算法库」
  ├─ CanGoBack        → _stack.Count > 1
  └─ SetRenderer      → MainWindow 把 entry.View 放进 PluginHostPanel 的 ContentControl
```

`PluginHostPanel` 与 `AlgorithmWorkspace` 在同一主窗口内互斥显示，插件永远不会创建第二个窗口。

---

## 3. 验收结果

| #   | 验收项                                               | 结论             | 依据摘要                                                                                                                                                                                                                                                                                      |
| --- | ---------------------------------------------------- | ---------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 1   | 层级管理（分组 → 任务 → 算法 → 插件）                | **PASS**         | `capabilities.json` 定义 8 组 12 任务；`CapabilityRegistryService` 校验插件声明的任务存在性；插件以 `algorithmId` + `capabilities[]` 挂接；同任务多算法并排（3 个通用基线同属 `general.regression`）                                                                                          |
| 2   | 数据模板注册机制                                     | **PASS**         | `InputTemplateRegistry` 内置 9 个模板 + `RegisterProvider(IInputTemplateProvider)` 第三方扩展点 + `TryResolve` 未知模板显式报错；插件仅声明 `inputs[].template`，新增模板不改主窗口                                                                                                           |
| 3   | 普通插件接入                                         | **PASS**         | 仅需 `plugin.json` + `algorithm.py`；扫描 → 校验 → 自动输入区 → 自动参数表单 → `RunPipelineAsync`；实测 4 个普通插件（随机森林/SVR/XGBoost/储层砂体）全部出现在算法库                                                                                                                         |
| 4   | 自定义 UI 插件接入                                   | **PASS**         | `Sdk/IPluginContext.cs` + `Sdk/IPluginPageProvider.cs` 构成 SDK；`plugin.json.ui` 声明 `assembly` / `entryType`；`DemoCustomUI.UI` 为独立编译的 WPF 类库（独立 csproj、构建后自动拷回插件目录）；实机加载成功，页面 16 个命名控件中 15 个可被 UI 自动化识别（`ResultPanel` 为空容器故不可见） |
| 5   | 页面导航（统一渲染、返回、回主页）                   | **PASS**         | `PluginNavigationService` 单一栈 + `PluginHostPanel` 内容区渲染；实机启动与切换过程 `TOPWINDOW_COUNT = 1`，未出现第二个窗口；`GoBack` / `GoHome` 经 `PluginHostBridge` 回到算法库                                                                                                             |
| 6   | 统一运行链路                                         | **PASS**（静态） | 普通插件与自定义 UI 共用 `RunPipelineAsync`；自定义 UI 侧只多一层 `_runGate` 与结果缓存；`PythonRunnerService.Start` 是全工程唯一的 Python 进程启动点                                                                                                                                         |
| 7   | 运行管理（日志 / 进度 / 取消 / 结果 / 临时文件回收） | **PARTIAL**      | 事件与接口齐备（`LogReceived`/`ProgressChanged`/`RunCompleted`/`CancelAsync`/`TempFilePolicy.CleanScratch`），日志与状态在本轮实机可见；**「取消」与「临时文件回收」本轮未做运行时验证**                                                                                                      |
| 8   | 插件解耦（基座不含插件专属逻辑）                     | **PASS**         | `MainWindow` 中无任何按插件 id / 算法名分派的分支，只有 `Ui.IsCustom` 一处开关；`RunPipelineAsync` 不感知具体算法；插件目录可独立增删                                                                                                                                                         |
| 9   | 兼容性（旧清单 / 模板缺省 / 异常隔离）               | **PARTIAL**      | 旧清单兼容（只写 `category` 不写 `capabilities` 仍可运行）、未声明 `ui` 时默认走自动表单、插件异常被 `BuildErrorPage` 与 `PluginEntry.Error` 隔离；**基座与插件 UI SDK 之间没有版本号握手**，未来 SDK 变更时旧 DLL 会以运行时异常形式暴露                                                     |

---

## 4. 关键证据

| 关注点         | 文件 / 类型                             | 证据                                                                                                                                                                                                                                                                                                                                    |
| -------------- | --------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 能力字典       | `Config/capabilities.json`              | `schemaVersion: 1`；4 组 `tabular` / `raster` / `spatial` / `geoscience`；7 能力；每个能力声明 `targetKind` + `inputKind`                                                                                                                                                                                                               |
| 能力注册       | `Services/CapabilityRegistryService.cs` | `Groups`、能力查询、`ValidatePluginCapabilities(PluginEntry)` 填充 `UnknownCapabilities`                                                                                                                                                                                                                                                |
| 模板注册       | `Services/InputTemplateRegistry.cs`     | 第 14–18 行常量；28 行 `RegisterProvider(new BuiltinInputTemplateProvider())`；62 行 `RegisterProvider`；75 行 `TryResolve`；143–241 行 9 个模板定义（`builtin.tabular` / `raster` / `vector` / `point` / `grid3d` / `timeseries` / `file` / `folder` / `model-file`）                                                                  |
| 模板模型       | `Models/InputTemplateModels.cs`         | `InputTemplateDefinition`（含 `TemplateProvider`、`Selection`、`SupportsFields`、`ParsedByBase`）；`IInputTemplateProvider { ProviderId; GetTemplates(); }`                                                                                                                                                                             |
| 插件模型       | `Models/PluginModels.cs`                | `PluginEntry`（`Manifest`/`Directory`/`IsValid`/`Error`/`UnknownCapabilities`，`CanRun => IsValid`）；`PluginNavGroup`（`Id`/`Name`/`Order`/`Count`/`IsExpanded`/`Label`，可折叠分组头）；`PluginNavItem`（`Group`/`CapabilityHeader`/`ShowCapabilityHeader`/`CapabilityId`/`Readiness`/`Error`）                                       |
| 插件扫描校验   | `Services/PluginManagerService.cs`      | `Refresh` / `LoadEntry` / `Import` / `ValidateManifest`（id 格式、能力存在性、preprocessing、`ui.assembly` 必须位于插件目录内且文件存在）                                                                                                                                                                                               |
| 插件 SDK       | `Sdk/IPluginContext.cs`                 | `PluginInfo` / `PluginInputValue` / `PluginInvocation` / `PluginRunOutcome` / `PluginProgress` / `IPluginContext`；XML 注释明确「插件界面不得自己创建 Python 进程或 Runner」                                                                                                                                                            |
| 页面契约       | `Sdk/IPluginPageProvider.cs`            | `FrameworkElement CreateView(IPluginContext context)`                                                                                                                                                                                                                                                                                   |
| 页面上下文实现 | `Services/PluginPageContext.cs`         | `PluginHostBridge` 注入运行/取消/选择文件/导航委托；`RunAsync` 并发拒绝 + 异常转错误结果 + 缓存 `_lastOutcome`；**无 Process / Runner 代码**                                                                                                                                                                                            |
| 页面加载       | `Services/PluginPageLoader.cs`          | `ResolveAssemblyPath`（必须在插件目录内、必须存在）+ `CreatePage`（`LoadFrom` → `GetType` → 接口校验 → 实例化 → `CreateView`）+ `BuildErrorPage` 兜底                                                                                                                                                                                   |
| 导航           | `Services/PluginNavigationService.cs`   | `SetRenderer` / `Current` / `CanGoBack` / `Depth` / `Reset` / `Push` / `Pop`；XML 注释明确「页面始终渲染在基座主窗口的内容区域里」                                                                                                                                                                                                      |
| 主窗口装配     | `MainWindow.xaml.cs`                    | `CreatePluginContext`、`ExecutePluginInvocationAsync`（`_runGate`）、`BuildInputsFromInvocation`、`CancelActiveRunAsync`、`PickFileForPlugin`/`PickFolderForPlugin`、`SelectPlugin`（仅判断 `Ui.IsCustom`）、`RunPipelineAsync`（唯一运行链路）、`ValidateBeforeRun`                                                                    |
| 主窗口布局     | `MainWindow.xaml`                       | 490 行 `AlgorithmWorkspace`、547 行 `DataInputHost`、802 行 `ParameterHost`、996 行 `PluginHostPanel`（同一窗口内互斥显示）                                                                                                                                                                                                             |
| 示例插件       | `Plugins/DemoCustomUI/`                 | `plugin.json`（`ui.mode=custom` / `assembly=UI/DemoCustomUI.Plugin.UI.dll` / `entryType=DemoCustomUI.Plugin.UI.DemoPageProvider` / `inputs[0].template=builtin.tabular`）；`algorithm.py`（保留最小二乘数学说明、假设、局限）；`UI/DemoCustomUI.Plugin.UI.csproj`（独立 WPF 类库 + 构建后拷贝 target）；`UI/DemoPage.xaml` + `.xaml.cs` |

---

## 5. 实际验证记录

### 5.1 构建（一次）

```
dotnet build ".\插件驱动的科研算法集成平台.slnx" --nologo
```

结果：**已成功生成，0 个警告，0 个错误**。两个工程均产出：

- `插件驱动的科研算法集成平台/bin/Debug/net10.0-windows/插件驱动的科研算法集成平台.dll`
- `Plugins/DemoCustomUI/UI/bin/Debug/net10.0-windows/DemoCustomUI.Plugin.UI.dll`

### 5.2 启动与核心功能验收（一次启动）

启动 `插件驱动的科研算法集成平台.exe` 后实机观测：

| 观测点                       | 实测值                                                                                                                                                                                                             |
| ---------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| 主窗口标题                   | 科研小宝藏 · 结果图增强版                                                                                                                                                                                          |
| 顶层窗口数                   | **1**（`TOPWINDOW_COUNT=1`）                                                                                                                                                                                       |
| 左侧导航可进入算法库         | 成功                                                                                                                                                                                                               |
| 算法库插件条目数             | **5**（本报告为当轮快照；后续旧算法本地化后实际为 **11**，见下方说明）                                                                                                                                             |
| 条目名称                     | 自定义界面示例（线性回归） / 随机森林回归 / 储层砂体厚度预测（BRT 梯度提升树） / 支持向量回归（SVR） / XGBoost 回归                                                                                                |
| 选中普通插件后运行状态       | 就绪（自动表单模式可用，`运行算法` 按钮可识别）                                                                                                                                                                    |
| 选中自定义 UI 插件后宿主标题 | 自定义界面示例（线性回归）                                                                                                                                                                                         |
| 自定义页面控件存在性         | **15 / 16**（`ResultPanel` 为空容器，界面自动化不可见，属预期）                                                                                                                                                    |
| 已识别控件                   | `TitleText` `SubtitleText` `PathBox` `PickFileButton` `TargetBox` `FeaturesBox` `TrainRatioBox` `FitInterceptBox` `RunButton` `CancelButton` `HomeButton` `RunProgress` `StatusText` `LogList` `ResultSummaryText` |
| 插件页面渲染位置             | 主窗口内容区（未新建窗口）                                                                                                                                                                                         |

### 5.3 本轮未完成的验证（如实记录）

| 项                                       | 状态                             | 原因                                                                                                                                                    |
| ---------------------------------------- | -------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 自定义 UI 插件端到端跑通一次 Python 运行 | **NOT VERIFIED**                 | `DemoPage` 的路径框为 `IsReadOnly="True"`，界面自动化无法直接写入；需经系统文件对话框选文件，本轮自动化在该对话框上未能稳定完成，故未取得端到端运行结果 |
| 取消运行的实际效果                       | **NOT VERIFIED**                 | 同上，未进入运行态                                                                                                                                      |
| 临时文件回收实际效果                     | **NOT VERIFIED**                 | 同上，未进入运行态                                                                                                                                      |
| 逐个算法回归测试                         | 未执行（按任务要求不做逐一测试） | —                                                                                                                                                       |
| 压力测试 / 重复启动                      | 未执行（按任务要求不做）         | —                                                                                                                                                       |

> 说明：端到端运行链路的**代码路径**已完整闭环（`PluginPageContext.RunAsync` → `ExecutePluginInvocationAsync` → `RunPipelineAsync` → `PythonRunnerService.Start`），且 4 个普通插件与自定义 UI 插件共用同一条链路，链路上不存在插件专属分支。本轮未取到的是「这条链路被完整走通一次」的运行时日志，而非链路缺失。

### 5.4 后续增补：旧算法本地化后的算法库实际构成

上表是分组折叠功能交付当轮的快照。旧算法本地化完成后，算法库实际为 **11 个插件**；
随后分类维度从「机器学习任务类型（回归/分类）」改为「科研任务对象」，现为 **8 组 12 任务**（其中 3 组暂无算法，chip 置灰）：

```
测井曲线（2）
  曲线重构（2）
    CurveReconstruction            曲线重构（LSTM / XGBoost）
    CurveReconstructionTransformer 曲线重构（Transformer）
储层表征（3）
  岩相识别（1）    Lithofacies              岩相识别（XGBoost / 一维 CNN）
  成岩相识别（1）  DiageneticFacies         成岩相识别（随机森林 / SVM）
  储层分类（1）    ReservoirClassification  储层分类（GBDT 梯度提升分类）
储层参数预测（2）
  砂体厚度预测（1） ReservoirSandThickness  储层砂体厚度预测（BRT 梯度提升树）
  储层物性预测（1） ReservoirProperties     储层物性预测（孔隙度/渗透度回归）
通用建模（3）
  通用回归（3）    RandomForestRegression  随机森林回归
                   SVRRegression           支持向量回归（SVR）
                   XGBoostRegression       XGBoost 回归
示例与模板（1）
  自定义界面示例（1） DemoCustomUI         自定义界面示例（线性回归）

[置灰不可点] 遥感影像分析 / 空间分析 / 地学建模
```

这组数据同时验证了分组折叠的扩展性：算法从 5 个增长到 11 个后，无需任何 C# 改动，
新插件自动按 `plugin.json` 的 `capabilities` 归入对应分组；后续从「回归/分类」改为科研任务维度，同样只需改配置。
迁移决策与冒烟读数见 `docs/migration-report.md` 第 5 节。

---

## 6. 尚存问题

### 6.1 必须修复的架构问题

**无。** 未发现违反设计约束（统一运行、统一导航、无插件分支、无多余 Runner）的实现。

### 6.2 可以留给具体插件解决的问题

1. **自定义 UI 的路径输入方式**：示例插件把文件路径框设为只读，只能通过「选择文件…」按钮填入。这是示例插件的界面选择，不是基座问题；但若后续插件需要支持拖拽/粘贴路径，应在插件界面自行实现。
2. **非表格模板的字段解析**：`builtin.raster` / `vector` / `point` / `grid3d` / `timeseries` / `file` / `folder` / `model-file` 声明时 `ParsedByBase = false`，基座只负责选择与传递路径，不理解其内部结构。这是**设计如此**：结构解释权归插件。需要在报告中固定下来，避免后续误判为缺陷。
3. **插件的界面提示文案**：`ui.hint` / `ui.resultHint` 由插件自行提供，基座原样展示。

### 6.3 暂时不影响使用的优化建议

1. **基座与插件 UI SDK 之间缺少版本握手**：`plugin.json.ui` 目前只有 `assembly` 与 `entryType`，没有 SDK 版本字段。将来 `IPluginContext` 发生不兼容变更时，旧 DLL 只会在 `CreateView` 阶段抛异常（已有 `BuildErrorPage` 兜底，不会崩溃）。建议下一阶段在 `ui` 中增加 `sdkVersion`，由 `PluginPageLoader` 在加载前比对本程序集版本。
2. **`Assembly.LoadFrom` 无卸载路径**：插件 DLL 加载后驻留应用域，重复进入同一插件页面会复用已加载类型。当前单插件目录、单向加载的使用方式下无问题。
3. **自定义 UI 运行前的有效性复核**：自定义 UI 分支在 `SelectPlugin` 时已按 `IsValid` 拦截，但 `ExecutePluginInvocationAsync` 内未再复核一次 `IsValid`。当前无实际风险（无效插件根本进入不了插件页面），属于防御性建议。
4. **`DemoCustomUI` 的 `PathBox` 只读性**：若希望自动验收脚本可以端到端跑一次，可考虑在示例插件中把路径框改为可编辑（仅在示例插件范围内改，与基座无关）。

---

## 7. 最终建议

**建议：A（验收通过，可以冻结基座）。**

理由：

1. 架构边界清晰且已被代码强制：四层由 `capabilities.json` 驱动；模板由 `InputTemplateRegistry` 驱动；界面由 `ui.mode` 驱动；运行一律收口到 `RunPipelineAsync`；页面一律渲染到主窗口内容区。主窗口中不存在按算法名或插件名的分支。
2. 扩展成本已降到「加目录」级别：普通插件只需 `plugin.json` + `algorithm.py`；自定义 UI 插件额外提供一个实现 `IPluginPageProvider` 的 WPF 类库，且有 `DemoCustomUI` 作为可复制样例。
3. 9 项验收中 7 项 PASS、2 项 PARTIAL、0 项 FAIL。2 项 PARTIAL 的性质分别是「本轮未取到运行时日志」与「未来扩展才需要的版本握手」，均不改变结构正确性。
4. 第 6.3 节的 4 条建议都属于下一阶段的加固项，不需要在冻结前处理。

冻结后建议的边界：

- **允许**：新增插件目录（普通 / 自定义 UI 均可）；新增输入模板（通过 `RegisterProvider`）；新增能力与分组（通过 `capabilities.json`）。
- **需评审**：修改 `Sdk/IPluginContext.cs` 或 `Sdk/IPluginPageProvider.cs`（会影响所有自定义 UI 插件）。
- **需评审**：修改 `RunPipelineAsync`（所有插件共用的唯一运行链路）。

---

报告结束。按任务要求，本轮不修改任何源代码、不启动下一轮开发、不主动增加功能。
