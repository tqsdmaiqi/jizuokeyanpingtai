using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Infrastructure;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>
/// 平台级「冗余数据检测与清理副本」服务。
///
/// 约束（和需求一致）：
/// - 检测全部在 Python/clean_data.py 完成，C# 只调用与展示，判定口径与 pandas 一致；
/// - 原始数据文件永远只读，本服务不提供任何写回原始路径的入口；
/// - 清理只生成为用户指定的**新副本**，目标已存在时默认拒绝覆盖。
/// </summary>
public sealed class DataCleaningService
{
    private readonly Dictionary<string, DataCleaningReport> _cache = new(StringComparer.OrdinalIgnoreCase);

    public string? LastError { get; private set; }

    /// <summary>最近一次检测报告。</summary>
    public DataCleaningReport? Latest { get; private set; }

    /// <summary>检测完成时触发。</summary>
    public event EventHandler<DataCleaningReport>? Detected;

    public DataCleaningReport? Cached(string path) =>
        _cache.TryGetValue(Key(path), out var report) ? report : null;

    public void Clear(string? path = null)
    {
        if (path is null) _cache.Clear();
        else _cache.Remove(Key(path));
    }

    /// <summary>当前内存缓存条目数（供清理界面展示）。</summary>
    public int CachedEntryCount => _cache.Count;

    private static string Key(string path) => Path.GetFullPath(path);

    /// <summary>建议的清理副本路径：原文件名 + _clean，扩展名不变。</summary>
    public static string SuggestOutputPath(string path)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full) ?? "";
        var name = Path.GetFileNameWithoutExtension(full);
        var extension = Path.GetExtension(full);
        return Path.Combine(directory, $"{name}_clean{extension}");
    }

    /// <summary>
    /// 检测一个数据文件；output 为空表示只检测（不写出任何文件），
    /// output 非空时会把清理副本写到该路径（绝不写原始文件）。
    /// </summary>
    public async Task<DataCleaningReport> DetectAsync(
        string path,
        string? output,
        string pythonPath,
        bool dropDuplicateRows = true,
        bool dropEmptyColumns = true,
        bool dropConstantColumns = false,
        double missingThreshold = 0.5,
        double correlationThreshold = 0.8,
        bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        LastError = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("数据文件不存在。", path);
        if (!File.Exists(pythonPath))
            throw new FileNotFoundException("Python 解释器不存在。", pythonPath);
        if (!File.Exists(AppPaths.CleanDataScript))
            throw new FileNotFoundException($"缺少数据清理脚本：{AppPaths.CleanDataScript}");

        var request = new JsonObject
        {
            ["path"] = path,
            ["missingThreshold"] = missingThreshold,
            ["correlationThreshold"] = correlationThreshold,
            ["dropDuplicateRows"] = dropDuplicateRows,
            ["dropEmptyColumns"] = dropEmptyColumns,
            ["dropConstantColumns"] = dropConstantColumns,
            ["overwrite"] = overwrite
        };
        if (!string.IsNullOrWhiteSpace(output)) request["output"] = output;

        var requestPath = Path.Combine(AppPaths.Temp, $"clean-{Guid.NewGuid():N}.json");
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
            _cache[Key(path)] = report;
            Latest = report;
            Detected?.Invoke(this, report);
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
        process.StartInfo.ArgumentList.Add(AppPaths.CleanDataScript);
        process.StartInfo.ArgumentList.Add(requestPath);
        process.StartInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        process.StartInfo.Environment["PYTHONUTF8"] = "1";

        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // 终止整棵进程树并等到真正退出，再让 using 释放 Process 句柄。
            PythonProcessCleanup.CloseInput(process);
            await PythonProcessCleanup.KillTreeAndWaitAsync(process, 5000);
            throw new TimeoutException("数据清理超时。");
        }

        var stdout = (await outputTask).Trim();
        var stderr = (await errorTask).Trim();
        if (process.ExitCode != 0)
        {
            LastError = stderr;
            throw new InvalidDataException($"数据清理失败：{stderr}");
        }

        var jsonLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (jsonLine is null)
        {
            LastError = "数据清理没有返回结果。";
            throw new InvalidDataException(LastError);
        }
        return jsonLine;
    }

    private static DataCleaningReport Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var highMissing = new List<MissingColumnInfo>();
        if (root.TryGetProperty("highMissingColumns", out var missingArray)
            && missingArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in missingArray.EnumerateArray())
            {
                highMissing.Add(new MissingColumnInfo
                {
                    Name = ReadString(item, "name"),
                    MissingRatio = ReadDouble(item, "missingRatio") ?? 0
                });
            }
        }

        var pairs = new List<RedundantFieldPair>();
        if (root.TryGetProperty("redundantPairs", out var pairArray)
            && pairArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in pairArray.EnumerateArray())
            {
                pairs.Add(new RedundantFieldPair
                {
                    A = ReadString(item, "a"),
                    B = ReadString(item, "b"),
                    R = ReadDouble(item, "r") ?? 0,
                    Strength = ReadString(item, "strength")
                });
            }
        }

        var sample = new List<int>();
        if (root.TryGetProperty("duplicateRowSample", out var sampleArray)
            && sampleArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in sampleArray.EnumerateArray())
                if (item.TryGetInt32(out var index)) sample.Add(index);
        }

        return new DataCleaningReport
        {
            Path = ReadString(root, "path"),
            Output = root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.String
                ? output.GetString()
                : null,
            OriginalUnmodified = !root.TryGetProperty("originalUnmodified", out var unmodified)
                || unmodified.ValueKind != JsonValueKind.False,
            RowCount = ReadInt(root, "rowCount"),
            ColumnCount = ReadInt(root, "columnCount"),
            RowsAfter = root.TryGetProperty("rowsAfter", out var ra) && ra.TryGetInt32(out var raValue)
                ? raValue
                : ReadInt(root, "rowCount"),
            ColumnsAfter = root.TryGetProperty("columnsAfter", out var ca) && ca.TryGetInt32(out var caValue)
                ? caValue
                : ReadInt(root, "columnCount"),
            DuplicateRowCount = ReadInt(root, "duplicateRowCount"),
            DuplicateRowSample = sample,
            EmptyColumns = ReadStringArray(root, "emptyColumns"),
            ConstantColumns = ReadStringArray(root, "constantColumns"),
            MixedColumns = ReadStringArray(root, "mixedColumns"),
            HighMissingColumns = highMissing,
            RedundantPairs = pairs,
            DroppedDuplicateRows = ReadInt(root, "droppedDuplicateRows"),
            DroppedColumns = ReadStringArray(root, "droppedColumns"),
            MissingThreshold = ReadDouble(root, "missingThreshold") ?? 0.5,
            CorrelationThreshold = ReadDouble(root, "correlationThreshold") ?? 0.8,
            Issues = ReadStringArray(root, "issues")
        };
    }

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static int ReadInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var parsed) ? parsed : 0;

    private static double? ReadDouble(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var parsed)
            ? parsed
            : null;

    private static List<string> ReadStringArray(JsonElement element, string name)
    {
        var list = new List<string>();
        if (!element.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var text = item.GetString();
                if (!string.IsNullOrWhiteSpace(text)) list.Add(text!);
            }
        }
        return list;
    }
}
