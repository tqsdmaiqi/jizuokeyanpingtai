using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Infrastructure;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>
/// 数据集状态：与算法无关，切换算法时必须保留。
/// （同一份数据 + 同一目标列 + 同一批特征，换算法只换参数。）
/// </summary>
public sealed class DatasetState
{
    public string? InputPath { get; set; }
    public string? Target { get; set; }

    /// <summary>参与相关性分析的属性（第一步的候选集，可以比建模特征多）。</summary>
    public List<string> AnalysisFeatures { get; set; } = new();

    /// <summary>真正进入建模的特征列。</summary>
    public List<string> Features { get; set; } = new();
}

/// <summary>某算法的完整状态（参数 + 共享数据集），供界面一次取齐。</summary>
public sealed class AlgorithmState
{
    public JsonObject Parameters { get; set; } = new();
    public string? InputPath { get; set; }
    public string? Target { get; set; }

    /// <summary>参与相关性分析的属性（第一步的候选集，可以比建模特征多）。</summary>
    public List<string> AnalysisFeatures { get; set; } = new();

    /// <summary>真正进入建模的特征列。</summary>
    public List<string> Features { get; set; } = new();
}

/// <summary>
/// 参数状态持久化（Config/parameter-state.json）。
///
/// 布局：
/// <code>
/// {
///   "schemaVersion": 2,
///   "dataset": { "inputPath": ..., "target": ..., "analysisFeatures": [...], "features": [...] },
///   "algorithms": {
///       "gradient_boosting_regressor": { "parameters": { ... } }
///   }
/// }
/// </code>
/// 旧格式（按 pluginId 平铺）在 Load() 时自动迁移，不丢已有配置。
/// </summary>
public sealed class ParameterStateService
{
    private const string SharedKey = "dataset";
    private const string AlgorithmsKey = "algorithms";
    private const string SchemaVersionKey = "schemaVersion";

    private JsonObject _root = new();
    public string? LastError { get; private set; }
    public string StatePath => Path.Combine(AppPaths.Config, "parameter-state.json");

    public ParameterStateService()
    {
        Load();
    }

    // ---------- 数据集（跨算法共享） ----------

    public DatasetState GetDataset()
    {
        var state = new DatasetState();
        if (_root[SharedKey] is not JsonObject entry) return state;
        state.InputPath = entry["inputPath"]?.GetValue<string>();
        state.Target = entry["target"]?.GetValue<string>();
        state.AnalysisFeatures = ReadStringArray(entry["analysisFeatures"]);
        state.Features = ReadStringArray(entry["features"]);
        return state;
    }

    public void SaveDataset(DatasetState state)
    {
        _root[SharedKey] = new JsonObject
        {
            ["inputPath"] = state.InputPath,
            ["target"] = state.Target,
            ["analysisFeatures"] = ToJsonArray(state.AnalysisFeatures),
            ["features"] = ToJsonArray(state.Features)
        };
        _root[SchemaVersionKey] = 2;
        Persist();
    }

    // ---------- 算法参数（按算法隔离） ----------

    /// <summary>读取某算法的参数；从未保存过时返回空对象，界面据此回落到 manifest 默认值。</summary>
    public JsonObject GetParameters(string algorithmKey)
    {
        if (string.IsNullOrWhiteSpace(algorithmKey)) return new JsonObject();
        if (_root[AlgorithmsKey] is not JsonObject algorithms) return new JsonObject();
        return algorithms[algorithmKey] is JsonObject entry && entry["parameters"] is JsonObject parameters
            ? (JsonObject)parameters.DeepClone()
            : new JsonObject();
    }

    public bool HasParameters(string algorithmKey) =>
        !string.IsNullOrWhiteSpace(algorithmKey)
        && _root[AlgorithmsKey] is JsonObject algorithms
        && algorithms[algorithmKey] is JsonObject entry
        && entry["parameters"] is JsonObject;

    public void SaveParameters(string algorithmKey, JsonObject parameters)
    {
        if (string.IsNullOrWhiteSpace(algorithmKey)) return;
        if (_root[AlgorithmsKey] is not JsonObject algorithms)
        {
            algorithms = new JsonObject();
            _root[AlgorithmsKey] = algorithms;
        }
        algorithms[algorithmKey] = new JsonObject { ["parameters"] = parameters.DeepClone() };
        _root[SchemaVersionKey] = 2;
        Persist();
    }

    /// <summary>清空某算法的参数，让界面重新使用该算法自己的默认值。</summary>
    public void ResetParameters(string algorithmKey)
    {
        if (string.IsNullOrWhiteSpace(algorithmKey)) return;
        if (_root[AlgorithmsKey] is not JsonObject algorithms) return;
        if (algorithms.Remove(algorithmKey)) Persist();
    }

    // ---------- 兼容旧调用 ----------

    /// <summary>读取某算法的完整状态（参数 + 共享数据集）。</summary>
    public AlgorithmState Get(string algorithmKey)
    {
        var dataset = GetDataset();
        return new AlgorithmState
        {
            Parameters = GetParameters(algorithmKey),
            InputPath = dataset.InputPath,
            Target = dataset.Target,
            AnalysisFeatures = dataset.AnalysisFeatures,
            Features = dataset.Features
        };
    }

    /// <summary>分别落盘：参数按算法键保存，数据集进共享区。</summary>
    public void Save(string algorithmKey, AlgorithmState state)
    {
        SaveParameters(algorithmKey, state.Parameters);
        SaveDataset(new DatasetState
        {
            InputPath = state.InputPath,
            Target = state.Target,
            AnalysisFeatures = state.AnalysisFeatures,
            Features = state.Features
        });
    }

    // ---------- 读写 ----------

    private void Load()
    {
        try
        {
            if (!File.Exists(StatePath))
            {
                _root = new JsonObject();
                return;
            }
            var parsed = JsonNode.Parse(File.ReadAllText(StatePath)) as JsonObject ?? new JsonObject();
            _root = Migrate(parsed);
        }
        catch (Exception ex)
        {
            _root = new JsonObject();
            LastError = $"读取参数状态失败：{ex.Message}";
        }
    }

    /// <summary>把旧的「按 pluginId 平铺」结构迁移到「共享数据集 + 按算法」结构。</summary>
    private JsonObject Migrate(JsonObject parsed)
    {
        if (parsed[AlgorithmsKey] is JsonObject && parsed[SharedKey] is JsonObject)
            return parsed;

        var root = new JsonObject
        {
            [SchemaVersionKey] = 2,
            [AlgorithmsKey] = new JsonObject()
        };
        var algorithms = (JsonObject)root[AlgorithmsKey]!;

        DatasetState? dataset = null;
        foreach (var pair in parsed)
        {
            if (pair.Value is not JsonObject entry) continue;

            if (entry["parameters"] is JsonObject parameters)
            {
                algorithms[pair.Key] = new JsonObject { ["parameters"] = parameters.DeepClone() };
            }

            // 旧文件里每个插件都带一份数据路径/目标/特征，取第一个非空的作为共享数据集。
            var candidate = new DatasetState
            {
                InputPath = entry["inputPath"]?.GetValue<string>(),
                Target = entry["target"]?.GetValue<string>(),
                AnalysisFeatures = ReadStringArray(entry["analysisFeatures"]),
                Features = ReadStringArray(entry["features"])
            };
            if (dataset is null && (!string.IsNullOrWhiteSpace(candidate.InputPath) || candidate.AnalysisFeatures.Count > 0))
                dataset = candidate;
        }

        dataset ??= new DatasetState();
        root[SharedKey] = new JsonObject
        {
            ["inputPath"] = dataset.InputPath,
            ["target"] = dataset.Target,
            ["analysisFeatures"] = ToJsonArray(dataset.AnalysisFeatures),
            ["features"] = ToJsonArray(dataset.Features)
        };

        _root = root;
        Persist();
        return root;
    }

    private static List<string> ReadStringArray(JsonNode? node)
    {
        var result = new List<string>();
        if (node is not JsonArray array) return result;
        foreach (var item in array)
        {
            var value = item?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(value)) result.Add(value);
        }
        return result;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> values) =>
        new(values.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

    private void Persist()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Config);
            var temp = StatePath + ".tmp";
            File.WriteAllText(temp, _root.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }), new UTF8Encoding(false));
            File.Move(temp, StatePath, true);
        }
        catch (Exception ex)
        {
            LastError = $"保存参数状态失败：{ex.Message}";
        }
    }
}
