using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Infrastructure;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>
/// 一个可搜索参数的取值域。取值域只描述“怎么搜”，参数的类型、默认值、
/// 业务含义仍然来自 plugin.json 的 parameters 声明，不在这里重复定义。
/// </summary>
public sealed class OptimizationParameterDomain
{
    public required string Name { get; init; }
    public required string Label { get; init; }
    /// <summary>integer / number / discrete / boolean。</summary>
    public required string Kind { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public double? Step { get; init; }
    public List<JsonNode?> Values { get; init; } = new();
    public required string Display { get; init; }
}

/// <summary>单次参数试验（参数已在基座侧采样完成）。</summary>
public sealed class OptimizationTrialSpec
{
    public required int Index { get; init; }
    public required JsonObject Parameters { get; init; }
}

/// <summary>下发给 Python Runner 的优化请求（放在 request.json 的 optimization 字段里）。</summary>
public sealed class OptimizationRequestSpec
{
    public required string Method { get; init; }
    public required string Metric { get; init; }
    public required string MetricLabel { get; init; }
    public required string Goal { get; init; }
    public required string Validation { get; init; }
    public required int TrialCount { get; init; }
    public required int Seed { get; init; }
    public required List<OptimizationTrialSpec> Trials { get; init; }

    public JsonObject ToJson()
    {
        var trials = new JsonArray();
        foreach (var trial in Trials)
        {
            trials.Add(new JsonObject
            {
                ["index"] = trial.Index,
                ["parameters"] = trial.Parameters.DeepClone()
            });
        }

        return new JsonObject
        {
            ["method"] = Method,
            ["metric"] = Metric,
            ["goal"] = Goal,
            ["validation"] = Validation,
            ["trialCount"] = TrialCount,
            ["seed"] = Seed,
            ["trials"] = trials
        };
    }
}

/// <summary>
/// 一次参数优化试验的归档记录。绑定「项目 + 算法 + 插件版本 + 数据集标识 + 输入字段配置」，
/// 更换数据集后旧记录不再命中，避免误用别的工区/别的数据的搜索结果。
/// </summary>
public sealed class OptimizationRecord
{
    public string ProjectId { get; set; } = "";
    public string AlgorithmId { get; set; } = "";
    public string PluginId { get; set; } = "";
    public string PluginName { get; set; } = "";
    public string PluginVersion { get; set; } = "";
    public string InputPath { get; set; } = "";
    public string DatasetFingerprint { get; set; } = "";
    public string Target { get; set; } = "";
    public List<string> Features { get; set; } = new();
    public string Method { get; set; } = "random";
    public string Metric { get; set; } = "rmse";
    public string MetricLabel { get; set; } = "RMSE";
    public string Goal { get; set; } = "minimize";
    public string Validation { get; set; } = "holdout";
    public int TrialCount { get; set; }
    public int Seed { get; set; }
    public int BestTrial { get; set; }
    public double? BestValue { get; set; }
    public JsonObject BestParameters { get; set; } = new();
    /// <summary>试验时的基础参数（搜索维度之外的那部分），便于复现。</summary>
    public JsonObject BaseParameters { get; set; } = new();
    public List<OptimizationTrialRecord> History { get; set; } = new();
    public string IsolationKey { get; set; } = "";
    public string RunId { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public JsonObject ToJson()
    {
        var features = new JsonArray();
        foreach (var feature in Features) features.Add(feature);

        var history = new JsonArray();
        foreach (var entry in History) history.Add(entry.ToJson());

        return new JsonObject
        {
            ["schemaVersion"] = 1,
            ["projectId"] = ProjectId,
            ["algorithmId"] = AlgorithmId,
            ["pluginId"] = PluginId,
            ["pluginName"] = PluginName,
            ["pluginVersion"] = PluginVersion,
            ["inputPath"] = InputPath,
            ["datasetFingerprint"] = DatasetFingerprint,
            ["target"] = Target,
            ["features"] = features,
            ["method"] = Method,
            ["metric"] = Metric,
            ["metricLabel"] = MetricLabel,
            ["goal"] = Goal,
            ["validation"] = Validation,
            ["trialCount"] = TrialCount,
            ["seed"] = Seed,
            ["bestTrial"] = BestTrial,
            ["bestValue"] = BestValue,
            ["bestParameters"] = BestParameters.DeepClone(),
            ["baseParameters"] = BaseParameters.DeepClone(),
            ["history"] = history,
            ["isolationKey"] = IsolationKey,
            ["runId"] = RunId,
            ["createdAt"] = CreatedAt.ToString("o")
        };
    }

    public static OptimizationRecord FromJson(JsonObject root)
    {
        var record = new OptimizationRecord
        {
            ProjectId = root["projectId"]?.GetValue<string>() ?? "",
            AlgorithmId = root["algorithmId"]?.GetValue<string>() ?? "",
            PluginId = root["pluginId"]?.GetValue<string>() ?? "",
            PluginName = root["pluginName"]?.GetValue<string>() ?? "",
            PluginVersion = root["pluginVersion"]?.GetValue<string>() ?? "",
            InputPath = root["inputPath"]?.GetValue<string>() ?? "",
            DatasetFingerprint = root["datasetFingerprint"]?.GetValue<string>() ?? "",
            Target = root["target"]?.GetValue<string>() ?? "",
            Method = root["method"]?.GetValue<string>() ?? "random",
            Metric = root["metric"]?.GetValue<string>() ?? "rmse",
            MetricLabel = root["metricLabel"]?.GetValue<string>() ?? "RMSE",
            Goal = root["goal"]?.GetValue<string>() ?? "minimize",
            Validation = root["validation"]?.GetValue<string>() ?? "holdout",
            TrialCount = root["trialCount"]?.GetValue<int>() ?? 0,
            Seed = root["seed"]?.GetValue<int>() ?? 0,
            BestTrial = root["bestTrial"]?.GetValue<int>() ?? 0,
            BestValue = root["bestValue"] is JsonValue bestValue && bestValue.TryGetValue<double>(out var parsed) ? parsed : null,
            IsolationKey = root["isolationKey"]?.GetValue<string>() ?? "",
            RunId = root["runId"]?.GetValue<string>() ?? "",
            BestParameters = root["bestParameters"] as JsonObject ?? new JsonObject(),
            BaseParameters = root["baseParameters"] as JsonObject ?? new JsonObject()
        };

        if (root["features"] is JsonArray features)
        {
            foreach (var item in features)
            {
                var text = item?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(text)) record.Features.Add(text!);
            }
        }

        if (root["history"] is JsonArray history)
        {
            foreach (var item in history)
            {
                if (item is JsonObject entry) record.History.Add(OptimizationTrialRecord.FromJson(entry));
            }
        }

        if (DateTime.TryParse(root["createdAt"]?.GetValue<string>(), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var created))
        {
            record.CreatedAt = created;
        }

        return record;
    }
}

/// <summary>单次试验的归档行（与 Python 侧 optimization.history 对应）。</summary>
public sealed class OptimizationTrialRecord
{
    public int Index { get; set; }
    public string Status { get; set; } = "success";
    public JsonObject Parameters { get; set; } = new();
    public double? Value { get; set; }
    public int DurationMs { get; set; }
    public string? Error { get; set; }

    public JsonObject ToJson() => new()
    {
        ["index"] = Index,
        ["status"] = Status,
        ["parameters"] = Parameters.DeepClone(),
        ["value"] = Value,
        ["durationMs"] = DurationMs,
        ["error"] = Error
    };

    public static OptimizationTrialRecord FromJson(JsonObject root) => new()
    {
        Index = root["index"]?.GetValue<int>() ?? 0,
        Status = root["status"]?.GetValue<string>() ?? "success",
        Parameters = root["parameters"] as JsonObject ?? new JsonObject(),
        Value = root["value"] is JsonValue value && value.TryGetValue<double>(out var parsed) ? parsed : null,
        DurationMs = root["durationMs"]?.GetValue<int>() ?? 0,
        Error = root["error"]?.GetValue<string>()
    };
}

/// <summary>
/// 超参数优化的“基座侧”职责：整理搜索空间、按种子采样试验、维护数据集隔离键、
/// 保存/读取优化记录。真正的试验执行复用现有 Python Runner，本服务不启动任何进程。
/// </summary>
public sealed class HyperparameterOptimizationService
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // ---------- 指标 / 方法 / 验证策略的中文显示名 ----------

    public static string MetricLabel(string metric) => metric?.Trim().ToLowerInvariant() switch
    {
        "r2" => "R²",
        "rmse" => "RMSE",
        "mae" => "MAE",
        "mape" => "MAPE",
        // 分类插件的常用指标，runner.py 里按中文键取值。
        "accuracy" => "准确率",
        "macro_f1" => "宏平均F1",
        "weighted_f1" => "加权F1",
        _ => string.IsNullOrWhiteSpace(metric) ? "指标" : metric!
    };

    public static string MethodLabel(string method) => method?.Trim().ToLowerInvariant() switch
    {
        "random" => "随机搜索",
        "grid" => "网格搜索",
        _ => string.IsNullOrWhiteSpace(method) ? "随机搜索" : method!
    };

    public static string ValidationLabel(string validation) => validation?.Trim().ToLowerInvariant() switch
    {
        "holdout" => "留出验证",
        "kfold" => "K 折交叉验证",
        _ => string.IsNullOrWhiteSpace(validation) ? "留出验证" : validation!
    };

    /// <summary>指标方向：R²、准确率、F1 越大越好，误差类指标越小越好。</summary>
    public static string GoalFor(string metric) =>
        metric?.Trim().ToLowerInvariant() switch
        {
            "r2" or "accuracy" or "macro_f1" or "weighted_f1" => "maximize",
            _ => "minimize"
        };

    // ---------- 搜索空间 ----------

    /// <summary>
    /// 把插件声明的 optimization.parameters 翻译成可采样的取值域。
    /// 范围优先取 optimization 里的覆盖值，缺失时回落到参数自身 min/max/step/options。
    /// 无法确定取值域的参数会被跳过，并在返回的 skipped 里给出原因。
    /// </summary>
    public List<OptimizationParameterDomain> DescribeDomains(
        PluginManifest manifest,
        out List<string> skipped)
    {
        skipped = new List<string>();
        var domains = new List<OptimizationParameterDomain>();
        var config = manifest.Optimization;
        if (config is null || !config.Enabled) return domains;

        foreach (var item in config.Parameters.Where(x => x.Optimizable && !string.IsNullOrWhiteSpace(x.Name)))
        {
            var definition = manifest.Parameters.FirstOrDefault(x =>
                string.Equals(x.Name, item.Name, StringComparison.Ordinal));
            if (definition is null)
            {
                skipped.Add($"{item.Name}（parameters 中不存在该参数）");
                continue;
            }

            var type = (definition.Type ?? "").Trim().ToLowerInvariant();

            // 显式给出离散候选值时，一律按离散抽取。
            if (item.Values is { Count: > 0 })
            {
                domains.Add(new OptimizationParameterDomain
                {
                    Name = definition.Name,
                    Label = string.IsNullOrWhiteSpace(definition.Label) ? definition.Name : definition.Label,
                    Kind = "discrete",
                    Values = item.Values.Select(x => x?.DeepClone()).ToList(),
                    Display = $"{definition.Name} ∈ {{{string.Join(", ", item.Values.Select(Describe))}}}"
                });
                continue;
            }

            if (type is "integer" or "number")
            {
                var min = item.Min ?? definition.Min;
                var max = item.Max ?? definition.Max;
                if (min is null || max is null || min.Value >= max.Value)
                {
                    skipped.Add($"{definition.Name}（缺少可用的搜索范围）");
                    continue;
                }

                // 整数默认逐点取样；浮点无步长时按连续均匀分布取值。
                var step = item.Step ?? definition.Step;
                if (step is null && type == "integer") step = 1;
                if (step is not null && step.Value <= 0) step = null;

                domains.Add(new OptimizationParameterDomain
                {
                    Name = definition.Name,
                    Label = string.IsNullOrWhiteSpace(definition.Label) ? definition.Name : definition.Label,
                    Kind = type == "integer" ? "integer" : "number",
                    Min = min,
                    Max = max,
                    Step = step,
                    Display = type == "integer"
                        ? $"{definition.Name} ∈ [{Describe(min)}, {Describe(max)}] 步长 {Describe(step)}"
                        : step is null
                            ? $"{definition.Name} ∈ [{Describe(min)}, {Describe(max)}] 连续取值"
                            : $"{definition.Name} ∈ [{Describe(min)}, {Describe(max)}] 步长 {Describe(step)}"
                });
                continue;
            }

            if (type is "enum" or "boolean" or "string")
            {
                // 未显式给候选值时退回参数自身的可选项（options），仍不重复定义取值。
                if (definition.Options.Count == 0)
                {
                    skipped.Add($"{definition.Name}（离散参数没有候选值）");
                    continue;
                }

                var values = definition.Options.Select(x => (JsonNode?)JsonValue.Create(x)).ToList();
                domains.Add(new OptimizationParameterDomain
                {
                    Name = definition.Name,
                    Label = string.IsNullOrWhiteSpace(definition.Label) ? definition.Name : definition.Label,
                    Kind = "discrete",
                    Values = values,
                    Display = $"{definition.Name} ∈ {{{string.Join(", ", definition.Options)}}}"
                });
                continue;
            }

            skipped.Add($"{definition.Name}（类型 {definition.Type} 不可搜索）");
        }

        return domains;
    }

    /// <summary>搜索范围摘要，直接显示在优化面板上，让用户看清到底在搜什么。</summary>
    public static string DescribeScope(IReadOnlyList<OptimizationParameterDomain> domains, IReadOnlyList<string> skipped)
    {
        if (domains.Count == 0) return "当前插件没有可搜索的参数。";
        var builder = new StringBuilder("搜索参数：");
        builder.Append(string.Join("；", domains.Select(x => x.Display)));
        builder.Append('。');
        if (skipped.Count > 0) builder.Append("已跳过：").Append(string.Join("；", skipped)).Append('。');
        return builder.ToString();
    }

    // ---------- 采样 ----------

    /// <summary>
    /// 按固定种子生成试验清单。同样的种子 + 同样的搜索空间，得到同一组试验，便于复现。
    /// 取值组合在可能时去重，避免小搜索空间里反复试同一组参数。
    /// </summary>
    public OptimizationRequestSpec BuildRequest(
        PluginManifest manifest,
        string method,
        string metric,
        string validation,
        int trialCount,
        int seed)
    {
        var domains = DescribeDomains(manifest, out var skipped);
        if (domains.Count == 0)
        {
            throw new InvalidOperationException("当前插件没有可搜索的参数。"
                + (skipped.Count > 0 ? "原因：" + string.Join("；", skipped) : ""));
        }

        var random = new Random(seed);
        var trials = new List<OptimizationTrialSpec>(trialCount);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var attempt = 0;
        var guard = Math.Max(trialCount * 50, 200);

        while (trials.Count < trialCount && attempt < guard)
        {
            attempt++;
            var parameters = new JsonObject();
            foreach (var domain in domains)
            {
                if (TrySample(random, domain, out var value) && value is not null)
                    parameters[domain.Name] = value;
            }

            if (parameters.Count == 0) continue;
            var signature = parameters.ToJsonString();
            // 搜索空间大时允许重复（guard 有限），空间小时优先拿到不同组合。
            if (!seen.Add(signature) && attempt < guard / 2) continue;

            trials.Add(new OptimizationTrialSpec { Index = trials.Count + 1, Parameters = parameters });
        }

        if (trials.Count == 0) throw new InvalidOperationException("未能生成有效的参数试验清单。");

        return new OptimizationRequestSpec
        {
            Method = string.IsNullOrWhiteSpace(method) ? "random" : method,
            Metric = string.IsNullOrWhiteSpace(metric) ? "rmse" : metric,
            MetricLabel = MetricLabel(metric),
            Goal = GoalFor(metric),
            Validation = string.IsNullOrWhiteSpace(validation) ? "holdout" : validation,
            TrialCount = trials.Count,
            Seed = seed,
            Trials = trials
        };
    }

    private static bool TrySample(Random random, OptimizationParameterDomain domain, out JsonNode? value)
    {
        value = null;
        switch (domain.Kind)
        {
            case "discrete":
                if (domain.Values.Count == 0) return false;
                value = domain.Values[random.Next(domain.Values.Count)]?.DeepClone();
                return value is not null;

            case "integer":
                {
                    if (domain.Min is null || domain.Max is null) return false;
                    var min = (long)Math.Round(domain.Min.Value);
                    var max = (long)Math.Round(domain.Max.Value);
                    if (max < min) return false;
                    var step = (long)Math.Max(1, Math.Round(domain.Step ?? 1));
                    var count = (max - min) / step + 1;
                    var picked = min + step * random.NextInt64(count);
                    value = JsonValue.Create(picked);
                    return true;
                }

            case "number":
                {
                    if (domain.Min is null || domain.Max is null) return false;
                    var min = domain.Min.Value;
                    var max = domain.Max.Value;
                    if (max <= min) return false;
                    if (domain.Step is { } step && step > 0)
                    {
                        var count = (long)Math.Floor((max - min) / step) + 1;
                        var picked = min + step * random.NextInt64(count);
                        value = JsonValue.Create(Math.Round(picked, 6));
                        return true;
                    }

                    value = JsonValue.Create(Math.Round(min + random.NextDouble() * (max - min), 6));
                    return true;
                }

            default:
                return false;
        }
    }

    private static string Describe(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var number))
                return number.ToString("0.####", CultureInfo.InvariantCulture);
            return value.ToString();
        }
        return node.ToString();
    }

    private static string Describe(double? number) =>
        number is null ? "-" : number.Value.ToString("0.####", CultureInfo.InvariantCulture);

    // ---------- 数据集隔离 ----------

    /// <summary>
    /// 优化结果的隔离键：算法 + 插件版本 + 数据集指纹 + 目标列 + 特征集合。
    /// 任何一项变化都视为“另一份输入”，旧记录不再命中。
    /// </summary>
    public static string BuildIsolationKey(
        PluginEntry plugin,
        string datasetFingerprint,
        string target,
        IEnumerable<string> features)
    {
        var featureKey = string.Join(",", features.OrderBy(x => x, StringComparer.Ordinal));
        return $"{plugin.AlgorithmId}|v{plugin.Version}|{datasetFingerprint}|{target}|{featureKey}";
    }

    /// <summary>隔离键对应的目录名：算法 id + 短哈希，目录可读且不会过长。</summary>
    public static string IsolationDirectoryName(PluginEntry plugin, string isolationKey)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(isolationKey));
        var hash = Convert.ToHexString(bytes)[..16].ToLowerInvariant();
        var slug = new string(plugin.AlgorithmId
            .Select(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_')
            .ToArray());
        if (slug.Length > 40) slug = slug[..40];
        return $"{slug}_{hash}";
    }

    /// <summary>优化记录保存在当前项目的数据目录里，绝不写入 Plugins 插件源码目录。</summary>
    public static string RecordPath(string projectName, PluginEntry plugin, string isolationKey) =>
        Path.Combine(AppPaths.Projects, projectName, "Optimizations",
            IsolationDirectoryName(plugin, isolationKey), "optimization-record.json");

    /// <summary>
    /// 读取优化记录。只有隔离键完全一致才返回，否则视为“当前数据集没有优化记录”。
    /// </summary>
    public OptimizationRecord? TryLoadRecord(string projectName, PluginEntry plugin, string isolationKey)
    {
        try
        {
            var path = RecordPath(projectName, plugin, isolationKey);
            if (!File.Exists(path)) return null;
            if (JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is not JsonObject root) return null;
            var record = OptimizationRecord.FromJson(root);
            return string.Equals(record.IsolationKey, isolationKey, StringComparison.Ordinal) ? record : null;
        }
        catch
        {
            // 记录损坏时按“没有记录”处理，不阻塞运行。
            return null;
        }
    }

    /// <summary>把一次优化的完整结果写入项目目录。</summary>
    public string SaveRecord(string projectName, PluginEntry plugin, OptimizationRecord record)
    {
        var path = RecordPath(projectName, plugin, record.IsolationKey);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, record.ToJson().ToJsonString(ReadOptions), new UTF8Encoding(false));
        return path;
    }

    /// <summary>
    /// 用 Python 回填的 optimization 结果构造归档记录。
    /// 记录里同时保存最优参数与基础参数，事后可以完整复现这次搜索。
    /// </summary>
    public OptimizationRecord BuildRecord(
        PluginEntry plugin,
        string projectName,
        string isolationKey,
        string datasetFingerprint,
        string inputPath,
        string target,
        IEnumerable<string> features,
        string runId,
        JsonObject baseParameters,
        JsonObject optimizationBlock)
    {
        var record = new OptimizationRecord
        {
            ProjectId = projectName,
            AlgorithmId = plugin.AlgorithmId,
            PluginId = plugin.Id,
            PluginName = plugin.Name,
            PluginVersion = plugin.Version,
            InputPath = inputPath,
            DatasetFingerprint = datasetFingerprint,
            Target = target,
            Method = optimizationBlock["method"]?.GetValue<string>() ?? "random",
            Metric = optimizationBlock["metric"]?.GetValue<string>() ?? "rmse",
            MetricLabel = optimizationBlock["metricLabel"]?.GetValue<string>()
                ?? MetricLabel(optimizationBlock["metric"]?.GetValue<string>()),
            Goal = optimizationBlock["goal"]?.GetValue<string>() ?? "minimize",
            Validation = optimizationBlock["validation"]?.GetValue<string>() ?? "holdout",
            TrialCount = optimizationBlock["trialCount"]?.GetValue<int>() ?? 0,
            Seed = optimizationBlock["seed"]?.GetValue<int>() ?? 0,
            BestTrial = optimizationBlock["bestTrial"]?.GetValue<int>() ?? 0,
            BestParameters = optimizationBlock["bestParameters"] as JsonObject ?? new JsonObject(),
            BaseParameters = (JsonObject)baseParameters.DeepClone(),
            IsolationKey = isolationKey,
            RunId = runId,
            CreatedAt = DateTime.Now
        };

        if (optimizationBlock["bestValue"] is JsonValue bestValue && bestValue.TryGetValue<double>(out var parsed))
            record.BestValue = parsed;

        record.Features = features.ToList();
        if (optimizationBlock["history"] is JsonArray history)
        {
            foreach (var item in history)
            {
                if (item is JsonObject entry) record.History.Add(OptimizationTrialRecord.FromJson(entry));
            }
        }

        return record;
    }

    /// <summary>最优参数摘要，用于界面状态栏。</summary>
    public static string DescribeBest(OptimizationRecord record)
    {
        var parameters = record.BestParameters
            .Select(pair => $"{pair.Key}={Describe(pair.Value)}")
            .ToList();
        var valueText = record.BestValue is null
            ? "NA"
            : record.BestValue.Value.ToString("0.####", CultureInfo.InvariantCulture);
        return $"最优 {record.MetricLabel} = {valueText}（第 {record.BestTrial} 次试验，共 {record.TrialCount} 次）"
            + (parameters.Count > 0 ? "；参数：" + string.Join("，", parameters) : "");
    }
}
