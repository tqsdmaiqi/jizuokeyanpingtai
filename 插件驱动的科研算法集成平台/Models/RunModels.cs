using System.IO;
using System.Text.Json.Nodes;

namespace 插件驱动的科研算法集成平台.Models;

/// <summary>
/// 单次运行的隔离上下文：一个 runId 对应一个独立目录、请求、结果与日志。
/// 禁止用窗口级全局字段在各任务之间共享状态。
/// </summary>
public sealed class RunContext
{
    public required string RunId { get; init; }
    public required string Directory { get; init; }
    public required string ArtifactsDirectory { get; init; }
    public required string RequestPath { get; init; }
    public required string ParametersPath { get; init; }
    public required string ResultPath { get; init; }
    public required string LogPath { get; init; }

    /// <summary>功能 id（capabilities.json 中的能力标识）。</summary>
    public string CapabilityId { get; set; } = "";
    /// <summary>算法 id，同一算法的多个插件实例共享同一 algorithmId。</summary>
    public string AlgorithmId { get; set; } = "";
    public string PluginId { get; set; } = "";
    public string PluginName { get; set; } = "";
    public string PluginVersion { get; set; } = "";

    /// <summary>pending / running / success / error / cancelled，用于运行历史与结果协议。</summary>
    public string Status { get; set; } = "pending";

    public DateTime StartedAt { get; init; } = DateTime.Now;
    public DateTime? CompletedAt { get; set; }

    /// <summary>运行类型：normal（常规运行）/ optimization（超参数搜索）。二者必须能区分。</summary>
    public const string ModeNormal = "normal";
    public const string ModeOptimization = "optimization";
    public string RunMode { get; set; } = ModeNormal;

    /// <summary>本次实际使用的 Python 环境 id（来自 Config/python-environments.json）。</summary>
    public string PythonEnvironmentId { get; set; } = "";
    /// <summary>本次实际使用的 Python 解释器绝对路径。</summary>
    public string PythonExecutable { get; set; } = "";
    /// <summary>Python 版本号（如 Python 3.13.7），探测失败时为空。</summary>
    public string PythonVersion { get; set; } = "";

    /// <summary>取消原因；只有 status=cancelled 时有值。</summary>
    public string CancelledReason { get; set; } = "";

    public string DisplayTitle => string.IsNullOrWhiteSpace(PluginName) ? RunId : $"{RunId} · {PluginName}";
}

public sealed class RunArtifact
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Kind { get; set; } = "";
}

/// <summary>
/// 输入文件快照：记录本次运行实际读取了哪个文件、多大、何时修改、指纹是什么。
/// 只读不写——绝不修改用户原始数据；用于事后判断“结果是不是用这份数据算出来的”。
/// </summary>
public sealed class InputSnapshot
{
    /// <summary>插件声明的输入名（例如 data）。</summary>
    public string Name { get; set; } = "";
    /// <summary>table / file。</summary>
    public string Role { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>目标列（table 输入才有）。</summary>
    public string Target { get; set; } = "";
    public List<string> Features { get; set; } = new();
    public long Size { get; set; }
    public DateTime? LastWriteUtc { get; set; }
    /// <summary>长度 + 修改时间 + 首块哈希 组成的轻量指纹，不使用全文件哈希以免大文件拖慢运行。</summary>
    public string Fingerprint { get; set; } = "";
    public bool Exists { get; set; }

    /// <summary>重新读取磁盘，判断该文件是否已被修改或删除。</summary>
    public string Recheck()
    {
        if (!Exists) return "运行记录时文件已不存在";
        if (!File.Exists(Path)) return "文件已不存在";
        var current = InputFingerprint.Compute(Path);
        if (current != Fingerprint) return "文件内容或修改时间已变化";
        return "与运行记录一致";
    }
}

/// <summary>
/// 轻量文件指纹：长度 + 最后写入时间（UTC ticks）+ 首 64KB 的 FNV-1a 哈希。
/// 单独成类是为了让 RunManagerService 与界面共用同一口径，避免两处算法不同导致误报。
/// </summary>
public static class InputFingerprint
{
    public static string Compute(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return "";
            var hash = 2166136261UL;
            using (var stream = info.OpenRead())
            {
                var buffer = new byte[(int)Math.Min(65536, info.Length)];
                var read = stream.Read(buffer, 0, buffer.Length);
                for (var i = 0; i < read; i++) { hash ^= buffer[i]; hash *= 16777619UL; }
            }
            return $"{info.Length:x}-{info.LastWriteTimeUtc.Ticks:x}-{hash:x}";
        }
        catch
        {
            return "";
        }
    }
}

/// <summary>
/// 统一结果清单中的一项。type 取值：metric / table / image / plot / log / model / file。
/// 基座不允许假设所有算法都有 R²、RMSE 这类相同指标。
/// </summary>
public sealed class ResultItem
{
    public string Type { get; set; } = "metric";
    public string Title { get; set; } = "";
    public string? Description { get; set; }

    /// <summary>metric 的数值/文本、log 的正文。</summary>
    public System.Text.Json.Nodes.JsonNode? Value { get; set; }

    /// <summary>table 的列名。</summary>
    public List<string> Columns { get; set; } = new();

    /// <summary>table 的行数据，元素为按列顺序排列的值。</summary>
    public List<List<string>> Rows { get; set; } = new();

    /// <summary>image / plot / model / file 的实际文件路径（已解析为绝对路径）。</summary>
    public string? Path { get; set; }

    public string Kind { get; set; } = "";

    public string TypeLabel => Type switch
    {
        "metric" => "指标",
        "table" => "表格",
        "image" => "图片",
        "plot" => "图",
        "log" => "日志",
        "model" => "模型",
        "file" => "文件",
        _ => Type
    };
}

public sealed class PluginRunResult
{
    public string Status { get; set; } = "unknown";
    public string Summary { get; set; } = "";
    public JsonObject Metrics { get; set; } = new();
    public List<RunArtifact> Artifacts { get; set; } = new();

    /// <summary>插件声明的结构化结果清单（统一结果协议）。</summary>
    public List<ResultItem> Results { get; set; } = new();

    /// <summary>
    /// 插件声明的图件列表（统一绘图描述协议）。
    /// 这是「新增图件无需改基座」的入口：插件写 result.json 即可，基座只负责按模板渲染。
    /// </summary>
    public List<VisualizationSpec> Visualizations { get; set; } = new();

    /// <summary>运行过程中实际使用的预处理说明。</summary>
    public JsonObject? Preprocessing { get; set; }

    /// <summary>平台注入的结构化相关性分析结果；插件未调用时为空。</summary>
    public JsonObject? Correlation { get; set; }

    /// <summary>参数优化摘要（runMode=optimization 时由 Python 侧回传）。</summary>
    public JsonObject? Optimization { get; set; }
}

public sealed class RunSummary
{
    public string RunId { get; set; } = "";
    public string Directory { get; set; } = "";
    public string PluginId { get; set; } = "";
    public string PluginName { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime StartedAt { get; set; }

    // ---- 运行快照（P0-1）：历史列表里能直接看出“用什么算的、算的哪份数据” ----
    public string CapabilityId { get; set; } = "";
    public string AlgorithmId { get; set; } = "";
    public string PluginVersion { get; set; } = "";
    public DateTime? CompletedAt { get; set; }
    /// <summary>normal / optimization。</summary>
    public string RunMode { get; set; } = "normal";
    public string PythonEnvironmentId { get; set; } = "";
    public string PythonVersion { get; set; } = "";
    /// <summary>输入数据文件绝对路径。</summary>
    public string InputPath { get; set; } = "";
    public long InputSize { get; set; }
    public DateTime? InputModified { get; set; }
    /// <summary>输入文件指纹（长度+修改时间+小块哈希），用于判断“数据是否被改过”。</summary>
    public string InputFingerprint { get; set; } = "";
    /// <summary>输入文件当前是否仍然存在且指纹一致。</summary>
    public string InputState { get; set; } = "";
    /// <summary>是否已打归档标记（只打标记，不移动也不删除任何结果文件）。</summary>
    public bool Archived { get; set; }

    public string ModeDisplay => RunMode == "optimization" ? "超参数搜索" : "常规运行";

    /// <summary>历史列表第二行：算法、环境、版本、耗时——不开档案也能看出“用什么算的”。</summary>
    public string SnapshotLine
    {
        get
        {
            var parts = new List<string> { ModeDisplay };
            if (!string.IsNullOrWhiteSpace(CapabilityId)) parts.Add($"功能 {CapabilityId}");
            if (!string.IsNullOrWhiteSpace(AlgorithmId)) parts.Add($"算法 {AlgorithmId}");
            if (!string.IsNullOrWhiteSpace(PluginVersion)) parts.Add($"v{PluginVersion}");
            parts.Add(string.IsNullOrWhiteSpace(PythonEnvironmentId) ? "环境未记录" : $"环境 {PythonEnvironmentId}");
            if (!string.IsNullOrWhiteSpace(PythonVersion)) parts.Add(PythonVersion);
            if (CompletedAt.HasValue)
            {
                var seconds = Math.Max(0, (CompletedAt.Value - StartedAt).TotalSeconds);
                parts.Add(seconds >= 60 ? $"耗时 {seconds / 60:0.0} 分钟" : $"耗时 {seconds:0.0} 秒");
            }
            return string.Join("  ·  ", parts);
        }
    }

    /// <summary>历史列表第三行：输入文件与它现在的状态（一致 / 已修改 / 已删除）。</summary>
    public string InputLine
    {
        get
        {
            if (string.IsNullOrWhiteSpace(InputPath)) return "输入数据：未记录";
            var name = Path.GetFileName(InputPath);
            var size = InputSize > 0 ? FormatSize(InputSize) : "大小未知";
            var modified = InputModified.HasValue ? InputModified.Value.ToString("yyyy-MM-dd HH:mm") : "修改时间未知";
            var state = string.IsNullOrWhiteSpace(InputState) ? "" : $"  ·  {InputState}";
            return $"输入数据：{name}  ·  {size}  ·  {modified}{state}";
        }
    }

    private static string FormatSize(long size) => size switch
    {
        >= 1024 * 1024 => $"{size / 1024d / 1024d:0.0} MB",
        >= 1024 => $"{size / 1024d:0.0} KB",
        _ => $"{size} B"
    };

    public string Display => $"{RunId}  ·  {PluginName}  ·  {StatusDisplay}  ·  {StartedAt:MM-dd HH:mm}"
        + (RunMode == "optimization" ? "  ·  调参" : "")
        + (Archived ? "  ·  已归档" : "");
    public string StatusDisplay => Status switch
    {
        "success" => "成功",
        "error" => "失败",
        "cancelled" => "已取消",
        "running" => "未完成",
        _ => string.IsNullOrWhiteSpace(Status) ? "未完成" : Status
    };
}
