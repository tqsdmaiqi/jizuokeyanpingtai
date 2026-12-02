using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>
/// 数据输入模板注册表。
/// 目标：把“插件声明了什么输入”和“基座认识哪些输入类型”这两件事分开，
/// 由注册表统一裁决，不再在基座里写死 table/file 两个值。
/// 本阶段只建立稳定的扩展接口，第三方模板可经 IInputTemplateProvider 注册进来。
/// </summary>
public sealed class InputTemplateRegistry
{
    public const string BuiltinProviderId = "builtin";
    public const string TabularTemplateId = "builtin.tabular";
    public const string FileTemplateId = "builtin.file";
    public const string FolderTemplateId = "builtin.folder";
    public const string ModelFileTemplateId = "builtin.model-file";

    private readonly Dictionary<string, InputTemplateDefinition> _templates =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>最近一次装载/注册过程中产生的问题，供界面提示，不抛异常。</summary>
    public List<string> Warnings { get; } = new();

    public InputTemplateRegistry()
    {
        RegisterProvider(new BuiltinInputTemplateProvider());
    }

    /// <summary>全部已注册模板，按模板标识排序。</summary>
    public IReadOnlyList<InputTemplateDefinition> All =>
        _templates.Values.OrderBy(x => x.TemplateId, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>按标识取模板；取不到返回 null。</summary>
    public InputTemplateDefinition? Get(string? templateId)
    {
        if (string.IsNullOrWhiteSpace(templateId)) return null;
        return _templates.TryGetValue(templateId.Trim(), out var definition) ? definition : null;
    }

    /// <summary>注册一个模板。模板标识重复时保留先注册的，并记录警告。</summary>
    public bool Register(InputTemplateDefinition template)
    {
        if (string.IsNullOrWhiteSpace(template.TemplateId))
        {
            Warnings.Add("模板注册失败：templateId 为空。");
            return false;
        }

        if (_templates.ContainsKey(template.TemplateId))
        {
            Warnings.Add($"模板 {template.TemplateId} 已存在，后注册的同名模板被忽略。");
            return false;
        }

        _templates[template.TemplateId] = template;
        return true;
    }

    /// <summary>注册一个提供方的全部模板。</summary>
    public void RegisterProvider(IInputTemplateProvider provider)
    {
        foreach (var template in provider.GetTemplates())
        {
            Register(template);
        }
    }

    /// <summary>
    /// 把插件声明的输入解析为模板。
    /// 兼容旧写法：type 为 table/file 时映射到对应的内置模板。
    /// 解析不到时返回 false，并给出明确的错误文本（绝不静默降级）。
    /// </summary>
    public bool TryResolve(PluginInput input, out InputTemplateDefinition template, out string? error)
    {
        template = null!;
        error = null;

        var id = ResolveTemplateId(input);
        if (string.IsNullOrWhiteSpace(id))
        {
            error = $"输入「{input.Label}」没有声明 template，也没有可识别的 type「{input.Type}」。";
            return false;
        }

        var found = Get(id);
        if (found is null)
        {
            error = $"输入「{input.Label}」引用了未注册的输入模板「{id}」。" +
                    $"已注册模板：{string.Join(", ", All.Select(x => x.TemplateId))}。";
            return false;
        }

        template = found;
        return true;
    }

    /// <summary>
    /// 解析输入应当使用的模板标识。
    /// 优先 template；否则把旧的 type 映射为内置模板名（兼容历史插件）。
    /// </summary>
    public static string? ResolveTemplateId(PluginInput input)
    {
        if (!string.IsNullOrWhiteSpace(input.Template)) return input.Template.Trim();

        return input.Type?.Trim().ToLowerInvariant() switch
        {
            "table" => TabularTemplateId,
            "file" => FileTemplateId,
            "folder" or "directory" => FolderTemplateId,
            null or "" => TabularTemplateId,
            var other => other
        };
    }

    /// <summary>按扩展名给出文件选择框过滤器。</summary>
    public static string BuildFilter(IReadOnlyList<string>? extensions)
    {
        var list = (extensions ?? Array.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Where(x => x.StartsWith('.'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (list.Count == 0)
        {
            return "所有文件|*.*";
        }

        var pattern = string.Join(";", list.Select(x => "*" + x));
        return $"支持的文件|{pattern}|所有文件|*.*";
    }

    /// <summary>内置模板提供方。</summary>
    private sealed class BuiltinInputTemplateProvider : IInputTemplateProvider
    {
        public string ProviderId => BuiltinProviderId;

        public IReadOnlyList<InputTemplateDefinition> GetTemplates() => new[]
        {
            new InputTemplateDefinition
            {
                TemplateId = TabularTemplateId,
                Name = "表格数据",
                Description = "带列名的二维表（CSV / Excel）。只有这个模板由基座真正读取表结构，支持目标列与特征列选择。",
                SupportedExtensions = new[] { ".csv", ".xlsx", ".xls" },
                Selection = InputSelection.File,
                SupportsFields = true,
                ParsedByBase = true,
                ConfigurationSchema = new JsonObject
                {
                    ["fields"] = new JsonObject
                    {
                        ["target"] = "目标列（标签）的列名",
                        ["features"] = "参与建模的特征列名数组"
                    }
                }
            },
            new InputTemplateDefinition
            {
                TemplateId = "builtin.raster",
                Name = "栅格影像",
                Description = "单幅或多波段栅格。基座只做文件选择与扩展名校验，影像解析由插件自行完成。",
                SupportedExtensions = new[] { ".tif", ".tiff", ".img", ".nc", ".hdr" },
                ConfigurationSchema = new JsonObject
                {
                    ["band"] = "使用的波段序号（1 起）",
                    ["nodata"] = "无效值约定"
                }
            },
            new InputTemplateDefinition
            {
                TemplateId = "builtin.vector",
                Name = "矢量数据",
                Description = "面/线矢量图层。基座只做文件选择，几何解析与坐标转换由插件负责。",
                SupportedExtensions = new[] { ".shp", ".geojson", ".json", ".gpkg", ".kml" },
                ConfigurationSchema = new JsonObject
                {
                    ["layer"] = "图层名（多图层文件时使用）",
                    ["crs"] = "坐标参考系"
                }
            },
            new InputTemplateDefinition
            {
                TemplateId = "builtin.point",
                Name = "点位数据",
                Description = "带 X/Y（可选 Z）坐标的点集。基座只做文件选择，坐标字段映射由插件声明。",
                SupportedExtensions = new[] { ".csv", ".xlsx", ".xls", ".txt" },
                ConfigurationSchema = new JsonObject
                {
                    ["xField"] = "X 坐标列名",
                    ["yField"] = "Y 坐标列名",
                    ["zField"] = "Z 坐标列名（可选）"
                }
            },
            new InputTemplateDefinition
            {
                TemplateId = "builtin.grid3d",
                Name = "三维网格",
                Description = "规则或不规则三维网格。基座只做文件选择，网格读取由插件完成。",
                SupportedExtensions = new[] { ".vtu", ".vtk", ".grd", ".nc", ".raw" },
                ConfigurationSchema = new JsonObject
                {
                    ["nx"] = "X 方向节点数",
                    ["ny"] = "Y 方向节点数",
                    ["nz"] = "Z 方向节点数"
                }
            },
            new InputTemplateDefinition
            {
                TemplateId = "builtin.timeseries",
                Name = "时间序列",
                Description = "按时间排序的记录。基座只做文件选择，时间解析与时区处理由插件负责。",
                SupportedExtensions = new[] { ".csv", ".xlsx", ".xls", ".json", ".txt" },
                ConfigurationSchema = new JsonObject
                {
                    ["timeField"] = "时间列名",
                    ["timeFormat"] = "时间格式串"
                }
            },
            new InputTemplateDefinition
            {
                TemplateId = FileTemplateId,
                Name = "单文件",
                Description = "任意单文件。基座只校验文件存在，内容由插件自行解释。",
                SupportedExtensions = Array.Empty<string>(),
                Selection = InputSelection.File
            },
            new InputTemplateDefinition
            {
                TemplateId = FolderTemplateId,
                Name = "文件夹",
                Description = "一个目录（批量输入或多文件数据集）。基座只校验目录存在。",
                SupportedExtensions = Array.Empty<string>(),
                Selection = InputSelection.Folder
            },
            new InputTemplateDefinition
            {
                TemplateId = ModelFileTemplateId,
                Name = "模型文件",
                Description = "已训练的模型/权重文件。基座只做文件选择，反序列化由插件负责。",
                SupportedExtensions = new[] { ".joblib", ".pkl", ".pt", ".pth", ".onnx", ".h5", ".json" },
                ConfigurationSchema = new JsonObject
                {
                    ["framework"] = "训练框架（sklearn / pytorch / onnx 等）"
                }
            }
        };
    }
}
