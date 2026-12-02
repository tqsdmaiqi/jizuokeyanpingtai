using System.IO;

namespace 插件驱动的科研算法集成平台.Infrastructure;

/// <summary>文件的角色分类。清理策略完全由角色决定，不靠目录名猜。</summary>
public enum FileRole
{
    /// <summary>临时文件：本次任务为传参/中转产生，任务结束即无价值，可自动删除。</summary>
    Scratch,

    /// <summary>中间文件：运行过程中的数据，删掉会导致无法复现或无法查看，不自动删除。</summary>
    Intermediate,

    /// <summary>正式运行结果：用户资产（结果表、图表、模型权重、日志），永不自动删除。</summary>
    FormalResult
}

/// <summary>
/// 临时文件判定与清理策略。
/// 原则：只清理能证明「本次任务产生 + 已经不再使用」的 Scratch 文件；
/// 任何一步判断不确定，就一律不删。
/// </summary>
public static class TempFilePolicy
{
    /// <summary>中转文件统一后缀（本次任务专用，写完后会被原子改名）。</summary>
    public const string ScratchSuffix = ".tmp";

    /// <summary>按路径判定文件角色。</summary>
    public static FileRole Classify(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return FileRole.FormalResult;
        if (path.EndsWith(ScratchSuffix, StringComparison.OrdinalIgnoreCase)) return FileRole.Scratch;

        var temp = Normalize(AppPaths.Temp);
        var full = Normalize(path);
        if (full.StartsWith(temp, StringComparison.OrdinalIgnoreCase)) return FileRole.Scratch;

        // 运行目录里的正式产物：result.json / parameters.json / request.json / run.log / artifacts/**。
        // 模型权重（*.joblib 等）属于用户资产，按正式结果对待。
        return FileRole.FormalResult;
    }

    /// <summary>是否允许自动删除。只有 Scratch 角色允许。</summary>
    public static bool IsSafeToDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (!File.Exists(path)) return false;
        return Classify(path) == FileRole.Scratch;
    }

    /// <summary>
    /// 清理某次运行目录下遗留的中转文件（如写 result.json 时中断留下的 result.json.tmp）。
    /// 只删 <c>*.tmp</c>，不递归删除其它任何文件，不触碰 artifacts 里的正式产物。
    /// </summary>
    public static int CleanScratch(string? directory, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return 0;
        var removed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*" + ScratchSuffix, SearchOption.AllDirectories))
            {
                if (!IsSafeToDelete(file)) continue;
                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log?.Invoke($"临时文件删除失败（已跳过）：{Path.GetFileName(file)}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"临时文件扫描失败（已跳过）：{ex.Message}");
        }

        if (removed > 0) log?.Invoke($"已清理中转文件 {removed} 个。");
        return removed;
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
}
