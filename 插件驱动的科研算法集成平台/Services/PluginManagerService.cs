using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using 插件驱动的科研算法集成平台.Infrastructure;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Services;

public sealed class PluginManagerService
{
    private static readonly Regex IdPattern = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", RegexOptions.Compiled);
    private static readonly HashSet<string> ParameterTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "integer", "number", "boolean", "string", "enum", "file",
        // v2 新增：目录选择、单列选择、多列选择
        "directory", "column", "multicolumn"
    };
    private static readonly HashSet<string> ParameterControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "slider", "path", "folder"
    };

    private readonly EnvironmentService _environments;
    private readonly CapabilityRegistryService? _capabilities;
    private List<PluginEntry> _plugins = new();

    public PluginManagerService(EnvironmentService environments, CapabilityRegistryService? capabilities = null)
    {
        _environments = environments;
        _capabilities = capabilities;
    }

    public IReadOnlyList<PluginEntry> Plugins => _plugins;
    public List<string> Warnings { get; } = new();
    public string PluginsDirectory => AppPaths.Plugins;
    /// <summary>数据输入模板注册表。插件声明的 template 都到这里裁决。</summary>
    public InputTemplateRegistry InputTemplates { get; } = new();

    public void Refresh()
    {
        Warnings.Clear();
        _plugins = new List<PluginEntry>();
        Directory.CreateDirectory(AppPaths.Plugins);
        var seenIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var directory in Directory.GetDirectories(AppPaths.Plugins).OrderBy(x => x, StringComparer.CurrentCulture))
        {
            // 以 _ 或 . 开头的目录是模板/草稿，不参与插件加载（Plugins/_template 即此用途）。
            var folderName = Path.GetFileName(directory);
            if (folderName.StartsWith('_') || folderName.StartsWith('.')) continue;

            var entry = LoadEntry(directory);
            if (entry is null) continue;

            if (entry.IsValid)
            {
                if (seenIds.TryGetValue(entry.Id, out var firstDirectory))
                {
                    entry.IsValid = false;
                    entry.Error = $"插件 id 重复：{entry.Id}（已被 {Path.GetFileName(firstDirectory)} 使用）";
                }
                else
                {
                    seenIds[entry.Id] = directory;
                }
            }
            _plugins.Add(entry);
        }
    }

    public PluginEntry Import(string sourceDirectory)
    {
        if (!Directory.Exists(sourceDirectory))
            throw new DirectoryNotFoundException($"插件目录不存在：{sourceDirectory}");

        var entry = LoadEntry(sourceDirectory);
        if (entry is null)
            throw new InvalidOperationException("该目录没有 plugin.json，不能作为插件导入。");
        if (!entry.IsValid)
            throw new InvalidOperationException($"插件校验失败：{entry.Error}");

        var target = Path.Combine(AppPaths.Plugins, entry.Id);
        if (Directory.Exists(target))
            throw new InvalidOperationException($"Plugins/{entry.Id} 已存在，请先手动处理旧目录。");

        CopyDirectory(sourceDirectory, target);
        Refresh();
        return _plugins.FirstOrDefault(x => string.Equals(x.Id, entry.Id, StringComparison.OrdinalIgnoreCase)
                                            && string.Equals(x.Directory, target, StringComparison.OrdinalIgnoreCase))
               ?? _plugins.First(x => string.Equals(x.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
    }

    private PluginEntry? LoadEntry(string directory)
    {
        var manifestPath = Path.Combine(directory, "plugin.json");
        if (!File.Exists(manifestPath)) return null;

        var folderName = Path.GetFileName(directory);
        var manifest = new PluginManifest
        {
            Id = folderName,
            Name = folderName,
            Category = "未分类",
            Version = "0.0.0",
            EntryPoint = "algorithm.py:run"
        };

        var errors = new List<string>();
        try
        {
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            };
            var parsed = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(manifestPath, Encoding.UTF8), options);
            if (parsed is null) errors.Add("plugin.json 内容为空。");
            else manifest = parsed;
        }
        catch (Exception ex)
        {
            errors.Add($"plugin.json 解析失败：{ex.Message}");
        }

        manifest.Inputs ??= new List<PluginInput>();
        manifest.Parameters ??= new List<PluginParameter>();
        manifest.Capabilities ??= new List<string>();
        manifest.Runtime ??= new PluginRuntime();
        manifest.Preprocessing ??= new PluginPreprocessing();
        manifest.Ui ??= new PluginUi();
        // 没有 algorithmId 时回落到插件 id，保证算法身份永远有值。
        if (string.IsNullOrWhiteSpace(manifest.AlgorithmId)) manifest.AlgorithmId = manifest.Id;
        ValidateManifest(manifest, directory, errors);

        var entry = new PluginEntry
        {
            Manifest = manifest,
            Directory = directory,
            IsValid = errors.Count == 0,
            Error = string.Join("；", errors)
        };
        _capabilities?.ValidatePluginCapabilities(entry);
        return entry;
    }

    private void ValidateManifest(PluginManifest manifest, string directory, List<string> errors)
    {
        if (manifest.SchemaVersion <= 0) errors.Add("schemaVersion 必须为正整数");
        if (!IdPattern.IsMatch(manifest.Id ?? "")) errors.Add("id 只能包含字母、数字、下划线、连字符（1–64 字符）");
        if (string.IsNullOrWhiteSpace(manifest.Name)) errors.Add("缺少 name");
        // 兼容旧清单：只写了 category、没写 capabilities 时仍可运行。
        if (string.IsNullOrWhiteSpace(manifest.Category) && manifest.Capabilities.Count == 0)
            errors.Add("缺少 category（或 capabilities）");
        if (string.IsNullOrWhiteSpace(manifest.Description)) errors.Add("缺少 description");
        if (string.IsNullOrWhiteSpace(manifest.Version)) errors.Add("缺少 version");
        if (string.IsNullOrWhiteSpace(manifest.Runtime.EnvironmentId)) errors.Add("缺少 runtime.environmentId");
        if (!string.IsNullOrWhiteSpace(manifest.AlgorithmId) && !IdPattern.IsMatch(manifest.AlgorithmId))
            errors.Add("algorithmId 只能包含字母、数字、下划线、连字符（1–64 字符）");
        foreach (var capabilityId in manifest.Capabilities)
        {
            if (string.IsNullOrWhiteSpace(capabilityId)) errors.Add("capabilities 中不能有空值");
            else if (!Regex.IsMatch(capabilityId, @"^[A-Za-z0-9][A-Za-z0-9_.\-]*$"))
                errors.Add($"功能 id 不合法：{capabilityId}");
        }
        if (manifest.Capabilities.Count == 0 && _capabilities is not null && _capabilities.Capabilities.Count > 0)
            Warnings.Add($"插件 {manifest.Id} 没有声明 capabilities，将归入「未分类插件」。");

        var algorithmFile = Path.Combine(directory, "algorithm.py");
        if (!File.Exists(algorithmFile)) errors.Add("缺少 algorithm.py");

        var parts = (manifest.EntryPoint ?? "").Split(':', 2);
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
        {
            errors.Add("entryPoint 必须形如 algorithm.py:run");
        }
        else
        {
            var relativeFile = parts[0].Replace('/', Path.DirectorySeparatorChar);
            var entryFile = Path.GetFullPath(Path.Combine(directory, relativeFile));
            var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
            if (!entryFile.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                errors.Add("entryPoint 不能离开插件目录");
            else if (!File.Exists(entryFile))
                errors.Add($"entryPoint 文件不存在：{parts[0]}");
            if (!Regex.IsMatch(parts[1], @"^[A-Za-z_][A-Za-z0-9_]*$"))
                errors.Add("entryPoint 函数名不合法");
        }

        if (!string.IsNullOrWhiteSpace(manifest.Runtime.EnvironmentId))
        {
            var environment = _environments.Get(manifest.Runtime.EnvironmentId);
            if (environment is null) errors.Add($"运行环境未配置：{manifest.Runtime.EnvironmentId}");
            else if (!File.Exists(environment.Python)) errors.Add($"Python 解释器不存在：{environment.Python}");
        }

        var inputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inputIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in manifest.Inputs)
        {
            if (string.IsNullOrWhiteSpace(input.Name)) errors.Add("input 缺少 name");
            else if (!inputNames.Add(input.Name)) errors.Add($"input name 重复：{input.Name}");
            if (string.IsNullOrWhiteSpace(input.Label)) errors.Add($"input {input.Name} 缺少 label");
            if (!string.IsNullOrWhiteSpace(input.Id) && !inputIds.Add(input.Id))
                errors.Add($"input id 重复：{input.Id}");

            // 输入类型不再写死，统一交给模板注册表裁决；解析不到时报明确错误，不静默降级。
            if (!InputTemplates.TryResolve(input, out var template, out var templateError))
            {
                errors.Add($"input {input.Name}：{templateError}");
            }
            else if (input.Formats.Count == 0 && template.SupportedExtensions.Count > 0)
            {
                // 未写 formats 时按模板声明的扩展名补齐，让文件选择框有意义。
                input.Formats.AddRange(template.SupportedExtensions);
            }
        }

        ValidateUi(manifest, directory, errors);

        var parameterNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in manifest.Parameters)
        {
            if (string.IsNullOrWhiteSpace(parameter.Name)) errors.Add("parameter 缺少 name");
            else if (!parameterNames.Add(parameter.Name)) errors.Add($"parameter name 重复：{parameter.Name}");
            if (string.IsNullOrWhiteSpace(parameter.Label)) errors.Add($"parameter {parameter.Name} 缺少 label");
            if (!ParameterTypes.Contains(parameter.Type ?? "")) errors.Add($"parameter {parameter.Name} 类型不支持：{parameter.Type}");
            if (string.IsNullOrWhiteSpace(parameter.Group)) parameter.Group = "参数";
            if (string.Equals(parameter.Type, "enum", StringComparison.OrdinalIgnoreCase) && parameter.Options.Count == 0)
                errors.Add($"enum 参数 {parameter.Name} 缺少 options");
            if (parameter.Min is not null && parameter.Max is not null && parameter.Min > parameter.Max)
                errors.Add($"参数 {parameter.Name} 的 min 大于 max");
            if (!string.IsNullOrWhiteSpace(parameter.Control) && !ParameterControls.Contains(parameter.Control))
            {
                // 未知控件不阻断运行，回落到按 type 渲染。
                Warnings.Add($"参数 {parameter.Name} 的 control「{parameter.Control}」未知，已按 type 渲染。");
                parameter.Control = null;
            }
        }
    }

    /// <summary>
    /// 校验界面声明。auto 模式无需额外字段；custom 模式必须声明程序集与入口类型，
    /// 且程序集文件必须真的在插件目录内。错误写进 Error，不抛异常，不影响其他插件加载。
    /// </summary>
    private void ValidateUi(PluginManifest manifest, string directory, List<string> errors)
    {
        var mode = string.IsNullOrWhiteSpace(manifest.Ui.Mode) ? "auto" : manifest.Ui.Mode.Trim();
        if (!string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(mode, "custom", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"ui.mode 只能是 auto 或 custom，当前为「{manifest.Ui.Mode}」");
            return;
        }

        if (!string.Equals(mode, "custom", StringComparison.OrdinalIgnoreCase)) return;

        if (string.IsNullOrWhiteSpace(manifest.Ui.Assembly))
        {
            errors.Add("ui.mode=custom 时必须声明 ui.assembly");
            return;
        }
        if (string.IsNullOrWhiteSpace(manifest.Ui.EntryType))
            errors.Add("ui.mode=custom 时必须声明 ui.entryType（实现 IPluginPageProvider 的类型全名）");

        var relative = manifest.Ui.Assembly.Replace('/', Path.DirectorySeparatorChar);
        var assemblyPath = Path.GetFullPath(Path.Combine(directory, relative));
        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        if (!assemblyPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            errors.Add("ui.assembly 不能离开插件目录");
        else if (!File.Exists(assemblyPath))
            errors.Add($"ui.assembly 文件不存在：{manifest.Ui.Assembly}");
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            var destination = Path.Combine(target, Path.GetFileName(file));
            File.Copy(file, destination, true);
        }
        foreach (var directory in Directory.GetDirectories(source))
        {
            var name = Path.GetFileName(directory);
            if (name is "bin" or "obj" or ".vs" or ".git" or "__pycache__") continue;
            CopyDirectory(directory, Path.Combine(target, name));
        }
    }
}
