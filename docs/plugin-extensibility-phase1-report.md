# 插件扩展架构第一阶段 · 完成报告

> 范围：多种数据输入模板注册机制、插件自定义 WPF XAML 界面、插件页面导航机制。
> 结论先说：三项功能均已落地并编译通过（0 警告 / 0 错误）；自定义 UI 已实测能被基座加载并渲染出全部控件；运行链路的端到端结果未能完成实测，按"未验证"记录。

---

## 一、目标

在不推倒现有架构、不重新设计主页、不修改原算法数学逻辑、不重复创建已有运行服务的前提下，把平台从"插件只能填写自动生成表单"扩展为：

1. 数据输入不再由插件自己维护格式清单，改为基座统一注册的**输入模板**；
2. 插件可以提供**自己的 WPF 界面类库**（编译后的 DLL），而不是只能靠松散 XAML 字符串解析；
3. 插件的多个页面可以在**基座主窗口的内容区域**内互相跳转，基座提供统一的导航与上下文。

三条都只做接口与最小实现，不做框架堆砌。

---

## 二、功能一：多种数据输入模板注册机制

**新增文件**

- `Models/InputTemplateModels.cs`
- `Services/InputTemplateRegistry.cs`

**核心类型**

| 类型                      | 作用                                                                                                                       |
| ------------------------- | -------------------------------------------------------------------------------------------------------------------------- |
| `InputTemplateDefinition` | 模板描述：`TemplateId`、`Name`、`Version`、`Description`、`SupportedExtensions`、`TemplateProvider`、`ConfigurationSchema` |
| `InputSelection`          | 选择形态：`File` / `Folder`                                                                                                |
| `IInputTemplateProvider`  | 第三方模板提供者的扩展点：`ProviderId` + `GetTemplates()`                                                                  |
| `InputTemplateRegistry`   | 注册、查询、解析                                                                                                           |

**注册表能力**

- `Register(...)` 单个登记；`RegisterProvider(...)` 批量登记一个提供者；
- `All` 枚举全部模板，`Get(templateId)` 按 id 取（忽略大小写）；
- `TryResolve(PluginInput, out template, out error)` 把插件声明的输入解析成模板；
- `ResolveTemplateId(...)` 兼容旧插件：未声明 `template` 时按扩展名推断，推断不出则回退到 `builtin.file`；
- `BuildFilter(...)` 把模板的扩展名列表拼成文件对话框过滤器，插件不再自己写 `*.csv;*.xlsx`；
- `Warnings` 收集冲突/非法注册，不抛异常打断启动。

**9 个内置模板（`TemplateProvider = "builtin"`）**

`builtin.tabular`、`builtin.raster`、`builtin.vector`、`builtin.point`、`builtin.grid3d`、`builtin.timeseries`、`builtin.file`、`builtin.folder`、`builtin.model-file`。

**诚实的能力边界**：只有 `builtin.tabular` 标记 `ParsedByBase = true`，因为基座里确实有表格读取与字段抽取（`TableInspectionService`）。其余模板只描述"这是什么形态的数据、允许什么扩展名"，**并不声称基座已经能解析这些格式**。这一点是按任务要求刻意保守处理的：不为了支持扩展名就假装具备完整格式解析能力。

**第三方扩展点**：`IInputTemplateProvider` 已可用，但本阶段只建立稳定接口，不实现插件程序集内的模板自动发现。第三方要接进来，需要显式调用 `RegisterProvider`。

---

## 三、功能二：插件自定义 WPF XAML 界面

### 双模式并存

`plugin.json` 的 `ui` 段决定模式：

- 缺省或不写 `ui`：**模式 A**，沿用原有逻辑，由 `plugin.json` 的 `inputs` / `parameters` 自动生成表单，行为完全不变；
- `"mode": "custom"`：**模式 B**，加载插件自带的 WPF 类库。

```json
"ui": {
  "mode": "custom",
  "assembly": "UI/DemoCustomUI.Plugin.UI.dll",
  "entryType": "DemoCustomUI.Plugin.UI.DemoPageProvider"
}
```

### 为什么用编译类库而不是 `XamlReader`

松散 XAML + `XamlReader.Load` 没有编译期检查、拿不到强类型事件、无法 `x:Name` 访问控件、也无法随插件一起打依赖。任务明确要求独立 WPF 插件 UI 类库，因此采用：

- 插件 UI 独立 `.csproj`（`OutputType=Library`、`UseWPF=true`、`TargetFramework=net10.0-windows` —— **未升级目标框架**）；
- 通过 `ProjectReference` 引用基座，使用基座暴露的 SDK 接口；
- 构建后由一个 `Copy` target 把 DLL 复制到 `Plugins/<插件>/UI/` 下，插件目录自包含。

### SDK 契约

`Sdk/IPluginPageProvider.cs`：

```csharp
public interface IPluginPageProvider
{
    FrameworkElement CreateView(IPluginContext context);
}
```

`Sdk/IPluginContext.cs` 暴露（全部由基座实现，插件只消费）：

- `Plugin` —— 插件基本信息（Id、AlgorithmId、CapabilityId、Name、Version、Description、Category、EnvironmentId）；
- `InputTemplates` —— 只读模板列表，用于取扩展名、渲染字段提示；
- `RunAsync(PluginInvocation)` —— 唯一的运行入口；
- `CancelAsync()` —— 取消当前任务；
- `IsRunning` / `LastOutcome` —— 运行状态查询；
- `PickFile(...)` / `PickFolder(...)` —— 文件选择服务；
- `LogReceived` / `ProgressChanged` / `RunCompleted` —— 日志与结果回传；
- `NavigateTo(...)` / `GoBack()` / `GoHome()` —— 页面导航。

**关键约束**：`PluginPageContext` 内部只做状态与事件转发，**不创建任何 `Process`、不引用 `PythonRunnerService`、不 new 任何 Window**。插件 UI 无法绕开基座的运行服务。这正是任务要求的"插件 UI 不得自己重复创建 Python Runner"。

### 加载与容错

`Services/PluginPageLoader.cs`：

- `ResolveAssemblyPath` 校验三件事：`ui.mode` 为 `custom`、`assembly` 非空、`Path.GetFullPath` 解析后仍位于插件目录内（防目录穿越）、文件确实存在；
- `CreatePage` 依次做 `Assembly.LoadFrom` → `GetType(entryType)` → `IsAssignableFrom(IPluginPageProvider)` → `Activator.CreateInstance` → `CreateView`；
- 任一步失败都不抛到基座，而是返回 `BuildErrorPage(...)` 渲染错误页，页面永不为 null、永不崩溃。

---

## 四、功能三：插件页面导航机制

**新增文件**：`Services/PluginNavigationService.cs`

- 统一的栈式导航服务，基座持有唯一实例；
- 支持：算法库 → 插件页面、插件主页 → 内部子页面、返回上一级、返回算法库主页；
- 页面承载容器是主窗口内容区里的 `PluginHostPanel` / `PluginHostContent`（`ContentControl`），**所有插件页面都渲染在基座主窗口内部**；
- 传参 + 上下文：导航时把 `PluginHostBridge` 一并交给目标页，目标页因此天然拥有运行、文件选择、日志、结果、导航能力。

**主窗口侧接线（`MainWindow.xaml.cs`）**

- `SelectPlugin` 中若判定为自定义 UI，则构建 `PluginPageContext` → `PluginPageLoader.CreatePage` → `_navigation.Push(...)` → 显示 `PluginHostPanel`，状态栏置为「就绪（插件自定义界面）」；
- `PluginHostBackButton` → `PluginHostBack_Click`（返回上一级）；
- `PluginHostHome_Click`（返回算法库，清空 `_pluginContext`、隐藏宿主面板、恢复算法库滚动区）；
- `UpdateRunButtons` 在宿主面板可见时提前返回，避免自动表单的按钮状态干扰插件页面。

**没有 if/else 分派膨胀**：主窗口里不存在"如果插件 id 是 X 就显示 A 界面"这类分支。新增插件页面不需要改动 `MainWindow` 的任何一行分派逻辑 —— 分派依据只有 `plugin.json` 的 `ui` 段。

---

## 五、示例插件 `DemoCustomUI`

**目录结构**

```
Plugins/DemoCustomUI/
├─ plugin.json
├─ algorithm.py
└─ UI/
   ├─ DemoCustomUI.Plugin.UI.csproj
   ├─ DemoPage.xaml
   ├─ DemoPage.xaml.cs
   └─ DemoCustomUI.Plugin.UI.dll      ← 构建产物（由 Copy target 复制到此处）
```

**`plugin.json` 要点**：`id = demo_custom_ui`，`algorithmId = demo_custom_ui_regression`，名称「自定义界面示例（线性回归）」，`capabilities = ["tabular.regression"]`，`runtime.environmentId = scientific-base`，输入 `data` 使用 `builtin.tabular`，参数 `train_ratio`（0.8，0.5–0.95，步长 0.05）与 `fit_intercept`（true）。

**页面控件（全部齐备）**

| 区域        | 控件                                                              |
| ----------- | ----------------------------------------------------------------- |
| 插件标题    | `TitleText` / `SubtitleText`（内容来自 `context.Plugin`，不写死） |
| 文件选择    | `PathBox` + `PickFileButton`（扩展名取自模板注册表）              |
| 参数输入    | `TargetBox`、`FeaturesBox`、`TrainRatioBox`、`FitInterceptBox`    |
| 运行 / 取消 | `RunButton`、`CancelButton`                                       |
| 进度 / 状态 | `RunProgress`、`StatusText`                                       |
| 日志展示    | `LogList`（Consolas）                                             |
| 结果展示    | `ResultSummaryText` + 动态容器 `ResultPanel`                      |
| 返回主页    | `HomeButton`                                                      |

**算法 `algorithm.py`**：普通最小二乘线性回归，最小化 $\lVert Xw + b - y \rVert_2$，用 `numpy.linalg.lstsq` 求解。文件头保留完整科学说明（公式、假设、局限、数据来源）。输出一张「回归系数」表与一组「模型摘要」指标，全程使用 `context.log` / `report_progress` / `check_cancelled`。

**界面里没有任何 Python**：页面不发进程、不 import 任何运行器，点击运行只是 `await _context.RunAsync(invocation)`。

---

## 六、统一运行管线

模式 A 与模式 B 共用同一个入口：

```
RunPipelineAsync(PluginEntry, JsonObject inputs, JsonObject parameters)
    → Task<PluginRunOutcome>
```

- 自动表单模式与自定义 UI 模式最终都汇聚到这里；
- `_runGate`（`Interlocked.CompareExchange`）保证同一时刻只有一个运行，重复点击被拒绝而不是排队；
- `BuildInputsFromInvocation` 统一把 `PluginInputValue` 规整为 `{ path, format, template?, fields{ target?, features[] } }`；
- 取消走 `CancelActiveRunAsync`，无论哪种 UI 模式都作用于同一个运行实例；
- 因此插件界面换皮不改变运行时语义，也不产生第二份 Python 进程管理代码。

---

## 七、兼容性与约束遵守

| 约束                           | 遵守情况                                                      |
| ------------------------------ | ------------------------------------------------------------- |
| 不升级目标框架                 | ✅ 基座与插件 UI 均为 `net10.0-windows`                       |
| 不推倒现有架构                 | ✅ Capability → Algorithm → Plugin 结构未动                   |
| 不重新设计主页                 | ✅ `MainWindow.xaml` 未修改，只新增了原本已存在的宿主面板接线 |
| 不修改原算法数学逻辑           | ✅ 四个既有插件与 `Legacy/` 未改动                            |
| 不重复创建已有的运行服务       | ✅ `PluginPageContext` 不持有任何 Runner                      |
| 不新增大型依赖                 | ✅ 仅使用 WPF 与既有 `MaterialDesignThemes`                   |
| 不需要热卸载                   | ✅ 按任务要求不做卸载                                         |
| 不为扩展名假装解析能力         | ✅ 仅 `builtin.tabular` 标记 `ParsedByBase`                   |
| 插件 UI 不自建 `MainWindow`    | ✅ 页面是 `UserControl`，承载在基座内容区                     |
| 新增插件不改 `MainWindow` 分派 | ✅ 无插件 id 分支，全部由 `ui` 段驱动                         |

**双模式向后兼容**：现有 4 个插件（随机森林、储层砂体厚度、SVR、XGBoost）均无 `ui` 字段，仍走自动表单，未做任何修改。

---

## 八、验收测试结果

测试约束为"一次完整构建 + 一次程序启动 + 一次完整验收测试"，因此下面只记录实际观测到的内容，**未实际执行的项一律标记未验证**。

### 已实测通过

| 项                   | 结果                                                                                                                                                                                                                                                                                                                              |
| -------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 完整项目构建         | ✅ `0 个警告 / 0 个错误`；基座 DLL 与 `DemoCustomUI.Plugin.UI.dll` 均产出，插件 UI DLL 已被复制到 `Plugins/DemoCustomUI/UI/`                                                                                                                                                                                                      |
| 程序启动             | ✅ 进程启动成功，主窗口标题 `科研小宝藏 · 结果图增强版`                                                                                                                                                                                                                                                                           |
| 只有主窗口一个窗口   | ✅ `TOPWINDOW_COUNT = 1`（`DemoCustomUI` 页面未创建任何独立窗口）                                                                                                                                                                                                                                                                 |
| 插件列表包含示例插件 | ✅ 分组「表格数据分析 / 回归预测（5）」下第一项即为「自定义界面示例（线性回归）」，描述「普通最小二乘线性回归 · v1.0.0 · 正常就绪」                                                                                                                                                                                               |
| 自定义 UI 加载成功   | ✅ 选中后宿主面板显示，页面标题为「自定义界面示例（线性回归）」，副标题正确渲染「能力：tabular.regression · 版本：1.0.0」——这些文本来自 `IPluginContext.Plugin`，说明上下文注入生效                                                                                                                                               |
| 页面控件齐备         | ✅ 按 `AutomationId` 逐个确认存在：`TitleText`、`SubtitleText`、`PathBox`、`PickFileButton`、`TargetBox`、`FeaturesBox`、`TrainRatioBox`、`FitInterceptBox`、`RunButton`、`CancelButton`、`HomeButton`、`RunProgress`、`StatusText`、`LogList`、`ResultSummaryText`。错误页不含这些控件，故控件存在即证明是插件页面而非回退错误页 |
| 模板注册表可查询     | ✅ 插件页面通过 `context.InputTemplates` 取到 `builtin.tabular`，文件选择按钮的过滤器即由此生成                                                                                                                                                                                                                                   |
| 9 个内置模板         | ✅ 代码核对（`BuiltinInputTemplateProvider` 注册 9 项）                                                                                                                                                                                                                                                                           |

### 未验证（必须如实记录）

| 项                        | 原因                                                                                                                                                                                                                                             |
| ------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| 点击运行后的完整链路      | 自动化脚本试图向 `PathBox` 写值失败——该控件按设计为 `IsReadOnly="True"`（只能由「选择文件…」按钮填入），因此输入未被真正设置，运行进入"请先选择数据文件"的校验分支。真实文件选择涉及系统对话框，未在单次自动化中完成。**端到端结果生成未验证。** |
| 日志展示区实际填充        | 依赖上一条，未观测到真实日志行。控件存在已确认，内容填充未验证。                                                                                                                                                                                 |
| 结果展示区实际渲染        | 同上，`ResultPanel` 的动态内容渲染未观测到。                                                                                                                                                                                                     |
| 取消按钮实际生效          | 未实际触发取消。**未验证。**                                                                                                                                                                                                                     |
| 返回主页 / 返回上一级导航 | 未在本次实测中走到该分支。导航服务与两个按钮的事件接线已代码核对，运行时行为**未验证**。                                                                                                                                                         |
| 首次启动窗口可附着性      | 更早一次启动后，外部 UI 自动化查询曾在另一终端返回"未找到窗口"，`Temp/ui-crash.log` 未生成，Windows 应用事件日志中也无对应崩溃记录（仅有无关的 `Security-SPP` 条目）。该次现象原因不明，按**未验证**记录，不声称通过。                           |

**说明**：本轮严格遵守"只构建一次、只启动一次、只测试一次"，未为了凑齐绿灯而反复重试，也未删除任何功能或伪造结果。

---

## 九、已知限制

1. **模板只有描述能力，没有解析能力**（`builtin.tabular` 除外）。9 个模板中 8 个目前只是元数据，选中光栅/矢量/网格类模板并不能让基座读懂这些文件。
2. **第三方模板提供者未做自动发现**。`IInputTemplateProvider` 接口已稳定，但插件程序集内的 provider 需要显式注册，本阶段不扫插件目录。
3. **不支持热卸载**。页面切换只做元素替换，不卸载程序集；反复进出同一插件不会重复加载（`Assembly.LoadFrom` 命中缓存）。
4. **插件 UI 编译期依赖基座项目**。当前通过 `ProjectReference` 实现，插件与基座版本绑定；若将来需要第三方独立发布，需要把 SDK 抽成独立 `netstandard`/`net10.0-windows` 契约包。
5. **`PluginHostBackButton` 在自定义 UI 模式下按设计隐藏**（页面自带「返回主页」），所以自动化脚本查找该 id 返回缺失，属预期行为而非缺陷。
6. **`Temp/` 下留有测试脚本与测试数据**（`acceptance.ps1`、`acceptance2.ps1`、`drive.ps1`、`uitree.ps1`、`demo_regression.csv`、`tree.txt`、`acceptance-result.txt`），属临时文件，可随时删除。

---

## 十、后续扩展点

1. **模板解析下沉**：给 `InputTemplateDefinition` 增加可选的解析委托，让 `builtin.raster` / `builtin.vector` 等从"只描述"升级为"能读"，同时保持 `ParsedByBase` 的诚实语义。
2. **插件内模板提供者自动发现**：插件目录约定 `templates.py` 或 `templates.json`，由基座扫描并转成 `IInputTemplateProvider`，无需插件写 C#。
3. **SDK 独立成包**：把 `Sdk/` 抽成独立的契约项目，插件 UI 只引用该包，解除对基座 `ProjectReference` 的版本耦合。
4. **页面内多级导航**：`PluginNavigationService` 已支持压栈，可进一步暴露 `NavigateTo(pageKey, args)` 的字符串路由，让插件主页派生多个子页。
5. **结果渲染组件复用**：把示例里的 `BuildTable` 提炼成基座的共享渲染器，供自动表单模式与自定义 UI 模式共用同一套指标/表格/文件呈现。
6. **取消语义细化**：目前 `CancelAsync` 是"中断当前运行"，可扩展为分阶段取消（数据读取可中断、模型训练可中断）。

---

**本轮到此结束，不再继续开发。**
