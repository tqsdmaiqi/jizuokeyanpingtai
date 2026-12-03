using System.Data;
using System.IO;
using System.Windows;
using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Controls.Visualization;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>
/// 绘图模板注册中心。
///
/// 与 InputTemplateRegistry 并列独立（不混写）：前者管「输入怎么读进来」，
/// 这里管「结果怎么画出来」。两者共用同一套约定——ID 冒号分层、
/// 提供方 registerProvider 扩展、重复注册保留先注册者并记警告而不抛异常。
///
/// 核心约定：
/// - 插件只在 result.json 里声明 visualizations，写清 template / data / mapping；
/// - 模板负责把「一次运行产出的某个数据文件」画成图；
/// - 新增图件不需要改 MainWindow，也不需要改本类，只需注册新模板定义。
/// </summary>
public sealed class VisualizationTemplateRegistry
{
    public const string BuiltinProviderId = "builtin";

    private readonly Dictionary<string, VisualizationDefinition> _definitions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>注册过程中的非致命问题（重复 ID、提供方异常等），供「图件」Tab 与日志提示。</summary>
    public List<string> Warnings { get; } = [];

    public VisualizationTemplateRegistry()
    {
        RegisterProvider(new BuiltinVisualizationProvider());
    }

    /// <summary>全部已注册模板，按 TemplateId 排序，便于文档与界面稳定显示。</summary>
    public IReadOnlyList<VisualizationDefinition> All =>
        _definitions.Values.OrderBy(d => d.TemplateId, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>按 ID 取模板；大小写不敏感，未注册返回 null。</summary>
    public VisualizationDefinition? Get(string? templateId)
        => string.IsNullOrWhiteSpace(templateId) ? null : _definitions.GetValueOrDefault(templateId);

    public bool Exists(string? templateId) => Get(templateId) is not null;

    /// <summary>注册单个模板；重复时不覆盖先注册者，只记一条警告。</summary>
    public void Register(VisualizationDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.TemplateId))
        {
            Warnings.Add("忽略了一个没有 templateId 的绘图模板定义。");
            return;
        }
        if (_definitions.ContainsKey(definition.TemplateId))
        {
            Warnings.Add($"绘图模板「{definition.TemplateId}」已存在，忽略来自 {definition.TemplateProvider} 的重复注册。");
            return;
        }
        _definitions[definition.TemplateId] = definition;
    }

    /// <summary>注册一个提供方的全部模板。提供方内部异常只记录，不向调用方抛。</summary>
    public void RegisterProvider(IVisualizationTemplateProvider provider)
    {
        try
        {
            foreach (var definition in provider.GetTemplates()) Register(definition);
        }
        catch (Exception ex)
        {
            Warnings.Add($"绘图模板提供方「{provider.ProviderId}」加载失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 把一条图件描述渲染成控件。
    /// 任何环节失败都转换成 Error 文本返回，绝不抛异常——图件坏了不能连累结果区。
    /// </summary>
    public (FrameworkElement? View, string? Error) Render(VisualizationSpec spec, string artifactsDirectory)
    {
        var definition = Get(spec.Template);
        if (definition is null)
            return (null, $"未注册绘图模板「{spec.Template}」。可用模板：{string.Join("、", All.Select(d => d.TemplateId))}");

        if (definition.Renderer is null)
            return (null, $"绘图模板「{definition.TemplateId}」没有提供渲染器。");

        if (string.IsNullOrWhiteSpace(spec.Data))
            return (null, "图件描述缺少 data（数据文件路径）。");

        var extension = Path.GetExtension(spec.Data);
        if (definition.SupportedExtensions.Count > 0 &&
            !definition.SupportedExtensions.Any(e => e.Equals(extension, StringComparison.OrdinalIgnoreCase)))
        {
            return (null, $"绘图模板「{definition.TemplateId}」不支持 {extension} 文件，只支持 {string.Join("、", definition.SupportedExtensions)}。");
        }

        if (!TryResolveDataPath(spec.Data, artifactsDirectory, out var fullPath, out var pathError))
            return (null, pathError);

        DataTable table;
        try
        {
            table = VisualizationDataReader.Read(fullPath);
        }
        catch (Exception ex)
        {
            return (null, $"读取图件数据失败：{ex.Message}");
        }

        if (table.Rows.Count == 0)
            return (null, $"图件数据「{Path.GetFileName(fullPath)}」只有表头，没有数据行。");

        // 角色校验：先确认 mapping 指向的列都在，再交给模板，避免模板里到处报错。
        foreach (var role in definition.RequiredRoles)
        {
            if (!spec.Mapping.TryGetValue(role, out var column) || string.IsNullOrWhiteSpace(column)) continue;
            if (!table.Columns.Contains(column))
                return (null, $"图件「{spec.DisplayTitle}」的 {role} 映射列「{column}」在 {Path.GetFileName(fullPath)} 中不存在。可用列：{string.Join("、", table.Columns.Cast<DataColumn>().Select(c => c.ColumnName))}");
        }

        try
        {
            var context = new VisualizationRenderContext
            {
                Spec = spec,
                Table = table,
                DataPath = fullPath
            };
            var view = definition.Renderer(context);
            return view is null ? (null, $"绘图模板「{definition.TemplateId}」返回了空控件。") : (view, null);
        }
        catch (Exception ex)
        {
            return (null, $"绘图模板「{definition.TemplateId}」渲染失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 解析图件数据路径：相对路径按 artifacts 目录拼接，最终必须落在该目录内。
    /// 越界（../ 逃逸）直接拒绝，和 Python 侧 _normalize_results 的口径一致。
    /// </summary>
    public static bool TryResolveDataPath(string data, string artifactsDirectory, out string fullPath, out string error)
    {
        fullPath = "";
        error = "";
        if (string.IsNullOrWhiteSpace(artifactsDirectory))
        {
            error = "缺少本次运行的产物目录，无法定位图件数据。";
            return false;
        }

        try
        {
            var root = Path.GetFullPath(artifactsDirectory);
            var candidate = Path.IsPathRooted(data) ? data : Path.Combine(root, data);
            var resolved = Path.GetFullPath(candidate);
            var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            if (!resolved.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(resolved, root, StringComparison.OrdinalIgnoreCase))
            {
                error = $"图件数据路径「{data}」超出本次运行的产物目录，已拒绝加载。";
                return false;
            }
            if (!File.Exists(resolved))
            {
                error = $"图件数据文件不存在：{data}";
                return false;
            }
            fullPath = resolved;
            return true;
        }
        catch (Exception ex)
        {
            error = $"图件数据路径「{data}」无效：{ex.Message}";
            return false;
        }
    }

    /// <summary>内置模板提供方：7 种通用科研图件。</summary>
    private sealed class BuiltinVisualizationProvider : IVisualizationTemplateProvider
    {
        public string ProviderId => BuiltinProviderId;

        public IReadOnlyList<VisualizationDefinition> GetTemplates() =>
        [
            new VisualizationDefinition
            {
                TemplateId = "builtin.scatter-fit",
                Name = "散点与拟合线",
                Category = "拟合诊断",
                Description = "两列数值画散点，附 1:1 理想线与最小二乘趋势线，用于实测—预测对比。",
                RequiredRoles = ["x", "y"],
                ConfigurationSchema = new JsonObject
                {
                    ["showFit"] = "是否画最小二乘趋势线，默认 true",
                    ["showIdentity"] = "是否画 1:1 对角线，默认 true"
                },
                Renderer = context => new ScatterFitPlot(
                    context.Table,
                    RequireRole(context, "x", "observed", "actual", "实测"),
                    RequireRole(context, "y", "predicted", "prediction", "预测"),
                    context.OptionBool("showFit", true),
                    context.OptionBool("showIdentity", true))
                {
                    Title = context.Spec.DisplayTitle,
                    Note = context.Spec.Note ?? ""
                }
            },
            new VisualizationDefinition
            {
                TemplateId = "builtin.line",
                Name = "折线趋势",
                Category = "趋势",
                Description = "按 X 升序连线的趋势图，适合随深度、时间或序号变化的结果。",
                RequiredRoles = ["x", "y"],
                ConfigurationSchema = new JsonObject
                {
                    ["showPoints"] = "点数不超过 400 时是否同时画点，默认 true"
                },
                Renderer = context => new LinePlot(
                    context.Table,
                    RequireRole(context, "x"),
                    RequireRole(context, "y"))
                {
                    Title = context.Spec.DisplayTitle,
                    Note = context.Spec.Note ?? ""
                }
            },
            new VisualizationDefinition
            {
                TemplateId = "builtin.bar",
                Name = "柱状对比",
                Category = "对比",
                Description = "类目列 + 数值列画柱状图，类目多于 12 个自动转横向。",
                RequiredRoles = ["label", "value"],
                Renderer = context => new BarPlot(
                    context.Table,
                    RequireRole(context, "label"),
                    RequireRole(context, "value"))
                {
                    Title = context.Spec.DisplayTitle,
                    Note = context.Spec.Note ?? ""
                }
            },
            new VisualizationDefinition
            {
                TemplateId = "builtin.residual",
                Name = "残差图",
                Category = "拟合诊断",
                Description = "由实测值与预测值自动算残差并画散点，附 0 基线与残差均值线。",
                RequiredRoles = ["observed", "predicted"],
                ConfigurationSchema = new JsonObject
                {
                    ["x"] = "横轴用哪一列，缺省用 predicted"
                },
                Renderer = context =>
                {
                    var predicted = RequireRole(context, "predicted", "prediction", "预测");
                    var observed = RequireRole(context, "observed", "actual", "实测");
                    var x = context.IndexOf("x") is var mapped and >= 0 ? mapped : predicted;
                    return new ResidualPlot(context.Table, x, observed, predicted)
                    {
                        Title = context.Spec.DisplayTitle,
                        Note = context.Spec.Note ?? ""
                    };
                }
            },
            new VisualizationDefinition
            {
                TemplateId = "builtin.feature-importance",
                Name = "特征重要性",
                Category = "对比",
                Description = "特征名 + 重要性画降序横向条形图，条末标注占比。",
                RequiredRoles = ["label", "value"],
                ConfigurationSchema = new JsonObject
                {
                    ["top"] = "只显示前 N 个特征，默认 15"
                },
                Renderer = context => new FeatureImportancePlot(
                    context.Table,
                    RequireRole(context, "label", "feature", "特征"),
                    RequireRole(context, "value", "importance", "重要性"),
                    context.OptionInt("top", 15))
                {
                    Title = context.Spec.DisplayTitle,
                    Note = context.Spec.Note ?? ""
                }
            },
            new VisualizationDefinition
            {
                TemplateId = "builtin.spatial-map",
                Name = "空间散点图",
                Category = "空间",
                Description = "按 X/Y 等比例绘制点位，可用 value 值域着色或按 category 分类着色。",
                RequiredRoles = ["x", "y"],
                ConfigurationSchema = new JsonObject
                {
                    ["value"] = "值域着色列，可选",
                    ["category"] = "分类着色列，可选"
                },
                Renderer = context => new SpatialMapPlot(
                    context.Table,
                    RequireRole(context, "x"),
                    RequireRole(context, "y"),
                    context.Index("value"),
                    context.Index("category"))
                {
                    Title = context.Spec.DisplayTitle,
                    Note = context.Spec.Note ?? ""
                }
            },
            new VisualizationDefinition
            {
                TemplateId = "builtin.contour",
                Name = "等值线（近似）",
                Category = "场",
                Description = "X/Y/值 散点分箱平滑后画分层设色与等值线，仅用于观察趋势形态。",
                RequiredRoles = ["x", "y", "value"],
                ConfigurationSchema = new JsonObject
                {
                    ["levels"] = "等值线级数，默认 8，范围 3–12"
                },
                Renderer = context => new ContourPlot(
                    context.Table,
                    RequireRole(context, "x"),
                    RequireRole(context, "y"),
                    RequireRole(context, "value"),
                    context.OptionInt("levels", 8))
                {
                    Title = context.Spec.DisplayTitle,
                    Note = string.IsNullOrWhiteSpace(context.Spec.Note)
                        ? "分箱扩散近似，不是三角剖分或克里金插值，不可用于正式等值线成图。"
                        : context.Spec.Note
                }
            }
        ];

        /// <summary>取角色列序号：mapping 优先，其次候选列名；都没有就抛错，由注册表转成界面提示。</summary>
        private static int RequireRole(VisualizationRenderContext context, string role, params string[] fallbacks)
        {
            var index = context.Index(role, fallbacks);
            if (index >= 0) return index;
            var columns = string.Join("、", context.Table.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
            throw new InvalidOperationException(
                $"缺少 {role} 角色对应的列。请在 visualizations.mapping 里指定 {role}，可选列：{columns}");
        }
    }
}
