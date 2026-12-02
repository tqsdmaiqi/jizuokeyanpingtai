# WPF 空间可视化、结果 Tab、侧栏与解释器更新

日期：2026-12-01

## 现有实现与修改范围

现有实现具备通用 ResultItem 渲染器（指标、表格、图片、图表、模型、文件、日志）、Run ID、项目运行历史以及 EnvironmentService。原先没有结果 TabControl、空间散点控件、GridSplitter 或侧栏布局持久化。本次复用 BuildResultItem 等现有渲染方法、运行服务和环境服务，移除被 Tab 渲染替代的旧分组方法，没有重写插件管理器或改动算法数学逻辑，没有新增 NuGet 依赖、在线地图、服务器或账号系统。Legacy 未修改。

## 空间可视化配置

在 plugin.json 顶层可增加以下可选字段（字段名替换为真实输出列名）：

```json
{
  "spatialVisualization": {
    "file": "predictions.csv",
    "xField": "Easting",
    "yField": "Northing",
    "valueField": "prediction",
    "categoryField": "class",
    "coordinateReferenceSystem": "EPSG:32650",
    "geometryType": "Point"
  }
}
```

- 第一版支持 UTF-8 CSV/TSV，包含引号和带分隔符的单元格，由 .NET 自带 TextFieldParser 读取；几何类型为 Point。
- file 可选，指定时按文件名匹配该配置。不指定时对发现的表格结果应用声明。无声明的文件仅自动匹配 X、Y 列（大小写不敏感），可自动匹配 prediction/predicted/预测值；其他命名请显式声明。
- categoryField 有值时优先使用分类颜色，否则使用 valueField 连续色带；两个字段均未设置时显示普通蓝色 XY 散点。配置示例中的 CRS 仅演示格式，不会为现有数据赋予此坐标系。
- 未声明 CRS 时明确显示“未声明（原始 XY 坐标，不推断经纬度）”。不做坐标转换，不根据数值推断经纬度。
- 空间配置在新运行 request.json 中保存快照；派生的 spatial-visualization.json 记录每个结果文件的字段映射、CRS、原始行数、有效/无效坐标数和绘图点数。旧运行无快照时才回退到对应插件声明。
- X、Y 使用同一缩放因子，Y 向上；支持悬停坐标/值/类别、滚轮围绕指针缩放、左键拖动平移、重置、连续值图例及分类色块图例。
- 支持 PNG 导出，导出内容包含 CRS、数据说明和图例，并写出同名 .crs.txt 附件。
- 坐标必须能解析为有限数；跳过无效点并明确报告数量，完全无效时不生成空间 Tab。没有 XY 的普通数据也不显示空间 Tab。
- 最多绘制 30,000 点，超过时采用固定随机种子的蓄水池抽样；抽样只影响绘图。完整 CSV/TSV 文件保持原样，完整 DataTable 配合虚拟化 DataGrid 展示全部记录。完整数据表仍需要相应内存。

## 结果 Tab

结果概览始终保留，其余按实际数据出现：评价指标、空间可视化、结构化结果数据、完整文件数据表、图表、输出文件、模型与文件、插件日志、运行日志。多个 CSV 在数据表和空间 Tab 内可分别切换产物。旧插件只输出 artifacts 的 CSV 和位图也能被识别。每个结果 Tab 拥有独立内容及滚动区域；无内容时隐藏。保留完整运行日志文件、导出 ZIP 和打开运行目录功能。

## 侧栏与解释器

- 蓝色导航默认 76px，折叠为 52px 图标模式，保留原导航操作；☰ 切换主导航，⇔ 折叠/恢复算法列表。点击算法导航会自动恢复已折叠的算法列表并定位搜索框。
- 算法列表默认 270px，GridSplitter 拖动范围 210–380px；一键折叠后主工作区扩展，恢复时使用之前宽度。宽度和两种折叠状态保存在 Config/workspace-layout.json，重启加载。
- 侧栏操作只修改布局，不切换算法、不重建参数、不访问 Python 运行句柄。
- 顶栏增加“选择解释器”：为当前插件声明的 environmentId 选择本地 python.exe，先运行 --version 验证，超时或非 Python 返回不保存；验证成功后通过已有 EnvironmentService 写入 Config/python-environments.json，刷新版本缓存与插件状态。同 environmentId 的插件共享该选择，其他环境不受影响。
- 正在运行任务时不允许切换解释器；不会尝试迁移或终止运行中的 Python。该功能不自动安装依赖，所选环境仍需具备插件所需包。

## 构建与运行验证

最终根目录 dotnet build 成功：0 警告、0 错误。首次构建遇到上次验收遗留的本程序进程占用 exe，关闭该验收进程后构建成功。

通过独立 WPF 验证程序实际创建并显示 MainWindow、SpatialPlot，执行事件和布局检查，使用 WPF RenderTargetBitmap 保存真实窗口渲染图，并目视检查正常尺寸及最小尺寸的蓝白布局、结果区域和底部固定栏。后续测试使用 SCIPLATFORM_HOME 隔离到 Temp/UiVerification/Sandbox，避免污染用户环境配置。

共 19 项检查通过，完整输出见 [checks.txt](ui-visualization-assets/checks.txt)：

1. 有效/无效 XY 数量与完整数据行数。
2. 无 XY 不推断空间数据。
3. 35,000 条记录保留完整表格，绘图抽样 30,000 点。
4. 分类颜色识别两种有效类别。
5. 非正方形视口中，X 与 Y 相同坐标距离具有相同像素长度。
6. 平移变换保持形状并准确移动两个轴。
7. 实际 WPF MouseWheel 路由事件触发缩放。
8. XY CSV 生成空间 Tab。
9. 结果 Tab 可独立切换。
10. 算法侧栏折叠释放宽度。
11. 恢复侧栏保留调整后的 330px 宽度。
12. 主导航进入图标模式。
13. 新建窗口从文件恢复侧栏宽度。
14. 切换到无 XY 输出后隐藏空间 Tab。
15. 全无效坐标给出明确提示，且无空白空间 Tab。
16. 解释器选择在环境服务重新加载后保留（隔离测试配置）。
17. 侧栏操作期间，并行 Python 测试进程继续存活。
18. 并行 Python 测试进程正常结束。
19. 单独启动的新进程恢复侧栏宽度与折叠状态。

验证入口：Temp/UiVerification/UiVerification.csproj。运行命令：

```powershell
dotnet run --project Temp/UiVerification/UiVerification.csproj --no-restore
dotnet run --project Temp/UiVerification/UiVerification.csproj --no-build -- --verify-restart
```

验证工程曾因网络不可用出现 NuGet 审计 NU1900 提示；主工程最终构建无警告。测试实际验证了缩放路由事件、平移变换、侧栏尺寸变化和拖动完成处理，未使用桌面鼠标执行物理拖拽、悬停或原生保存/解释器文件对话框端到端操作；这些交互仍建议人工体验。未重新训练真实科研模型，使用的是隔离 CSV 和短时 Python 进程。

## 运行截图

- [正常窗口与空间 Tab](ui-visualization-assets/workspace-spatial.png)
- [最小窗口尺寸与滚动区域](ui-visualization-assets/workspace-minimum.png)
- [等比例散点测试](ui-visualization-assets/scatter.png)


## 追加修复：真实算法只有数值、看不到图（2026-12-01）

用户反馈后检查 run_013 的真实输出，旧 prediction.csv 只有 x 和砂厚，没有 Y，也没有图片产物。此前只验证测试 CSV 能绘图，没有覆盖真实插件的出图链路。此前验收启动还使用了隐藏窗口方式，不能作为用户已经看到界面的依据。

本次补齐：

- 为现有 prediction.csv 自动生成普通预测曲线，横轴明确为文件记录序号，不伪装为空间坐标。旧历史结果无需重跑即可看此图。
- 公共回归输出保留源表中确有的 X/Y，新增 validation_predictions.csv 保存原有验证切分的 observed/predicted；训练、缩放、预测、指标公式不改。
- 新运行显示验证集实测—预测散点图、预测曲线；真实输出具有有效 XY 时提供空间 Tab，并对 prediction.csv 自动使用非坐标预测列作颜色映射。
- 新增普通图表 PNG 导出；使用独立绘图副本导出，避免当前滚动区域裁切图像。
- 显示结果后自动选中图表并滚动到结果区域，顶栏新增“最近结果”入口。
- 窗口标题标记“结果图增强版”，提供根目录“启动图形增强版.cmd”，显式启动正常可见窗口并打开最近历史图表。旧进程不被强制终止，避免影响可能正在执行的任务。

真实输入验证：复制 run_013 请求到 Temp/RealOutputVerification，使用原解释器和 BRT 插件重新运行；50 行预测成功，保留真实 x/y，产生 12 行验证实测/预测。MAE、RMSE、R² 与原 run_013 完全一致。旧运行与原始输入文件未改动。

5 项新增检查通过：真实 BRT 输出生成空间 Tab；生成预测曲线和验证散点两张图；PNG 成功导出；旧两列历史结果生成普通图；缺少 Y 的历史结果继续隐藏空间 Tab。

最终构建命令（避免覆盖正在运行的旧程序）：

```powershell
dotnet build "插件驱动的科研算法集成平台/插件驱动的科研算法集成平台.csproj" -o Temp/VisibleBuild
```

结果：0 警告、0 错误。已使用正常窗口方式启动 Temp/VisibleBuild 下的 exe，并传入 --show-latest-result。窗口实际渲染及真实数据图片见：

- [真实结果窗口](ui-visualization-assets/real-result-window.png)
- [真实预测曲线](ui-visualization-assets/real-prediction.png)
- [真实验证集实测—预测](ui-visualization-assets/real-validation.png)
- [真实结果检查记录](ui-visualization-assets/real-checks.txt)


## 修复 Visual Studio 生成文件占用（2026-12-01）

截图中的 MSB3026 是默认 Debug exe 被进程占用导致的生成失败，不是 App.xaml 颜色或转换器错误。确认占用者为此前隐藏启动的验收进程 4136，核对进程路径和启动时间后结束该遗留进程。保留用户可见的独立输出窗口。随后在根目录执行标准 dotnet build，并将“启动图形增强版.cmd”改回默认 bin/Debug/net10.0-windows 路径，使 Visual Studio F5 与启动脚本使用同一份构建产物。本次验证后不再启动默认 Debug exe，避免再次妨碍用户 F5 构建。
