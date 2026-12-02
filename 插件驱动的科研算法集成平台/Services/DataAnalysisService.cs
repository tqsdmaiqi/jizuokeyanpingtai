using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Infrastructure;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>
/// 平台级数据体检（功能-算法-插件三层里的「公共能力」）：
/// 任何算法插件在建模前都先经过这里，得到的字段类型/缺失/常数列/相关性结论
/// 与 Python 侧完全一致，避免界面猜测与 pandas 结论不一致。
/// 计算全部在 Python/analyze_data.py，这里只负责调用、解析与缓存。
/// </summary>
public sealed class DataAnalysisService
{
    private readonly Dictionary<string, DataAnalysisReport> _cache = new(StringComparer.OrdinalIgnoreCase);

    public string? LastError { get; private set; }

    /// <summary>最近一次分析的报告（可能为 null）。</summary>
    public DataAnalysisReport? Latest { get; private set; }

    /// <summary>分析完成时触发，便于界面在任意时刻刷新。</summary>
    public event EventHandler<DataAnalysisReport>? Analyzed;

    public DataAnalysisReport? Cached(string path, string? target = null)
    {
        var key = CacheKey(path, target);
        return _cache.TryGetValue(key, out var report) ? report : null;
    }

    public void Clear(string? path = null)
    {
        if (path is null) _cache.Clear();
        else _cache.Remove(CacheKey(path, null));
    }

    /// <summary>当前内存缓存条目数（供清理界面展示）。</summary>
    public int CachedEntryCount => _cache.Count;

    private static string CacheKey(string path, string? target) =>
        $"{Path.GetFullPath(path)}|{target ?? ""}";

    /// <summary>
    /// 分析一个数据文件。target 可为空（此时不做目标列相关性），
    /// features 为空表示全部数值字段参与。
    /// </summary>
    public async Task<DataAnalysisReport> AnalyzeAsync(
        string path,
        string? target,
        IReadOnlyList<string>? features,
        string pythonPath,
        IReadOnlyList<string>? methods = null,
        int previewRows = 5,
        CancellationToken cancellationToken = default)
    {
        LastError = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("数据文件不存在。", path);
        if (!File.Exists(pythonPath))
            throw new FileNotFoundException("Python 解释器不存在。", pythonPath);
        if (!File.Exists(AppPaths.DataAnalysisScript))
            throw new FileNotFoundException($"缺少数据体检脚本：{AppPaths.DataAnalysisScript}");

        var request = new JsonObject
        {
            ["path"] = path,
            ["previewRows"] = previewRows,
            ["correlations"] = true
        };
        if (!string.IsNullOrWhiteSpace(target)) request["target"] = target;
        if (features is { Count: > 0 })
            request["features"] = new JsonArray(features.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        var methodList = (methods is { Count: > 0 } ? methods : ["pearson", "spearman"])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        request["methods"] = new JsonArray(methodList.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

        var requestPath = Path.Combine(AppPaths.Temp, $"analysis-{Guid.NewGuid():N}.json");
        Directory.CreateDirectory(AppPaths.Temp);
        await File.WriteAllTextAsync(
            requestPath,
            request.ToJsonString(new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }),
            new UTF8Encoding(false),
            cancellationToken);

        try
        {
            var json = await RunScriptAsync(requestPath, pythonPath, cancellationToken);
            var report = Parse(json);
            _cache[CacheKey(path, target)] = report;
            if (!string.IsNullOrWhiteSpace(target))
                _cache[CacheKey(path, null)] = report;
            Latest = report;
            Analyzed?.Invoke(this, report);
            return report;
        }
        finally
        {
            try { File.Delete(requestPath); } catch { }
        }
    }

    private async Task<string> RunScriptAsync(string requestPath, string pythonPath, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = pythonPath,
                WorkingDirectory = AppPaths.Root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };
        process.StartInfo.ArgumentList.Add("-u");
        process.StartInfo.ArgumentList.Add(AppPaths.DataAnalysisScript);
        process.StartInfo.ArgumentList.Add(requestPath);
        process.StartInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        process.StartInfo.Environment["PYTHONUTF8"] = "1";

        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // 终止整棵进程树并等到真正退出，再让 using 释放 Process 句柄。
            PythonProcessCleanup.CloseInput(process);
            await PythonProcessCleanup.KillTreeAndWaitAsync(process, 5000);
            throw new TimeoutException("数据体检超时。");
        }

        var stdout = (await outputTask).Trim();
        var stderr = (await errorTask).Trim();
        if (process.ExitCode != 0)
        {
            LastError = stderr;
            throw new InvalidDataException($"数据体检失败：{stderr}");
        }

        var jsonLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (jsonLine is null)
        {
            LastError = "数据体检没有返回结果。";
            throw new InvalidDataException(LastError);
        }
        return jsonLine;
    }

    private static DataAnalysisReport Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var fields = new List<DataFieldInfo>();
        if (root.TryGetProperty("fields", out var fieldArray))
        {
            foreach (var item in fieldArray.EnumerateArray())
                fields.Add(ParseField(item));
        }

        var correlations = new Dictionary<string, CorrelationBlock>(StringComparer.OrdinalIgnoreCase);
        var correlationWarnings = new List<string>();
        int? sampleCount = null;
        if (root.TryGetProperty("correlations", out var corr) && corr.ValueKind == JsonValueKind.Object)
        {
            if (corr.TryGetProperty("warnings", out var warnArray))
                foreach (var warn in warnArray.EnumerateArray())
                    correlationWarnings.Add(warn.GetString() ?? "");
            if (corr.TryGetProperty("sampleCount", out var count) && count.TryGetInt32(out var parsed))
                sampleCount = parsed;
            if (corr.TryGetProperty("method", out var methodObject) && methodObject.ValueKind == JsonValueKind.Object)
            {
                foreach (var method in methodObject.EnumerateObject())
                {
                    correlations[method.Name] = ParseCorrelationBlock(method.Name, method.Value);
                }
            }
        }

        var preview = new List<IReadOnlyDictionary<string, string>>();
        if (root.TryGetProperty("preview", out var previewArray))
        {
            foreach (var row in previewArray.EnumerateArray())
            {
                var dict = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var cell in row.EnumerateObject())
                    dict[cell.Name] = cell.Value.ValueKind == JsonValueKind.String
                        ? cell.Value.GetString() ?? ""
                        : cell.Value.ToString();
                preview.Add(dict);
            }
        }

        return new DataAnalysisReport
        {
            Path = root.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "",
            RowCount = root.TryGetProperty("rowCount", out var rc) ? rc.GetInt32() : 0,
            ColumnCount = root.TryGetProperty("columnCount", out var cc) ? cc.GetInt32() : fields.Count,
            Fields = fields,
            NumericFields = ReadStringArray(root, "numericFields"),
            CategoricalFields = ReadStringArray(root, "categoricalFields"),
            MixedFields = ReadStringArray(root, "mixedFields"),
            ConstantFields = ReadStringArray(root, "constantFields"),
            MissingFields = ReadStringArray(root, "missingFields"),
            Issues = ReadStringArray(root, "issues"),
            PreviewColumns = ReadStringArray(root, "previewColumns"),
            Preview = preview,
            Correlations = correlations,
            CorrelationWarnings = correlationWarnings,
            CorrelationSampleCount = sampleCount
        };
    }

    private static DataFieldInfo ParseField(JsonElement item)
    {
        var topValues = new List<KeyValuePair<string, int>>();
        if (item.TryGetProperty("topValues", out var tops) && tops.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in tops.EnumerateArray())
            {
                var value = entry.TryGetProperty("value", out var v) ? v.GetString() ?? "" : "";
                var count = entry.TryGetProperty("count", out var c) && c.TryGetInt32(out var parsed) ? parsed : 0;
                topValues.Add(new KeyValuePair<string, int>(value, count));
            }
        }

        return new DataFieldInfo
        {
            Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            Kind = ParseKind(item.TryGetProperty("kind", out var k) ? k.GetString() : null),
            Dtype = item.TryGetProperty("dtype", out var dt) ? dt.GetString() ?? "" : "",
            Total = ReadInt(item, "total"),
            Missing = ReadInt(item, "missing"),
            MissingRatio = ReadDouble(item, "missingRatio") ?? 0,
            Distinct = ReadInt(item, "distinct"),
            NumericCount = ReadInt(item, "numericCount"),
            TextCount = ReadInt(item, "textCount"),
            Min = ReadDouble(item, "min"),
            Max = ReadDouble(item, "max"),
            Mean = ReadDouble(item, "mean"),
            Median = ReadDouble(item, "median"),
            Std = ReadDouble(item, "std"),
            TopValues = topValues
        };
    }

    private static DataFieldKind ParseKind(string? kind) => (kind ?? "").ToLowerInvariant() switch
    {
        "numeric" => DataFieldKind.Numeric,
        "categorical" => DataFieldKind.Categorical,
        "mixed" => DataFieldKind.Mixed,
        "missing" => DataFieldKind.Missing,
        "constant" => DataFieldKind.Constant,
        _ => DataFieldKind.Categorical
    };

    private static CorrelationBlock ParseCorrelationBlock(string method, JsonElement element)
    {
        var columns = ReadStringArray(element, "columns");
        var matrix = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.Ordinal);
        if (element.TryGetProperty("matrix", out var matrixElement) && matrixElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var row in matrixElement.EnumerateObject())
            {
                var inner = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var cell in row.Value.EnumerateObject())
                {
                    if (cell.Value.ValueKind == JsonValueKind.Number && cell.Value.TryGetDouble(out var value))
                        inner[cell.Name] = value;
                }
                matrix[row.Name] = inner;
            }
        }

        var targetCorrelations = new List<TargetCorrelation>();
        if (element.TryGetProperty("targetCorrelations", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rows.EnumerateArray())
            {
                targetCorrelations.Add(new TargetCorrelation
                {
                    Column = row.TryGetProperty("column", out var col) ? col.GetString() ?? "" : "",
                    Value = ReadDouble(row, "value") ?? 0,
                    Strength = row.TryGetProperty("strength", out var s) ? s.GetString() ?? "" : ""
                });
            }
        }

        return new CorrelationBlock
        {
            Method = method,
            Columns = columns,
            Matrix = matrix,
            TargetCorrelations = targetCorrelations
        };
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
            return [];
        return array.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
    }

    private static int ReadInt(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.TryGetInt32(out var parsed) ? parsed : 0;

    private static double? ReadDouble(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)) return number;
        return null;
    }
}
