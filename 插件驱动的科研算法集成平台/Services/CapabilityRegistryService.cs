using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Infrastructure;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>
/// 功能（能力）注册表：读取 Config/capabilities.json，把插件挂到对应功能下。
/// 职责边界：只做「功能定义」与「功能 → 算法」的挂载，不扫描插件目录（由 PluginManagerService 负责），
/// 也不负责界面绘制。
/// </summary>
public sealed class CapabilityRegistryService
{
    private readonly List<CapabilityGroup> _groups = new();
    private readonly List<CapabilityDefinition> _capabilities = new();
    private readonly Dictionary<string, CapabilityDefinition> _byId = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<CapabilityGroup> Groups => _groups;
    public IReadOnlyList<CapabilityDefinition> Capabilities => _capabilities;
    public string ConfigPath => AppPaths.CapabilitiesFile;
    public string? LastError { get; private set; }
    /// <summary>功能清单本身的问题（缺失文件、格式错误等）。</summary>
    public List<string> Warnings { get; } = new();

    public CapabilityDefinition? Get(string? capabilityId)
    {
        if (string.IsNullOrWhiteSpace(capabilityId)) return null;
        return _byId.TryGetValue(capabilityId, out var def) ? def : null;
    }

    public CapabilityGroup? GetGroup(string? groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return null;
        return _groups.FirstOrDefault(x => string.Equals(x.Id, groupId, StringComparison.OrdinalIgnoreCase));
    }

    public void Reload()
    {
        _groups.Clear();
        _capabilities.Clear();
        _byId.Clear();
        Warnings.Clear();
        LastError = null;

        if (!File.Exists(AppPaths.CapabilitiesFile))
        {
            LastError = $"缺少功能清单：{AppPaths.CapabilitiesFile}";
            Warnings.Add(LastError);
            return;
        }

        try
        {
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            };
            var catalog = JsonSerializer.Deserialize<CapabilityCatalog>(
                File.ReadAllText(AppPaths.CapabilitiesFile), options);
            if (catalog is null)
            {
                LastError = "capabilities.json 内容为空。";
                Warnings.Add(LastError);
                return;
            }

            foreach (var group in catalog.Groups ?? new List<CapabilityGroup>())
            {
                if (string.IsNullOrWhiteSpace(group.Id))
                {
                    Warnings.Add("capabilities.json：存在缺少 id 的功能分组，已跳过。");
                    continue;
                }
                if (_groups.Any(x => string.Equals(x.Id, group.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    Warnings.Add($"capabilities.json：功能分组 id 重复（{group.Id}），已忽略后者。");
                    continue;
                }
                _groups.Add(group);
            }

            foreach (var capability in catalog.Capabilities ?? new List<CapabilityDefinition>())
            {
                if (string.IsNullOrWhiteSpace(capability.Id))
                {
                    Warnings.Add("capabilities.json：存在缺少 id 的功能，已跳过。");
                    continue;
                }
                if (_byId.ContainsKey(capability.Id))
                {
                    Warnings.Add($"capabilities.json：功能 id 重复（{capability.Id}），已忽略后者。");
                    continue;
                }
                if (GetGroup(capability.Group) is null)
                {
                    // 未登记的分组自动建一个，避免功能被吞掉。
                    var fallback = new CapabilityGroup
                    {
                        Id = string.IsNullOrWhiteSpace(capability.Group) ? "other" : capability.Group,
                        Name = string.IsNullOrWhiteSpace(capability.Group) ? "其他功能" : capability.Group,
                        Order = 99
                    };
                    _groups.Add(fallback);
                    Warnings.Add($"capabilities.json：功能 {capability.Id} 的分组 {capability.Group} 未登记，已自动创建。");
                }
                capability.InputKind = string.IsNullOrWhiteSpace(capability.InputKind) ? "table" : capability.InputKind;
                capability.TargetKind = string.IsNullOrWhiteSpace(capability.TargetKind) ? "any" : capability.TargetKind;
                _capabilities.Add(capability);
                _byId[capability.Id] = capability;
            }

            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = $"读取功能清单失败：{ex.Message}";
            Warnings.Add(LastError);
        }
    }

    /// <summary>
    /// 校验插件声明的功能 id，并把未登记的 id 记录到 <see cref="PluginEntry.UnknownCapabilities"/>。
    /// 未登记不会让插件失效，只是不会出现在功能导航里（避免已经能跑的算法突然不可用）。
    /// </summary>
    public void ValidatePluginCapabilities(PluginEntry entry)
    {
        entry.UnknownCapabilities.Clear();
        foreach (var capabilityId in entry.Manifest.Capabilities)
        {
            if (Get(capabilityId) is null) entry.UnknownCapabilities.Add(capabilityId);
        }
    }

    /// <summary>
    /// 把插件按功能分组挂载。返回按分组顺序、功能顺序排好的功能节点列表。
    /// 没有声明任何功能的插件归入「未分类插件」虚拟功能，保证界面里能看到它。
    /// </summary>
    public IReadOnlyList<CapabilityNode> BuildNodes(IReadOnlyList<PluginEntry> plugins)
    {
        var nodes = new List<CapabilityNode>();
        var byId = new Dictionary<string, CapabilityNode>(StringComparer.OrdinalIgnoreCase);

        foreach (var capability in _capabilities)
        {
            var group = GetGroup(capability.Group) ?? new CapabilityGroup { Id = "other", Name = "其他功能", Order = 99 };
            var node = new CapabilityNode { Definition = capability, Group = group };
            nodes.Add(node);
            byId[capability.Id] = node;
        }

        CapabilityNode? unclassified = null;
        var unknownBuckets = new Dictionary<string, CapabilityNode>(StringComparer.OrdinalIgnoreCase);

        foreach (var plugin in plugins)
        {
            var placed = false;
            foreach (var capabilityId in plugin.Manifest.Capabilities)
            {
                if (byId.TryGetValue(capabilityId, out var node))
                {
                    node.Algorithms.Add(plugin);
                    placed = true;
                    continue;
                }
                // 未登记的功能：单独建一个「待映射」桶，界面里提示补 capabilities.json。
                if (!unknownBuckets.TryGetValue(capabilityId, out var bucket))
                {
                    var definition = new CapabilityDefinition
                    {
                        Id = capabilityId,
                        Name = capabilityId,
                        Group = "待映射",
                        Description = "该功能未在 Config/capabilities.json 中登记，请补登记后再使用。",
                        InputKind = "table",
                        TargetKind = "any"
                    };
                    bucket = new CapabilityNode
                    {
                        Definition = definition,
                        Group = new CapabilityGroup { Id = "pending", Name = "待映射功能", Order = 98 }
                    };
                    unknownBuckets[capabilityId] = bucket;
                    nodes.Add(bucket);
                }
                bucket.Algorithms.Add(plugin);
                placed = true;
            }

            if (placed) continue;
            unclassified ??= new CapabilityNode
            {
                Definition = new CapabilityDefinition
                {
                    Id = "unclassified",
                    Name = "未分类插件",
                    Group = "unclassified",
                    Description = "插件没有声明 capabilities，无法归入任何功能。请补 capabilities 字段。",
                    InputKind = "table",
                    TargetKind = "any"
                },
                Group = new CapabilityGroup { Id = "unclassified", Name = "未分类插件", Order = 100 }
            };
            unclassified.Algorithms.Add(plugin);
        }

        if (unclassified is not null) nodes.Add(unclassified);

        var groupOrder = _groups.ToDictionary(x => x.Id, x => x.Order, StringComparer.OrdinalIgnoreCase);
        return nodes
            .OrderBy(x => groupOrder.TryGetValue(x.GroupId, out var order) ? order : 99)
            .ThenBy(x => x.Definition.Order)
            .ThenBy(x => x.Name, StringComparer.CurrentCulture)
            .ToList();
    }
}
