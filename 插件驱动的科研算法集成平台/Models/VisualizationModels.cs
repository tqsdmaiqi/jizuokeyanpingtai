using System.Collections.Generic;
using System.Data;
using System.Windows;
using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Services;

namespace 插件驱动的科研算法集成平台.Models;

/// <summary>
/// 一条图件描述（result.json 的 visualizations 数组元素）。
///
/// 设计取舍：
/// - 这份描述只说明「用哪个模板、读哪个数据文件、列怎么对到坐标轴」，
///   不含任何绘图代码，因此普通算法不改 C# 也能出图；
/// - 模板本身由 VisualizationTemplateRegistry 提供，插件只写 template 标识；
/// - data 一律是相对本次运行 artifacts 目录的路径，基座会做越界校验。
/// </summary>
public sealed class VisualizationSpec
{
    /// <summary>图件标识，同一次运行内建议唯一。</summary>
    public string Id { get; set; } = "";

    /// <summary>图件标题，显示在「图件」Tab 的子标签上。</summary>
    public string Title { get; set; } = "";

    /// <summary>绘图模板 ID，例如 builtin.scatter-fit。</summary>
    public string Template { get; set; } = "";

    /// <summary>数据文件路径（相对本次运行的 artifacts 目录，或运行目录内的绝对路径）。</summary>
    public string Data { get; set; } = "";

    /// <summary>数据角色 → 列名，例如 { "x": "observed", "y": "predicted" }。</summary>
    public Dictionary<string, string> Mapping { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>模板自定义选项（纯声明，由模板渲染器自行解释）。</summary>
    public JsonObject? Options { get; set; }

    /// <summary>一行数据来源说明，显示在图件下方，便于追溯。</summary>
    public string? Note { get; set; }

    /// <summary>显示名：没写标题时退回模板 ID，避免出现空白子标签。</summary>
    public string DisplayTitle => string.IsNullOrWhiteSpace(Title)
        ? (string.IsNullOrWhiteSpace(Template) ? "图件" : Template)
        : Title;
}

/// <summary>
/// 绘图模板定义。模板 = 元数据 + 一个渲染器委托。
/// 第三方只要实现 IVisualizationTemplateProvider 并注册，就能新增模板，
/// 不需要修改 MainWindow 或结果区任何代码。
/// </summary>
public sealed class VisualizationDefinition
{
    /// <summary>模板唯一标识，形如 builtin.scatter-fit。第三方建议用 提供方.名称。</summary>
    public required string TemplateId { get; init; }

    /// <summary>显示名，例如「散点与拟合线」。</summary>
    public required string Name { get; init; }

    /// <summary>模板版本，供算法声明自己依赖的口径。</summary>
    public string Version { get; init; } = "1.0.0";

    /// <summary>一句话说明这个模板读什么、画什么。</summary>
    public string Description { get; init; } = "";

    /// <summary>分类，用于图件分组与文档说明：拟合诊断 / 趋势 / 对比 / 空间 / 场。</summary>
    public string Category { get; init; } = "通用";

    /// <summary>需要的数据角色，例如 ["x","y"] 或 ["label","value"]。</summary>
    public IReadOnlyList<string> RequiredRoles { get; init; } = Array.Empty<string>();

    /// <summary>支持的数据文件扩展名（含点号，小写）。</summary>
    public IReadOnlyList<string> SupportedExtensions { get; init; } = new[] { ".csv", ".tsv" };

    /// <summary>模板的自定义配置说明（纯声明，界面与文档使用）。</summary>
    public JsonObject ConfigurationSchema { get; init; } = new();

    /// <summary>模板提供方，内置模板固定为 builtin。</summary>
    public string TemplateProvider { get; init; } = VisualizationTemplateRegistry.BuiltinProviderId;

    /// <summary>渲染器：给一份表格 + 映射，返回一个可显示、可导出 PNG 的控件。</summary>
    public Func<VisualizationRenderContext, FrameworkElement>? Renderer { get; init; }
}

/// <summary>
/// 第三方绘图模板扩展点。实现本接口并注册到 VisualizationTemplateRegistry 即可新增模板。
/// </summary>
public interface IVisualizationTemplateProvider
{
    /// <summary>提供方标识，例如 builtin 或你自己的组织名。</summary>
    string ProviderId { get; }

    /// <summary>返回该提供方声明的全部模板。</summary>
    IReadOnlyList<VisualizationDefinition> GetTemplates();
}

/// <summary>
/// 渲染一次图件所需的上下文：描述、已读入的表格、已校验的数据文件路径。
/// 渲染器只允许读表格，不允许写文件或改运行目录。
/// </summary>
public sealed class VisualizationRenderContext
{
    public required VisualizationSpec Spec { get; init; }
    public required DataTable Table { get; init; }
    public required string DataPath { get; init; }

    /// <summary>按角色取列序号；有点列名优先，其次按候选列名兜底，都没有返回 -1。</summary>
    public int Index(string role, params string[] fallbacks)
    {
        if (Spec.Mapping.TryGetValue(role, out var mapped) && !string.IsNullOrWhiteSpace(mapped))
        {
            var index = IndexOf(mapped);
            if (index >= 0) return index;
            throw new InvalidOperationException($"数据文件中不存在角色 {role} 映射的列「{mapped}」。");
        }
        foreach (var fallback in fallbacks)
        {
            var index = IndexOf(fallback);
            if (index >= 0) return index;
        }
        return -1;
    }

    /// <summary>大小写不敏感的列名查找。</summary>
    public int IndexOf(string name)
    {
        for (var i = 0; i < Table.Columns.Count; i++)
            if (Table.Columns[i].ColumnName.Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>把单元格读成有限数值；空串 / NA / 无穷返回 null。</summary>
    public static double? Number(DataRow row, int index)
    {
        if (index < 0 || index >= row.Table.Columns.Count) return null;
        var text = row[index]?.ToString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        return double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : null;
    }

    /// <summary>取选项里的字符串，缺省时用 fallback。</summary>
    public string Option(string name, string fallback = "")
    {
        var node = Spec.Options?[name];
        if (node is null) return fallback;
        try { return node.GetValue<string>(); }
        catch { return node.ToString(); }
    }

    /// <summary>取选项里的布尔值。</summary>
    public bool OptionBool(string name, bool fallback = false)
    {
        var node = Spec.Options?[name];
        if (node is null) return fallback;
        try { return node.GetValue<bool>(); } catch { return fallback; }
    }

    /// <summary>取选项里的整数。</summary>
    public int OptionInt(string name, int fallback)
    {
        var node = Spec.Options?[name];
        if (node is null) return fallback;
        try { return node.GetValue<int>(); } catch { return fallback; }
    }
}
