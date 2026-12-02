using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using 插件驱动的科研算法集成平台.Infrastructure;

namespace 插件驱动的科研算法集成平台.Models;

/// <summary>功能分组，例如「表格数据分析」。</summary>
public sealed class CapabilityGroup
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int Order { get; set; }
    public string Description { get; set; } = "";
}

/// <summary>
/// 功能（能力）。插件通过 plugin.json 的 capabilities 字段声明自己实现了哪些功能。
/// 一个功能下可以有多个算法插件（例如回归预测下有随机森林、XGBoost、SVR）。
/// </summary>
public sealed class CapabilityDefinition
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public int Order { get; set; }
    public string Description { get; set; } = "";
    /// <summary>目标列类型：numeric / categorical / none / any。</summary>
    public string TargetKind { get; set; } = "any";
    /// <summary>输入类型：table / raster / multi。</summary>
    public string InputKind { get; set; } = "table";
}

public sealed class CapabilityCatalog
{
    public int SchemaVersion { get; set; }
    public List<CapabilityGroup> Groups { get; set; } = new();
    public List<CapabilityDefinition> Capabilities { get; set; } = new();
}

/// <summary>功能节点：功能定义 + 挂在该功能下的算法插件。</summary>
public sealed class CapabilityNode
{
    public required CapabilityDefinition Definition { get; init; }
    public required CapabilityGroup Group { get; init; }
    public List<PluginEntry> Algorithms { get; } = new();

    public string Id => Definition.Id;
    public string Name => string.IsNullOrWhiteSpace(Definition.Name) ? Definition.Id : Definition.Name;
    public string GroupId => Group.Id;
    public string GroupName => string.IsNullOrWhiteSpace(Group.Name) ? Group.Id : Group.Name;
    public int Count => Algorithms.Count;
    public string CountLabel => $"{Name}（{Algorithms.Count}）";
}
