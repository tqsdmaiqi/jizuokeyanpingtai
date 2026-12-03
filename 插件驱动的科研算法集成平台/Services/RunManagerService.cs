using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Infrastructure;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Services;

public sealed class RunManagerService
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public RunContext CreateRun(
        PluginEntry plugin,
        string projectName,
        string? pythonEnvironmentId = null,
        string? pythonExecutable = null,
        string? pythonVersion = null,
        string? runMode = null)
    {
        var runsRoot = Path.Combine(AppPaths.Projects, projectName, "Runs");
        Directory.CreateDirectory(runsRoot);

        var sequence = 1;
        while (Directory.Exists(Path.Combine(runsRoot, $"run_{sequence:000}")))
        {
            sequence++;
        }

        var runId = $"run_{sequence:000}";
        var directory = Path.Combine(runsRoot, runId);
        var artifactDirectory = Path.Combine(directory, "artifacts");
        Directory.CreateDirectory(artifactDirectory);

        // 每次运行都创建独立目录与独立身份，禁止复用旧任务的请求、日志与结果对象。
        var context = new RunContext
        {
            RunId = runId,
            Directory = directory,
            ArtifactsDirectory = artifactDirectory,
            RequestPath = Path.Combine(directory, "request.json"),
            ParametersPath = Path.Combine(directory, "parameters.json"),
            ResultPath = Path.Combine(directory, "result.json"),
            LogPath = Path.Combine(directory, "run.log"),
            CapabilityId = plugin.Capabilities.FirstOrDefault() ?? "",
            AlgorithmId = plugin.AlgorithmId,
            PluginId = plugin.Id,
            PluginName = plugin.Name,
            PluginVersion = plugin.Version,
            Status = "pending",
            RunMode = string.IsNullOrWhiteSpace(runMode) ? "normal" : runMode,
            PythonEnvironmentId = pythonEnvironmentId ?? plugin.Manifest.Runtime?.EnvironmentId ?? "",
            PythonExecutable = pythonExecutable ?? "",
            PythonVersion = pythonVersion ?? ""
        };
        File.WriteAllText(context.LogPath, "", new UTF8Encoding(false));
        return context;
    }

    public void SaveRunRequest(RunContext context, JsonObject request, JsonObject parameters)
    {
        // 在“运行开始这一刻”抓取输入文件快照，事后才能判断结果是否仍对应这份数据。
        request["inputSnapshots"] = BuildInputSnapshots(request);
        WriteJson(context.RequestPath, request);
        WriteJson(context.ParametersPath, parameters);
    }

    /// <summary>
    /// 依据请求里的 inputs 生成输入文件快照清单（只读文件，不修改用户原始数据）。
    /// </summary>
    public JsonArray BuildInputSnapshots(JsonObject request)
    {
        var list = new JsonArray();
        if (request["inputs"] is not JsonObject inputs) return list;
        foreach (var pair in inputs)
        {
            if (pair.Value is not JsonObject input) continue;
            var path = input["path"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(path)) continue;

            var node = new JsonObject
            {
                ["name"] = pair.Key,
                ["role"] = "file",
                ["path"] = path,
                ["target"] = input["fields"]?["target"]?.GetValue<string>() ?? ""
            };
            if (input["fields"]?["features"] is JsonArray features)
            {
                var array = new JsonArray();
                foreach (var feature in features) array.Add(feature?.GetValue<string>() ?? "");
                node["features"] = array;
                node["role"] = "table";
            }

            var info = new FileInfo(path);
            node["exists"] = info.Exists;
            if (info.Exists)
            {
                node["size"] = info.Length;
                node["lastWriteUtc"] = info.LastWriteTimeUtc.ToString("o");
                node["fingerprint"] = InputFingerprint.Compute(path);
            }
            else
            {
                node["size"] = 0;
                node["lastWriteUtc"] = null;
                node["fingerprint"] = "";
            }
            list.Add(node);
        }
        return list;
    }

    public void AppendLog(RunContext context, string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
        try
        {
            File.AppendAllText(context.LogPath, line, new UTF8Encoding(false));
        }
        catch
        {
            // 日志写入失败不应中断运行。
        }
    }

    public IReadOnlyList<RunSummary> ListRuns(string projectName)
    {
        var runsRoot = Path.Combine(AppPaths.Projects, projectName, "Runs");
        if (!Directory.Exists(runsRoot)) return Array.Empty<RunSummary>();

        var summaries = new List<RunSummary>();
        foreach (var directory in Directory.GetDirectories(runsRoot))
        {
            var runId = Path.GetFileName(directory);
            var summary = new RunSummary
            {
                RunId = runId,
                Directory = directory,
                Status = "running",
                StartedAt = Directory.GetLastWriteTime(directory)
            };

            var requestPath = Path.Combine(directory, "request.json");
            if (File.Exists(requestPath))
            {
                try
                {
                    var root = JsonNode.Parse(File.ReadAllText(requestPath)) as JsonObject;
                    summary.PluginId = root?["pluginId"]?.GetValue<string>() ?? "";
                    summary.PluginName = root?["pluginName"]?.GetValue<string>() ?? summary.PluginId;
                    summary.CapabilityId = root?["capabilityId"]?.GetValue<string>() ?? "";
                    summary.AlgorithmId = root?["algorithmId"]?.GetValue<string>() ?? "";
                    summary.PluginVersion = root?["pluginVersion"]?.GetValue<string>() ?? "";
                    summary.RunMode = root?["runMode"]?.GetValue<string>() ?? "normal";
                    summary.PythonEnvironmentId = root?["environment"]?["id"]?.GetValue<string>() ?? "";
                    var startedText = root?["startedAt"]?.GetValue<string>();
                    if (DateTime.TryParse(startedText, out var started)) summary.StartedAt = started;

                    // 输入快照：优先用运行当时记录的快照，缺失时回退到 inputs 的路径。
                    if (root?["inputSnapshots"] is JsonArray snapshots && snapshots.Count > 0)
                    {
                        var first = snapshots[0] as JsonObject;
                        summary.InputPath = first?["path"]?.GetValue<string>() ?? "";
                        if (long.TryParse(first?["size"]?.ToJsonString(), out var size)) summary.InputSize = size;
                        if (DateTime.TryParse(first?["lastWriteUtc"]?.GetValue<string>(), out var modified))
                            summary.InputModified = modified.ToLocalTime();
                        summary.InputFingerprint = first?["fingerprint"]?.GetValue<string>() ?? "";
                    }
                    else if (root?["inputs"] is JsonObject inputs)
                    {
                        foreach (var pair in inputs)
                        {
                            if (pair.Value is not JsonObject input) continue;
                            summary.InputPath = input["path"]?.GetValue<string>() ?? "";
                            if (!string.IsNullOrWhiteSpace(summary.InputPath)) break;
                        }
                    }

                    summary.InputState = DescribeInputState(summary.InputPath, summary.InputFingerprint);
                }
                catch
                {
                    // 保留目录推断值。
                }
            }

            var resultPath = Path.Combine(directory, "result.json");
            if (File.Exists(resultPath))
            {
                try
                {
                    var root = JsonNode.Parse(File.ReadAllText(resultPath)) as JsonObject;
                    summary.Status = root?["status"]?.GetValue<string>() ?? "unknown";
                    if (string.IsNullOrWhiteSpace(summary.PluginName))
                        summary.PluginName = root?["pluginName"]?.GetValue<string>() ?? "未知插件";
                    if (DateTime.TryParse(root?["completedAt"]?.GetValue<string>(), out var completed))
                        summary.CompletedAt = completed;
                    summary.PythonVersion = root?["pythonEnvironment"]?["version"]?.GetValue<string>() ?? summary.PythonVersion;
                    if (string.IsNullOrWhiteSpace(summary.PythonEnvironmentId))
                        summary.PythonEnvironmentId = root?["pythonEnvironment"]?["id"]?.GetValue<string>() ?? "";
                }
                catch
                {
                    summary.Status = "unknown";
                }
            }

            if (string.IsNullOrWhiteSpace(summary.PluginName))
                summary.PluginName = "未记录插件";
            summary.Archived = IsArchived(directory);
            summaries.Add(summary);
        }

        return summaries.OrderByDescending(x => x.StartedAt).ThenByDescending(x => x.RunId).ToList();
    }

    public PluginRunResult? LoadResult(RunContext context)
    {
        if (!File.Exists(context.ResultPath)) return null;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(context.ResultPath)) as JsonObject;
            if (root is null) return null;
            var result = new PluginRunResult
            {
                Status = root["status"]?.GetValue<string>() ?? "unknown",
                Summary = root["summary"]?.GetValue<string>() ?? "",
                Metrics = root["metrics"] as JsonObject ?? new JsonObject(),
                Preprocessing = root["preprocessing"] as JsonObject,
                Correlation = root["correlation"] as JsonObject,
                Optimization = root["optimization"] as JsonObject
            };

            if (root["artifacts"] is JsonArray artifacts)
            {
                foreach (var node in artifacts.OfType<JsonObject>())
                {
                    var rawPath = node["path"]?.GetValue<string>() ?? "";
                    var fullPath = Path.IsPathRooted(rawPath)
                        ? rawPath
                        : Path.Combine(context.ArtifactsDirectory, rawPath);
                    result.Artifacts.Add(new RunArtifact
                    {
                        Name = node["name"]?.GetValue<string>() ?? Path.GetFileName(fullPath),
                        Path = fullPath,
                        Kind = node["kind"]?.GetValue<string>() ?? Path.GetExtension(fullPath).TrimStart('.')
                    });
                }
            }

            // 统一结果清单：metric / table / image / plot / log / model / file。
            if (root["results"] is JsonArray results)
            {
                foreach (var node in results.OfType<JsonObject>())
                {
                    var item = new ResultItem
                    {
                        Type = node["type"]?.GetValue<string>() ?? "metric",
                        Title = node["title"]?.GetValue<string>() ?? "",
                        Description = node["description"]?.GetValue<string>(),
                        Value = node["value"]?.DeepClone(),
                        Kind = node["kind"]?.GetValue<string>() ?? ""
                    };
                    if (node["columns"] is JsonArray columns)
                    {
                        foreach (var column in columns)
                            item.Columns.Add(column?.GetValue<string>() ?? "");
                    }
                    if (node["rows"] is JsonArray rows)
                    {
                        foreach (var row in rows.OfType<JsonArray>())
                        {
                            var values = new List<string>();
                            foreach (var cell in row)
                                values.Add(cell?.ToString() ?? "");
                            item.Rows.Add(values);
                        }
                    }
                    var rawPath = node["path"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(rawPath))
                    {
                        item.Path = Path.IsPathRooted(rawPath)
                            ? rawPath
                            : Path.Combine(context.ArtifactsDirectory, rawPath);
                    }
                    if (string.IsNullOrWhiteSpace(item.Title))
                        item.Title = item.Type == "metric" ? "指标" : item.Type;
                    result.Results.Add(item);
                }
            }

            // 统一绘图描述：插件在 result.json 里声明 visualizations，基座按模板渲染。
            // 路径口径与 artifacts/results 一致（相对 artifacts 目录），并额外做越界校验。
            if (root["visualizations"] is JsonArray visualizations)
            {
                foreach (var node in visualizations.OfType<JsonObject>())
                {
                    var template = node["template"]?.GetValue<string>() ?? "";
                    var data = node["data"]?.GetValue<string>() ?? "";
                    if (string.IsNullOrWhiteSpace(template) || string.IsNullOrWhiteSpace(data)) continue;

                    var rawDataPath = Path.IsPathRooted(data) ? data : Path.Combine(context.ArtifactsDirectory, data);
                    if (!IsInsideArtifacts(rawDataPath, context.ArtifactsDirectory)) continue;

                    var spec = new VisualizationSpec
                    {
                        Id = node["id"]?.GetValue<string>() ?? "",
                        Title = node["title"]?.GetValue<string>() ?? "",
                        Template = template,
                        Data = rawDataPath,
                        Options = node["options"]?.DeepClone() as JsonObject,
                        Note = node["note"]?.GetValue<string>()
                    };
                    if (node["mapping"] is JsonObject mapping)
                    {
                        foreach (var pair in mapping)
                        {
                            var column = pair.Value?.ToString();
                            if (!string.IsNullOrWhiteSpace(column)) spec.Mapping[pair.Key] = column;
                        }
                    }
                    result.Visualizations.Add(spec);
                }
            }

            return result;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>判断路径是否落在产物目录内，防止声明的图件数据逃出本次运行目录。</summary>
    private static bool IsInsideArtifacts(string candidate, string artifactsDirectory)
    {
        try
        {
            var root = Path.GetFullPath(artifactsDirectory);
            var resolved = Path.GetFullPath(candidate);
            var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            return resolved.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase)
                || string.Equals(resolved, root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 判断输入文件当前状态：一致 / 已修改 / 已删除 / 无记录。
    /// 只读取文件元信息，绝不改动用户数据。
    /// </summary>
    public static string DescribeInputState(string? path, string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(path)) return "无输入记录";
        if (!File.Exists(path)) return "文件已不存在";
        if (string.IsNullOrWhiteSpace(fingerprint)) return "无指纹记录";
        return InputFingerprint.Compute(path) == fingerprint ? "与运行记录一致" : "文件已修改";
    }

    /// <summary>
    /// 把运行身份、时间与预处理说明合入 result.json，保证每次运行都留下可审计的完整记录。
    /// 结果文件始终位于当前 runId 目录内，不同任务不共享临时结果路径。
    /// </summary>
    public void FinalizeResult(RunContext context, string status, string? summary = null)
    {
        context.Status = status;
        context.CompletedAt = DateTime.Now;
        JsonObject root = new();
        try
        {
            if (File.Exists(context.ResultPath))
                root = JsonNode.Parse(File.ReadAllText(context.ResultPath)) as JsonObject ?? new JsonObject();
        }
        catch
        {
            root = new JsonObject();
        }

        root["runId"] = context.RunId;
        root["capabilityId"] = context.CapabilityId;
        root["algorithmId"] = context.AlgorithmId;
        root["pluginId"] = context.PluginId;
        root["pluginName"] = context.PluginName;
        root["pluginVersion"] = context.PluginVersion;
        root["status"] = status;
        if (!string.IsNullOrWhiteSpace(summary) && root["summary"] is null)
            root["summary"] = summary;
        root["startedAt"] = context.StartedAt.ToString("o");
        root["completedAt"] = context.CompletedAt?.ToString("o");
        root["logs"] = context.LogPath;
        root["runMode"] = context.RunMode;

        // 运行快照（P0-1）：环境、输入文件、取消原因，保证历史运行可完全复现。
        var environment = new JsonObject
        {
            ["id"] = context.PythonEnvironmentId,
            ["python"] = context.PythonExecutable,
            ["version"] = context.PythonVersion
        };
        if (root["pythonEnvironment"] is JsonObject existing)
        {
            // Python 侧回传的版本号更准确，优先保留。
            foreach (var pair in existing)
                if (pair.Value is not null && environment[pair.Key] is null) environment[pair.Key] = pair.Value.DeepClone();
        }
        root["pythonEnvironment"] = environment;

        root["inputSnapshots"] ??= ReadRequestPart(context, "inputSnapshots") ?? new JsonArray();
        if (!string.IsNullOrWhiteSpace(context.CancelledReason))
            root["cancelledReason"] = context.CancelledReason;

        root["inputs"] ??= ReadRequestPart(context, "inputs");
        root["parameters"] ??= ReadRequestPart(context, "parameters");
        root["preprocessing"] ??= ReadRequestPart(context, "preprocessing");
        root["metrics"] ??= new JsonObject();
        root["artifacts"] ??= new JsonArray();
        try { WriteJson(context.ResultPath, root); } catch { }
    }

    private static JsonNode? ReadRequestPart(RunContext context, string key)
    {
        try
        {
            if (!File.Exists(context.RequestPath)) return null;
            var root = JsonNode.Parse(File.ReadAllText(context.RequestPath)) as JsonObject;
            return root?[key]?.DeepClone();
        }
        catch
        {
            return null;
        }
    }

    public void WriteFallbackResult(RunContext context, string status, string summary)
    {
        if (File.Exists(context.ResultPath)) return;
        var root = new JsonObject
        {
            ["status"] = status,
            ["summary"] = summary,
            ["metrics"] = new JsonObject(),
            ["artifacts"] = new JsonArray()
        };
        try { WriteJson(context.ResultPath, root); } catch { }
    }

    public void ExportRun(RunContext context, string destination)
    {
        if (File.Exists(destination)) File.Delete(destination);
        ZipFile.CreateFromDirectory(context.Directory, destination, CompressionLevel.Optimal, false);
    }

    /// <summary>
    /// 归档标记文件名。归档只写标记、不移动也不删除任何文件——正式运行结果一律保留。
    /// </summary>
    public const string ArchiveMarker = "archived.json";

    /// <summary>给运行目录打上/取消归档标记。不删除任何结果文件。</summary>
    public bool SetArchived(string runDirectory, bool archived)
    {
        try
        {
            var marker = Path.Combine(runDirectory, ArchiveMarker);
            if (archived)
            {
                var node = new JsonObject { ["archivedAt"] = DateTime.Now.ToString("o") };
                WriteJson(marker, node);
            }
            else if (File.Exists(marker))
            {
                File.Delete(marker);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsArchived(string runDirectory) => File.Exists(Path.Combine(runDirectory, ArchiveMarker));

    private static void WriteJson(string path, JsonNode node)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, node.ToJsonString(WriteOptions), new UTF8Encoding(false));
        File.Move(temp, path, true);
    }
}
