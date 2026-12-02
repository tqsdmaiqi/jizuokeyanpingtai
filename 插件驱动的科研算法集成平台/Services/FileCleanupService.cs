using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Infrastructure;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>可清理条目的来源。判定只看「路径归属」，不靠文件名猜内容。</summary>
public enum CleanupKind
{
    /// <summary>Temp 根目录内的临时/中转文件。Temp 是本程序独占的缓存目录。</summary>
    TempFile,

    /// <summary>运行目录里超过保留天数的 run.log。</summary>
    ExpiredLog
}

public sealed class CleanupEntry
{
    public required string Path { get; init; }
    public required CleanupKind Kind { get; init; }
    public long Bytes { get; init; }
}

/// <summary>清理清单：删除前先给用户看条数与体积。</summary>
public sealed class CleanupPlan(IReadOnlyList<CleanupEntry> entries)
{
    public IReadOnlyList<CleanupEntry> Entries { get; } = entries;
    public int Count => Entries.Count;
    public long Bytes => Entries.Sum(x => x.Bytes);
    public int TempCount => Entries.Count(x => x.Kind == CleanupKind.TempFile);
    public int LogCount => Entries.Count(x => x.Kind == CleanupKind.ExpiredLog);
}

/// <summary>清理结果：删除数量与释放空间。</summary>
public sealed class CleanupOutcome
{
    public int Removed { get; init; }
    public int Failed { get; init; }
    public long Bytes { get; init; }
    public string Describe() => Failed == 0
        ? $"已删除 {Removed} 个文件，释放 {FileCleanupService.FormatSize(Bytes)}。"
        : $"已删除 {Removed} 个文件，释放 {FileCleanupService.FormatSize(Bytes)}，{Failed} 个被占用已跳过。";
}

/// <summary>磁盘占用的一行。</summary>
public sealed class UsageRow
{
    public string Name { get; init; } = "";
    public string Detail { get; init; } = "";
    public int Files { get; init; }
    public long Bytes { get; init; }
}

public sealed class DiskUsageReport
{
    public required IReadOnlyList<UsageRow> Rows { get; init; }
    public int TotalFiles => Rows.Sum(x => x.Files);
    public long TotalBytes => Rows.Sum(x => x.Bytes);
}

/// <summary>一个历史运行目录的占用信息（只能由用户勾选后删除）。</summary>
public sealed class RunDirectoryInfo
{
    public required string RunId { get; init; }
    public required string Directory { get; init; }
    public int Files { get; init; }
    public long Bytes { get; init; }
    public DateTime LastWrite { get; init; }
    public bool HasResult { get; init; }
    public bool Archived { get; init; }
}

/// <summary>
/// 文件冗余清理。清理范围用「路径归属」证明，不用文件名猜：
/// 1) Temp 根目录内的文件属于本程序缓存；
/// 2) 某个文件若被任何历史运行的 request.json 登记为输入，则视为用户原始数据，永不清理；
/// 3) 运行日志只认 &lt;Projects&gt;/&lt;项目&gt;/Runs/&lt;运行目录&gt;/run.log 这个固定落点，且要超过保留天数；
/// 4) 运行结果目录只在用户勾选后删除，本类不会自动清。
/// Plugins、Config、用户原始数据、正式结果与模型权重一律不在清理范围内。
/// </summary>
public sealed class FileCleanupService
{
    private const int DefaultRetentionDays = 30;
    private const int MinRetentionDays = 1;
    private const int MaxRetentionDays = 3650;

    public int LogRetentionDays { get; private set; } = DefaultRetentionDays;
    public string? LastError { get; private set; }

    private static string SettingsPath => Path.Combine(AppPaths.Config, "cleanup-settings.json");

    public FileCleanupService()
    {
        Load();
    }

    /// <summary>统计临时缓存 / 运行日志 / 运行结果三块的磁盘占用。</summary>
    public DiskUsageReport Scan()
    {
        var tempFiles = EnumerateFiles(AppPaths.Temp);
        var logFiles = RunDirectories()
            .Select(dir => Path.Combine(dir, "run.log"))
            .Where(File.Exists)
            .ToList();
        var logSet = new HashSet<string>(logFiles.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        var resultFiles = EnumerateFiles(AppPaths.Projects)
            .Where(path => !logSet.Contains(path))
            .ToList();

        var rows = new List<UsageRow>
        {
            new()
            {
                Name = "临时缓存",
                Detail = AppPaths.Temp,
                Files = tempFiles.Count,
                Bytes = Sum(tempFiles)
            },
            new()
            {
                Name = "运行日志",
                Detail = "各运行目录的 run.log",
                Files = logFiles.Count,
                Bytes = Sum(logFiles)
            },
            new()
            {
                Name = "运行结果",
                Detail = "Projects 下的历史运行（只统计，不自动清理）",
                Files = resultFiles.Count,
                Bytes = Sum(resultFiles)
            }
        };

        return new DiskUsageReport { Rows = rows };
    }

    /// <summary>列出本次可以安全删除的文件，供界面「先看预计释放空间、再执行」。</summary>
    public CleanupPlan Plan()
    {
        var userInputs = CollectUserInputs();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<CleanupEntry>();

        var tempRoot = Normalize(AppPaths.Temp);
        foreach (var file in EnumerateFiles(AppPaths.Temp))
        {
            // 归属校验一：必须真的落在 Temp 根目录内。
            if (!file.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)) continue;
            // 归属校验二：历史运行登记过的输入文件属于用户原始数据，绝不清理。
            if (userInputs.Contains(file)) continue;
            if (!seen.Add(file)) continue;
            entries.Add(new CleanupEntry { Path = file, Kind = CleanupKind.TempFile, Bytes = Length(file) });
        }

        var cutoff = DateTime.Now.AddDays(-Math.Clamp(LogRetentionDays, MinRetentionDays, MaxRetentionDays));
        foreach (var run in RunDirectories())
        {
            var log = Path.GetFullPath(Path.Combine(run, "run.log"));
            if (!File.Exists(log)) continue;
            DateTime stamp;
            try { stamp = File.GetLastWriteTime(log); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (stamp >= cutoff) continue;
            if (!seen.Add(log)) continue;
            entries.Add(new CleanupEntry { Path = log, Kind = CleanupKind.ExpiredLog, Bytes = Length(log) });
        }

        return new CleanupPlan(entries);
    }

    /// <summary>按清单逐个删除，删不掉的只计数跳过。</summary>
    public CleanupOutcome Execute(CleanupPlan plan)
    {
        var removed = 0;
        var failed = 0;
        long bytes = 0;
        foreach (var entry in plan.Entries)
        {
            try
            {
                var size = new FileInfo(entry.Path).Length;
                File.Delete(entry.Path);
                removed++;
                bytes += size;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }
        return new CleanupOutcome { Removed = removed, Failed = failed, Bytes = bytes };
    }

    /// <summary>列出所有历史运行目录及其占用。</summary>
    public IReadOnlyList<RunDirectoryInfo> ListRuns()
    {
        var list = new List<RunDirectoryInfo>();
        foreach (var directory in RunDirectories())
        {
            var files = EnumerateFiles(directory);
            DateTime stamp;
            try { stamp = Directory.GetLastWriteTime(directory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { stamp = DateTime.MinValue; }

            list.Add(new RunDirectoryInfo
            {
                RunId = Path.GetFileName(directory),
                Directory = directory,
                Files = files.Count,
                Bytes = Sum(files),
                LastWrite = stamp,
                HasResult = File.Exists(Path.Combine(directory, "result.json")),
                Archived = RunManagerService.IsArchived(directory)
            });
        }
        return list.OrderByDescending(x => x.LastWrite).ToList();
    }

    /// <summary>
    /// 删除用户明确勾选的运行结果目录。
    /// 只接受 ListRuns() 能列出来的目录（即 &lt;Projects&gt;/&lt;项目&gt;/Runs/&lt;运行目录&gt;），别的路径一律拒绝。
    /// </summary>
    public int DeleteRuns(IEnumerable<string> directories)
    {
        var allowed = new HashSet<string>(RunDirectories(), StringComparer.OrdinalIgnoreCase);
        var removed = 0;
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            string full;
            try { full = Path.GetFullPath(directory); }
            catch { continue; }
            if (!allowed.Contains(full)) continue;
            try
            {
                Directory.Delete(full, true);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LastError = ex.Message;
            }
        }
        return removed;
    }

    public void SaveRetentionDays(int days)
    {
        LogRetentionDays = Math.Clamp(days, MinRetentionDays, MaxRetentionDays);
        try
        {
            var node = new JsonObject { ["logRetentionDays"] = LogRetentionDays };
            var temp = SettingsPath + ".tmp";
            File.WriteAllText(temp, node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(temp, SettingsPath, true);
        }
        catch (Exception ex)
        {
            LastError = $"保存清理设置失败：{ex.Message}";
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var root = JsonNode.Parse(File.ReadAllText(SettingsPath)) as JsonObject;
            var value = root?["logRetentionDays"]?.GetValue<int>() ?? DefaultRetentionDays;
            LogRetentionDays = Math.Clamp(value, MinRetentionDays, MaxRetentionDays);
        }
        catch
        {
            LogRetentionDays = DefaultRetentionDays;
        }
    }

    /// <summary>收集所有历史运行登记过的输入文件（用户原始数据）。</summary>
    private HashSet<string> CollectUserInputs()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try { set.Add(Path.GetFullPath(path)); } catch { }
        }

        foreach (var run in RunDirectories())
        {
            var requestPath = Path.Combine(run, "request.json");
            if (!File.Exists(requestPath)) continue;
            try
            {
                var root = JsonNode.Parse(File.ReadAllText(requestPath)) as JsonObject;
                if (root?["inputSnapshots"] is JsonArray snapshots)
                {
                    foreach (var node in snapshots.OfType<JsonObject>())
                        Add(node["path"]?.GetValue<string>());
                }
                else if (root?["inputs"] is JsonObject inputs)
                {
                    foreach (var pair in inputs)
                        if (pair.Value is JsonObject input) Add(input["path"]?.GetValue<string>());
                }
            }
            catch
            {
                // 请求文件损坏时忽略该次运行，不影响其它判断。
            }
        }
        return set;
    }

    /// <summary>枚举 &lt;Projects&gt;/&lt;项目&gt;/Runs/&lt;运行目录&gt;。运行目录只由这里产生，别处不接受。</summary>
    private static IEnumerable<string> RunDirectories()
    {
        if (!Directory.Exists(AppPaths.Projects)) yield break;
        foreach (var project in SafeDirectories(AppPaths.Projects))
        {
            var runsRoot = Path.Combine(project, "Runs");
            if (!Directory.Exists(runsRoot)) continue;
            foreach (var run in SafeDirectories(runsRoot)) yield return Path.GetFullPath(run);
        }
    }

    private static List<string> SafeDirectories(string directory)
    {
        try { return Directory.GetDirectories(directory).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new List<string>(); }
    }

    private static List<string> EnumerateFiles(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return new List<string>();
        try
        {
            return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(Path.GetFullPath)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new List<string>();
        }
    }

    private static long Sum(IEnumerable<string> files)
    {
        long bytes = 0;
        foreach (var file in files)
        {
            try { bytes += new FileInfo(file).Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return bytes;
    }

    private static long Length(string file)
    {
        try { return new FileInfo(file).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static string Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
        }
        catch
        {
            return path;
        }
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.0} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.00} GB";
    }
}
