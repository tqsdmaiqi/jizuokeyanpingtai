using System.Text.Json.Nodes;

namespace 插件驱动的科研算法集成平台.Models;

public sealed class SpatialVisualizationConfig
{
    public string? File { get; set; }
    public string XField { get; set; } = "X";
    public string YField { get; set; } = "Y";
    public string? ValueField { get; set; }
    public string? CategoryField { get; set; }
    public string CoordinateReferenceSystem { get; set; } = "未声明（原始 XY 坐标，不推断经纬度）";
    public string GeometryType { get; set; } = "Point";
}

public sealed class PluginManifest
{
    /// <summary>清单格式版本。1 = 仅 category；2 = capability/algorithm 三级管理。</summary>
    public SpatialVisualizationConfig? SpatialVisualization { get; set; }
    public int SchemaVersion { get; set; }
    /// <summary>插件身份（对应 Plugins 下的目录名），全局唯一。</summary>
    public string Id { get; set; } = "";
    /// <summary>算法身份。同一算法的不同实现（不同精度/来源）可复用同一个 algorithmId。</summary>
    public string AlgorithmId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>旧版分类字段。保留兼容，界面优先使用 capabilities。</summary>
    public string Category { get; set; } = "";
    /// <summary>该插件实现的功能 id 列表，引用 Config/capabilities.json。</summary>
    public List<string> Capabilities { get; set; } = new();
    /// <summary>算法方法名，例如「随机森林」「XGBoost」。</summary>
    public string Method { get; set; } = "";
    public string Description { get; set; } = "";
    public string Version { get; set; } = "";
    /// <summary>作者/来源说明，可选。</summary>
    public string? Author { get; set; }
    public string EntryPoint { get; set; } = "";
    public PluginRuntime Runtime { get; set; } = new();
    public PluginPreprocessing Preprocessing { get; set; } = new();
    public List<PluginInput> Inputs { get; set; } = new();
    public List<PluginParameter> Parameters { get; set; } = new();
    public PluginUi Ui { get; set; } = new();
}

public sealed class PluginRuntime
{
    public string EnvironmentId { get; set; } = "";
}

/// <summary>数据预处理声明。界面据此提示，运行前由基座写入 request.json。</summary>
public sealed class PluginPreprocessing
{
    /// <summary>是否必须指定目标列。</summary>
    public bool NeedsTarget { get; set; } = true;
    /// <summary>是否必须指定特征列。</summary>
    public bool NeedsFeatures { get; set; } = true;
    /// <summary>目标列取值类型：numeric / categorical / none。</summary>
    public string TargetKind { get; set; } = "numeric";
    /// <summary>缺失值策略，写进 request.json 供插件参考。</summary>
    public string MissingPolicy { get; set; } = "drop";
    /// <summary>是否要求所有参与字段可转为数值。</summary>
    public bool NumericOnly { get; set; } = true;
}

/// <summary>界面声明。mode=auto 由基座按 plugin.json 自动生成表单；mode=custom 加载插件自带的 WPF 界面。</summary>
public sealed class PluginUi
{
    /// <summary>界面模式：auto（默认，基座自动生成）或 custom（插件自带编译好的 WPF 类库）。</summary>
    public string? Mode { get; set; }
    /// <summary>mode=custom 时，自带界面的程序集路径，相对插件目录，例如 UI/XXX.Plugin.UI.dll。</summary>
    public string? Assembly { get; set; }
    /// <summary>mode=custom 时，实现 IPluginPageProvider 的完整类型名。</summary>
    public string? EntryType { get; set; }
    /// <summary>工作区标题下的说明文字。</summary>
    public string? Hint { get; set; }
    /// <summary>结果区说明文字。</summary>
    public string? ResultHint { get; set; }

    /// <summary>是否为自定义界面模式。</summary>
    public bool IsCustom => string.Equals(Mode?.Trim(), "custom", StringComparison.OrdinalIgnoreCase);
}

public sealed class PluginInput
{
    /// <summary>输入标识，缺省时退回 Name。自定义界面用它认领输入项。</summary>
    public string? Id { get; set; }
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>旧版输入类型（table / file）。留空或新写插件时请直接写 template。</summary>
    public string Type { get; set; } = "table";
    /// <summary>输入模板标识，引用 InputTemplateRegistry 中的模板，例如 builtin.tabular。</summary>
    public string? Template { get; set; }
    /// <summary>是否允许多个文件/目录（当前只做声明与校验提示）。</summary>
    public bool Multiple { get; set; }
    public bool Required { get; set; } = true;
    public string? Description { get; set; }
    public List<string> Formats { get; set; } = new();

    /// <summary>运行期使用的输入键：优先 Id，退回 Name。</summary>
    public string Key => string.IsNullOrWhiteSpace(Id) ? Name : Id!;
}

public sealed class PluginParameter
{
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
    public string Type { get; set; } = "string";
    public JsonNode? Default { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public double? Step { get; set; }
    public string? Unit { get; set; }
    public string? Group { get; set; }
    public string? Description { get; set; }
    public bool Required { get; set; }
    public List<string> Options { get; set; } = new();
    /// <summary>内置控件名（当前支持 slider / path / folder），留空则按 type 渲染。</summary>
    public string? Control { get; set; }
}

public sealed class PluginEntry
{
    public required PluginManifest Manifest { get; init; }
    public required string Directory { get; init; }
    public bool IsValid { get; set; }
    public string Error { get; set; } = "";
    /// <summary>清单里声明但 capabilities.json 中不存在的功能 id。</summary>
    public List<string> UnknownCapabilities { get; } = new();

    public string Id => Manifest.Id;
    public string AlgorithmId => string.IsNullOrWhiteSpace(Manifest.AlgorithmId) ? Manifest.Id : Manifest.AlgorithmId;
    public string Name => string.IsNullOrWhiteSpace(Manifest.Name) ? System.IO.Path.GetFileName(Directory) : Manifest.Name;
    public string Category => string.IsNullOrWhiteSpace(Manifest.Category) ? "未分类" : Manifest.Category;
    /// <summary>算法方法名，缺省回落到分类，再回落到 id。</summary>
    public string Method => string.IsNullOrWhiteSpace(Manifest.Method) ? Category : Manifest.Method;
    public string Description => Manifest.Description;
    public string Version => Manifest.Version;
    public string Meta => string.IsNullOrWhiteSpace(Manifest.Method)
        ? $"{Category} · v{Version}"
        : $"{Manifest.Method} · v{Version}";
    public bool HasError => !string.IsNullOrWhiteSpace(Error);
    public bool CanRun => IsValid;
    /// <summary>该插件可用的功能 id（已剔除未在能力清单中登记的部分）。</summary>
    public IReadOnlyList<string> Capabilities => Manifest.Capabilities;
}

/// <summary>
/// 左侧导航条目：算法插件 + 它所属的功能分组标题（用于列表分组显示「功能名（数量）」）。
/// 只做展示包装，不持有额外状态，避免和 PluginEntry 出现两份真相。
/// </summary>
public sealed class PluginNavItem
{
    public required PluginEntry Plugin { get; init; }
    /// <summary>分组标题，形如「表格数据分析 / 回归预测（2）」。</summary>
    public required string GroupHeader { get; init; }
    /// <summary>插件所属的功能 id（用于搜索与调试）。</summary>
    public string CapabilityId { get; init; } = "";

    public string Id => Plugin.Id;
    public string Name => Plugin.Name;
    public string Readiness => Plugin.IsValid ? "正常就绪"
        : Plugin.Error.Contains("环境") || Plugin.Error.Contains("Python") ? "环境异常（查看提示）" : "插件异常（查看提示）";
    public string Meta => $"{Plugin.Meta} · {Readiness}";
    public string Error => Plugin.Error;
    public bool HasError => Plugin.HasError;
}

