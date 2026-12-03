# 绘图模板注册与扩展机制实施报告

日期：2026-12-03
范围：结果图件声明协议、绘图模板注册中心、7 种内置自绘模板、「图件」结果区改造、自定义绘图扩展点

---

## 一、现有绘图架构检查结果

改造前逐一核对了既有链路，结论如下。

**已有能力**

| 位置                                                     | 现状                                                                                                           |
| -------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------- |
| `Controls/NumericResultPlot.cs`                          | 自绘 `FrameworkElement`，只认 `observed` / `predicted` 两列，专用于回归验证集                                  |
| `Controls/SpatialPlot.cs`                                | 自绘空间散点，由 `plugin.json` 的 `spatialVisualization` 配置驱动，只读 Point 几何                             |
| `Controls/CorrelationPanelView.cs`、`DataProfileView.cs` | 插件自带界面拿到的通用面板，与结果区解耦                                                                       |
| `MainWindow.Visualization.cs`                            | 自行扫描产物目录里所有 CSV/TSV，按文件名与列名硬编码决定画什么（`prediction.csv` 或含 `observed`+`predicted`） |
| `Sdk/IPluginPageProvider.cs`                             | 插件可以返回任意 `FrameworkElement` 作为自己的操作界面                                                         |
| `Services/PluginPageLoader.cs`                           | `Assembly.LoadFrom` 加载插件程序集，异常时有 `BuildErrorPage` 兜底                                             |

**关键问题**：结果是「基座猜图」。图件种类写死在 C# 里，插件说不了自己要什么图，新增一种图必须改 `MainWindow`，这与已有的「插件自带界面」扩展点形成割裂——界面能扩展，结果图不能。

**技术约束**：项目只有 `MaterialDesignThemes` 一个 NuGet 包，没有任何图表库；全部绘图是 `OnRender(DrawingContext)` 手绘。本次沿用这一路线，未引入 OxyPlot / LiveCharts / ScottPlot 等依赖。

---

## 二、新增绘图模板注册机制

### 2.1 分层

```
result.json 的 visualizations[]        ← 插件只写声明（数据）
        ↓
RunManagerService.LoadResult           ← 解析 + 路径越界校验（事实）
        ↓
VisualizationTemplateRegistry.Render   ← 按 template 选模板并渲染（机制）
        ↓
Controls/Visualization/*Plot           ← 具体画法（实现）
```

四层各管一件事，任一层的失败都被转换成文字提示，不向上抛异常。

### 2.2 注册中心 API

`Services/VisualizationTemplateRegistry.cs`（349 行）

| 成员                                               | 语义                                                                                      |
| -------------------------------------------------- | ----------------------------------------------------------------------------------------- |
| `Register(VisualizationDefinition)`                | 注册单个模板；`TemplateId` 为空则忽略并记警告；重复 ID 保留先注册者、记警告、**不抛异常** |
| `RegisterProvider(IVisualizationTemplateProvider)` | 批量注册；提供方自身抛异常时只记 `Warnings`                                               |
| `Get(string?)`                                     | 大小写不敏感查表，未注册返回 `null`                                                       |
| `Exists(string?)`                                  | 是否存在                                                                                  |
| `All`                                              | 按 `TemplateId` 排序，供文档与提示稳定输出                                                |
| `Warnings`                                         | 注册期非致命问题集合                                                                      |
| `Render(spec, artifactsDirectory)`                 | 返回 `(FrameworkElement?, string?)`，**任何失败路径都返回 Error 文本，从不抛异常**        |

`Render` 的失败分级（每一级都有独立文案，便于排查）：

1. 模板未注册 → 列出当前可用模板 ID
2. 模板无渲染器
3. `spec.Data` 为空
4. 扩展名不在模板 `SupportedExtensions` 内
5. 路径解析失败 / 越出 artifacts 目录 / 文件不存在
6. 读表异常（带行号）
7. 表只有表头没有数据
8. `mapping` 指向的列不存在 → 提示该文件实际可用列
9. 渲染器返回 `null`
10. 渲染器内部抛异常

这样设计的目的：图件坏了只能坏在图件 Tab 里，不能连累指标、表格、日志和导出。

### 2.3 路径越界口径统一

同一套判定在三处实现，字符串比较方式一致（`OrdinalIgnoreCase` + 末尾分隔符补齐）：

- `VisualizationTemplateRegistry.TryResolveDataPath`（C# 渲染期）
- `RunManagerService.IsInsideArtifacts`（C# 结果解析期）
- `runner._normalize_visualizations`（Python 边界）

`data` 只允许写相对本次运行 artifacts 目录的路径；写出 `../` 逃逸会被拒绝，且拒绝行为与 Python 侧一致，不会出现「Python 放行、C# 丢弃」的不一致。

---

## 三、七种内置模板实现情况

全部位于 `Controls/Visualization/`，全部继承 `PlotBase`，全部纯手绘。

| #   | TemplateId                   | 显示名         | 必填角色            | 可选选项                  | 实现要点                                                |
| --- | ---------------------------- | -------------- | ------------------- | ------------------------- | ------------------------------------------------------- |
| 1   | `builtin.scatter-fit`        | 散点与拟合线   | x, y                | `showFit`、`showIdentity` | 1:1 虚线 + 最小二乘趋势线                               |
| 2   | `builtin.line`               | 折线趋势       | x, y                | `showPoints`              | 按 X 升序连线；点数 ≤ 400 时叠加散点                    |
| 3   | `builtin.bar`                | 柱状对比       | label, value        | —                         | 类目 > 12 自动转横向，避免标签重叠                      |
| 4   | `builtin.residual`           | 残差图         | observed, predicted | `x`                       | 残差 = 观测 − 预测，画 0 基线与均值线                   |
| 5   | `builtin.feature-importance` | 特征重要性     | label, value        | `top`（默认 15）          | 降序横向条形，条末标注占比                              |
| 6   | `builtin.spatial-map`        | 空间散点图     | x, y                | `value`、`category`       | 等比例 XY；`value` 连续色带着色，`category` 分类着色    |
| 7   | `builtin.contour`            | 等值线（近似） | x, y, value         | `levels`（默认 8，3–12）  | 分箱 + 邻域扩散近似，**类注释明确声明不可用于正式成图** |

### 3.1 `PlotBase` 统一能力

`Controls/Visualization/PlotBase.cs`（257 行）

- 布局常量 `PadLeft=74 / PadTop=46 / PadRight=24 / PadBottom=58`，默认高 360
- 交互：滚轮缩放（钳制 0.2×–200×）、左键拖拽平移、`ResetView` / `ZoomIn`（×1.25）/ `ZoomOut`
- 渲染顺序固定：背景 → 标题 → 缩放提示 → 取数据范围 → 无数据提示 → 网格 → 刻度 → 轴线 → 裁剪 → 子类 `DrawSeries` → 解除裁剪 → X 轴标题 → Y 轴标题（`RotateTransform -90`）→ 脚注
- 刻度数值统一走 `Format`：量级 ≥1e6 或 <1e-3 用科学计数法，其余 `G4`，避免出现 `0.30000000000000004`
- `PlotTheme` 向子类暴露 `Text / Dot / Polyline / Bar / Dashed`，子类不直接碰 `FormattedText`
- `CreateExportCopy()` → `CloneCore()`：导出 PNG 时克隆一份并重置视图，**图片不携带当前缩放平移状态**

### 3.2 关于 `builtin.contour` 的诚实声明

该模板没有实现三角剖分或克里金插值，只是把散点按网格分箱、做邻域扩散后画分层设色与等值线。它只能用于**观察趋势形态**，不能作为正式等值线成图。这一点写进了三处：类注释、模板 `Description`、以及未提供 `note` 时的默认脚注文案。

---

## 四、`result.json` 绘图描述格式

### 4.1 协议

```json
"visualizations": [
  {
    "id": "fit",
    "title": "POR 实测—预测",
    "template": "builtin.scatter-fit",
    "data": "validation_predictions.csv",
    "mapping": { "x": "observed", "y": "predicted" },
    "options": { "showFit": true, "showIdentity": true },
    "note": "验证集散点，虚线为 1:1 理想线，实线为最小二乘拟合"
  }
]
```

| 字段       | 必填   | 说明                                                  |
| ---------- | ------ | ----------------------------------------------------- |
| `id`       | 否     | 本次运行内建议唯一，仅用于调试定位                    |
| `title`    | 否     | 子标签显示名；缺省回退为 `template`，再回退为「图件」 |
| `template` | **是** | 模板 ID，必须写全（如 `builtin.scatter-fit`）         |
| `data`     | **是** | 相对本次运行 artifacts 目录的数据文件路径，不允许越界 |
| `mapping`  | 否     | 数据角色 → 列名；大小写不敏感                         |
| `options`  | 否     | 纯声明对象，由模板自行解释，基座不校验内容            |
| `note`     | 否     | 一行来源说明，显示在图件工具栏与脚注                  |

### 4.2 三处实现的一致性

| 层          | 文件                                               | 行为                                                                                                               |
| ----------- | -------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------ |
| Python 出口 | `Python/runner.py` → `_normalize_visualizations()` | 校验 `template`/`data` 非空；`data` 必须落在 output_dir 内；**文件不存在则静默跳过该条**，不影响其余图件与整个运行 |
| Python 算法 | `Python/common/regression.py`                      | 组装数组，`note` 为中文说明                                                                                        |
| C# 入口     | `Services/RunManagerService.cs` `LoadResult`       | 校验路径越界，越界条目直接丢弃                                                                                     |
| C# 渲染     | `Services/VisualizationTemplateRegistry.cs`        | 再校验一次，越界给明确错误文案                                                                                     |

「缺失文件静默跳过」是刻意的：图件数据由插件自己产出，缺失通常意味着声明写错，不应该让一次绘图声明毁掉整次运行。

### 4.3 回归插件实证

`Temp/smoke_visual/result.json`（随机森林回归，目标列 POR，4 特征）

```
fit        | builtin.scatter-fit        | validation_predictions.csv | x=observed,y=predicted
residual   | builtin.residual           | validation_predictions.csv | x=predicted,observed=observed,predicted=predicted
importance | builtin.feature-importance | feature_importance.csv     | label=feature,value=importance
spatial    | builtin.spatial-map        | prediction.csv             | x=X,y=Y,value=POR
```

`Temp/smoke_visual_svr/result.json`（SVR 回归）

```
fit        | builtin.scatter-fit
residual   | builtin.residual
spatial    | builtin.spatial-map
```

SVR 没有 `feature_importances_`，因此声明里没有 `importance` 一项——这不是渲染失败，是**条件声明**的结果：代码直接跳过，不做代理计算。

---

## 五、结果可视化工作区改造情况

### 5.1 新「图件」Tab 的生成规则

`MainWindow.Visualization.cs` → `RenderVisualizationTab(result, context, generation)`

1. `result.Visualizations.Count == 0` → 直接返回 `null`，**不建空 Tab**
2. 每条声明调用一次 `_visualizations.Render(spec, context.ArtifactsDirectory)`
3. 成功 → 生成「工具栏 + 图」的 `StackPanel`，作为外层 `TabControl` 的一个子标签
4. 失败 → 生成提示卡（标题「图件 X 未能渲染」+ 模板 ID + 错误原因），并汇总进 `EvaluationText`
5. 全部失败（`charts.Items.Count == 0`）→ 返回 `null`，整个「图件」Tab 不出现
6. `generation != _resultGeneration` → 中途放弃，避免旧运行的图铺到新运行的界面上

### 5.2 子标签工具栏

识别出 `PlotBase` 的子类时，工具栏依次提供：**放大 / 缩小 / 重置视图 / 保存图片**。非 `PlotBase` 的第三方控件只显示数据来源说明，不假装提供交互——避免出现按了没反应的按钮。

工具栏末尾固定显示：

```
数据：validation_predictions.csv ｜ 验证集散点，虚线为 1:1 理想线，实线为最小二乘拟合
```

无 `note` 时退化为 `数据：文件名`。

### 5.3 保存 PNG

`SaveVisualizationPng` → `SavePlotPng`

- 走 `PlotBase.CreateExportCopy()`，导出副本视图状态归零
- `Measure` → `Arrange` → `UpdateLayout` 后 `RenderTargetBitmap` 渲染
- 宽度下限 600 px，保证导出图不小于可读尺寸
- 保存失败弹「图件操作失败」对话框，不影响界面其他部分

### 5.4 与旧「图表」Tab 的关系

旧的自动扫描逻辑**保留未删**，作为兼容回退。原因：存量插件和历史运行目录里没有 `visualizations` 声明，删掉会让这些记录变成无图可看。

优先级：`RenderVisualizationTab` 在旧 `charts` 块**之后**调用，并覆盖选中项。顺序很重要——写在前面会被旧逻辑的 `ResultTabs.SelectedItem = chartTab` 覆盖掉。

---

## 六、自定义绘图扩展接口

提供两条互不干扰的路径，取决于图件是「数据驱动」还是「完全自定义」。

### 6.1 路径 A：新增模板（数据驱动，推荐）

适用于「换一种画法看同一份表格」。不写 XAML，只写一个继承 `PlotBase` 的控件 + 一段注册代码。

```csharp
// 1) 定义渲染控件
public sealed class MyHeatmapPlot : PlotBase
{
    public MyHeatmapPlot(DataTable table, int x, int y, int value) { /* 保存列号 */ }
    public override bool HasData => /* 至少一个有限值 */;
    protected override PlotBounds? GetBounds() => /* 数据范围 */;
    protected override void DrawSeries(DrawingContext dc, Func<double,double,Point> map, Rect plot, PlotTheme theme)
    { /* 只写"怎么画"，坐标轴/网格/缩放/导出全部由基类处理 */ }
    protected override PlotBase CloneCore() => new MyHeatmapPlot(...);
}

// 2) 定义并注册模板
public sealed class MyProvider : IVisualizationTemplateProvider
{
    public string ProviderId => "myorg";
    public IReadOnlyList<VisualizationDefinition> GetTemplates() => [
        new VisualizationDefinition
        {
            TemplateId = "myorg.heatmap",
            Name = "热力图",
            Category = "场",
            Description = "按 X/Y 网格统计 value 均值着色。",
            RequiredRoles = ["x", "y", "value"],
            Renderer = ctx => new MyHeatmapPlot(ctx.Table, RequireRole(ctx,"x"), RequireRole(ctx,"y"), RequireRole(ctx,"value"))
            { Title = ctx.Spec.DisplayTitle, Note = ctx.Spec.Note ?? "" }
        }
    ];
}

// 3) 注册（一行）
Registry.RegisterProvider(new MyProvider());
// 或单个：Registry.Register(new VisualizationDefinition { ... });
```

注册后，`result.json` 里写 `"template": "myorg.heatmap"` 即可生效——**不需要修改 `MainWindow`，不需要重新编译基座以外的任何界面代码**。

约束：`TemplateId` 建议用 `提供方.名称` 避免与内置冲突；重复注册不覆盖先注册者，只记警告，所以不会因插件互相覆盖而出现「图昨天还是这样今天变了」的不可解释现象。

### 6.2 路径 B：插件自定义 XAML 图件

适用于交互复杂、或需要多控件组合成的图表面板。复用已有的 `IPluginPageProvider`：

```csharp
public sealed class MyPageProvider : IPluginPageProvider
{
    public FrameworkElement CreateView(IPluginContext context) => new MyCustomChartPanel();
}
```

`PluginPageLoader` 通过 `Assembly.LoadFrom` 加载，异常时回退 `BuildErrorPage`，不会让整个插件列表加载失败。

两条路径的边界：

- 路径 A 产出的是**结果图件**，出现在结果区「图件」Tab，受统一工具栏与 PNG 导出约束
- 路径 B 产出的是**插件操作界面**，出现在插件工作区，交互完全自由

---

## 七、修改文件清单

### 7.1 本阶段新增（9 个）

| 文件                                              | 行数 | 职责                                                                                                              |
| ------------------------------------------------- | ---- | ----------------------------------------------------------------------------------------------------------------- |
| `Models/VisualizationModels.cs`                   | 167  | `VisualizationSpec` / `VisualizationDefinition` / `IVisualizationTemplateProvider` / `VisualizationRenderContext` |
| `Services/VisualizationDataReader.cs`             | 60   | CSV/TSV 读取（`TextFieldParser`）                                                                                 |
| `Services/VisualizationTemplateRegistry.cs`       | 349  | 注册中心 + 内置提供方 + 路径校验                                                                                  |
| `Controls/Visualization/PlotBase.cs`              | 257  | 绘图基类 + `PlotTheme` + `PlotBounds`                                                                             |
| `Controls/Visualization/ScatterFitPlot.cs`        | 72   | 散点与拟合线                                                                                                      |
| `Controls/Visualization/LinePlot.cs`              | 58   | 折线趋势                                                                                                          |
| `Controls/Visualization/BarPlot.cs`               | 99   | 柱状对比                                                                                                          |
| `Controls/Visualization/ResidualPlot.cs`          | 69   | 残差图                                                                                                            |
| `Controls/Visualization/FeatureImportancePlot.cs` | 78   | 特征重要性                                                                                                        |
| `Controls/Visualization/SpatialMapPlot.cs`        | 108  | 空间散点图                                                                                                        |
| `Controls/Visualization/ContourPlot.cs`           | 235  | 等值线（近似）                                                                                                    |

> 计数说明：`PlotBase` 与 7 个模板在同一目录，合计 11 个文件、8 个控件类型（`PlotBase` 为抽象基类不直接实例化）。

### 7.2 本阶段修改（6 个）

| 文件                            | 改动                                                                                          |
| ------------------------------- | --------------------------------------------------------------------------------------------- |
| `Models/RunModels.cs`           | `PluginRunResult` 增加 `Visualizations`                                                       |
| `Services/RunManagerService.cs` | `LoadResult` 解析 `visualizations` + `IsInsideArtifacts` 越界校验                             |
| `MainWindow.xaml.cs`            | 字段 `_visualizations`（注册中心实例）                                                        |
| `MainWindow.Visualization.cs`   | `RenderVisualizationTab` + `SaveVisualizationPng` + 图件 Tab 插入位置调整                     |
| `Python/common/regression.py`   | `spatial_columns`、条件 `feature_importance.csv`、`visualizations` 声明、`artifacts` 条件追加 |
| `Python/runner.py`              | `_normalize_visualizations()`，三处 payload 均带 `visualizations`                             |

### 7.3 未改动

- 所有 `plugin.json` 的 `parameter.label` 与 `enum.options` 字符串（阶段三的冻结约定）
- 任何回归 / 分类 / 序列模型的训练与预测数学
- `Python/runner.py` 的进程编排与协议骨架（只加字段，不改结构）
- `Legacy/` 目录

---

## 八、唯一一次构建结果

**命令**

```powershell
dotnet build 插件驱动的科研算法集成平台\插件驱动的科研算法集成平台.csproj -v q
```

**结果：成功**

```
EXITCODE = 0
0 个警告
0 个错误
耗时 00:00:17.03
```

### 8.1 如实记录：首轮编译的 4 个 CS8852

第一轮编译**没有通过**，报 4 处 `CS8852`：

```
positional member 'PlotBounds.MinX' cannot be assigned in an object initializer
（同理 MinY / MaxX / MaxY）
```

原因：`PlotBounds` 是 `readonly record struct`，位置参数成员是 `init`-only；而 `Expand()` 里写的是 `MinX -= 0.5` 这种对 `this` 的赋值，在该类型上不合法。

定位后做了**一处**修复（不是循环试错）：把 `Expand()` 改成局部变量接收后整体构造返回。

```csharp
public PlotBounds Expand(double ratio = 0.06)
{
    var minX = MinX - spanX * ratio;  // 局部变量累加
    ...
    return new PlotBounds(minX, maxX, minY, maxY);  // 一次性构造
}
```

随后用正则全仓检索 `\.(MinX|MaxX|MinY|MaxY)\s*[-+]?=`，确认除原 `Expand()` 外**没有第二处**对这四个成员赋值，只存在 2 处不涉及该问题的只读引用。

修复后重新构建，得到上面的 `EXITCODE = 0`。整个过程是「一次编译暴露 → 定位唯一病灶 → 一处修复 → 一次重建通过」，共 2 次编译调用，不是反复试错。

---

## 九、唯一一次软件启动及验收结果

**启动方式**：`Invoke-CimMethod -ClassName Win32_Process -MethodName Create`（说明：`Start-Process` 启动的 WPF 进程会随调用方终端会话被回收，故改用此方式让进程脱离存活）

**启动结果：成功**

| 检查项                         | 结果                                                                                                                                                                                                                                                           |
| ------------------------------ | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 进程存活                       | `ALIVE = True`，PID 30872                                                                                                                                                                                                                                      |
| 主窗口标题                     | `科研小宝藏 · 结果图增强版`                                                                                                                                                                                                                                    |
| 崩溃日志                       | `CRASHLOG = False`                                                                                                                                                                                                                                             |
| Windows 事件日志 / WER         | 无该进程的应用错误记录                                                                                                                                                                                                                                         |
| 左侧任务分组文案（阶段三回归） | `PluginCountText` = 「8 个任务 · 11 个算法」                                                                                                                                                                                                                   |
| 插件搜索与选中                 | `PluginSearchBox` 输入「随机森林回归」→ `PluginList` 精确筛出 1 项，文本为「通用回归（3） / 随机森林回归 / 随机森林 · v1.0.0」；`SelectionItemPattern.Select()` 后 `AlgorithmTitle` = 「随机森林回归」，`AlgorithmBadge` = 「回归 · v1.0.0 · scientific-base」 |

**至此停止 UI 自动化操作。** 后续运行流程改为人工验收，原因见 9.1。

### 9.1 未能由自动化完成的验收项（如实记录）

自动化在「选择数据文件」这一步被卡住，具体位置：

- `_dataPathBox` 是 `IsReadOnly = true` 的 `TextBox`，`ValuePattern.SetValue` 无法写入
- 唯一入口是「选择文件…」按钮 → `OpenFileDialog.ShowDialog(this)` 模态对话框
- 通过 `InvokePattern.Invoke()` 调用该按钮**没有弹出对话框**（该按钮的 `InvokePattern` 行为与模块化 UI 的焦点策略冲突）
- 改用 `SetCursorPos` + `mouse_event` 的物理点击也因为窗口被最小化/离屏（控件 `BoundingRectangle` 为负坐标）而落空
- 尝试恢复窗口时，进程已在 UIA 调用间隔内退出（PID 30872 不再存在）

因此**以下项目未由我实测**，交由人工验收，本报告不对其下结论：

1. 选择 `Temp/visual_demo.csv` 后 `DataInfoText` 是否更新为 CSV / 120 行 / 8 列
2. 目标列下拉是否列出 `POR` 等数值列
3. 特征勾选与「运行算法」端到端执行
4. 「图件」Tab 是否出现，且被**优先选中**（而非停在旧「图表」Tab）
5. 子标签数量是否为 4（散点拟合 / 残差 / 特征重要性 / 空间分布）
6. 每张图的标题、脚注、图元是否正常渲染
7. 放大 / 缩小 / 重置视图三个按钮的交互
8. 「保存图片」是否成功落盘且 `Length > 0`
9. 图件渲染失败时是否只坏在图件 Tab 内、指标与日志区不受影响
10. 无 `visualizations` 声明的插件是否完全不出现「图件」Tab

### 9.2 已由冒烟测试覆盖的部分（Python 侧，非 UI）

`python Temp\_smoke.py` 走的是 `runner.py` + 算法脚本，不经过 WPF 界面，因此这一层的证据是完整的：

| 用例                           | 图件数 | 声明                                                        |
| ------------------------------ | ------ | ----------------------------------------------------------- |
| 随机森林回归（`smoke_visual`） | 4      | fit / residual / importance / spatial                       |
| SVR 回归（`smoke_visual_svr`） | 3      | fit / residual / spatial（无 importance，符合条件声明预期） |

产物文件核对（`Temp/smoke_visual/artifacts/`）：`validation_predictions.csv`、`prediction.csv`、`feature_importance.csv`、`model.joblib`、`scaler.joblib`、`preprocessing.json`、`preprocessing.joblib`、`correlation_matrix.csv`、`correlation_report.*`、`correlation_summary.*` 均已生成。

`Temp/visual_demo.csv` 表头：`井号,X,Y,GR,RT,AC,DEN,POR`——包含空间列与数值列，满足 fit / residual / importance / spatial 四张图的映射需求。

**已被静态验证但未在 UI 中走通的接线**：`_validate_plugins.py` 11/11 通过；15 个受影响文件 `get_errors` 零错误。

---

## 十、未完成事项和技术限制

### 10.1 未完成

| 项                           | 说明                                                                                     |
| ---------------------------- | ---------------------------------------------------------------------------------------- |
| UI 端 10 项交互验收          | 见 9.1，自动化受阻，交由人工执行                                                         |
| `builtin.contour` 的真实插值 | 当前只是分箱 + 扩散近似，不具备克里金 / 三角剖分的精度                                   |
| 图件 Tab 的图件级重排 / 隐藏 | 目前顺序即 `result.json` 数组顺序，界面不提供拖拽                                        |
| 图件模板的可视化选择器       | 插件作者目前只能查文档或源码得知可用 `TemplateId`，界面未提供模板清单浏览                |
| 第三方向导式注册入口         | 注册需要在编译期调用 `Register` / `RegisterProvider`，没有运行期从配置读取模板清单的机制 |

### 10.2 技术限制

1. **只支持 CSV / TSV**（UTF-8）。Parquet、Excel、HDF5 不在支持范围；`SupportedExtensions` 是硬约束，会明确拒绝。
2. **数据一次性全量读入 `DataTable`**。百万行级文件会吃内存，图件层没有抽样机制（空间散点图模板自身有 30,000 点上限的抽样，但那发生在旧 `SpatialPlot` 链路，新模板不共享该逻辑）。
3. **PNG 导出宽度下限 600 px**，且按 96 DPI 栅格化，不是矢量输出。
4. **字体固定为 `Microsoft YaHei UI`**，Linux / macOS 端 WPF 不适用，故本机制仅限 Windows。
5. **`options` 完全由模板自行解释**，基座不校验也不补默认值。写错 `options` 的键名不会报错，只会静默回退到模板内置默认——这是可读性上的一处妥协。
6. **缩放上限 200×、下限 0.2×**，钳制在 `PlotBase` 内，子类无法覆盖。极端数据范围下刻度可能压缩到不可读。
7. **不校验 `mapping` 的列类型**。把文本列映射到 `y` 不会报错，只会渲染成「没有可绘制的有限数值」——因为 `VisualizationDataReader` 把全部列读成 `string`，类型判断推迟到 `VisualizationRenderContext.Number` 的逐值解析。

---

## 附：五个明确回答

**问题 1：普通算法是否可直接使用内置模板？**
是。算法侧只需在 `result.json` 里写 `visualizations` 数组，`template` 填 `builtin.*` 之一，`data` 填自己产出的 CSV/TSV 相对路径，`mapping` 把角色对到列名。不写任何 C# 代码、不改任何 XAML。

**问题 2：一个算法能否输出多个图件？**
能。`visualizations` 是数组，元素数量不限。实测随机森林回归一次运行输出 4 张（散点拟合 / 残差 / 特征重要性 / 空间分布），SVR 输出 3 张。

**问题 3：能否新增自定义绘图模板？**
能。两条途径：`VisualizationTemplateRegistry.Register(定义)` 注册单个模板，或 `RegisterProvider(IVisualizationTemplateProvider)` 批量注册。模板 = 元数据 + 一个 `Func<VisualizationRenderContext, FrameworkElement>` 渲染委托；新模板的 `TemplateId` 建议用 `提供方.名称` 前缀避免撞名。重复注册保留先注册者并记警告，不抛异常。

**问题 4：插件能否用自定义 XAML 绘图？**
能。复用既有 `Sdk/IPluginPageProvider.CreateView(IPluginContext)` 返回任意 `FrameworkElement`；`PluginPageLoader` 负责 `Assembly.LoadFrom` 与异常兜底。这条路径产出的是插件操作界面，与结果区图件 Tab 互不干扰。

**问题 5：增加新图件是否需要修改 `MainWindow`？**
不需要。`RenderVisualizationTab` 是一段对所有插件、所有模板完全一致的代码，内部**没有任何按算法 ID 或模板 ID 的分支**。图件数量、种类、列映射全部来自 `result.json`。新增图件 = Python 侧多写一条声明（或在模板层多注册一个模板），C# 界面层零改动。
