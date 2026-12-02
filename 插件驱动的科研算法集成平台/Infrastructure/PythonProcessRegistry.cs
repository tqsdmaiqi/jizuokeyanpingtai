using System.Collections.Concurrent;
using System.Diagnostics;

namespace 插件驱动的科研算法集成平台.Infrastructure;

/// <summary>
/// 本程序启动过的 Python 进程登记表。
/// 只登记“自己启动”的进程，软件退出时按 PID + 启动时间双重校验后终止，
/// 绝不按 python.exe 进程名批量结束，避免误杀其他软件启动的解释器。
/// </summary>
public static class PythonProcessRegistry
{
    private sealed record Entry(int ProcessId, DateTime StartTimeUtc, string Purpose);

    private static readonly ConcurrentDictionary<int, Entry> Entries = new();

    /// <summary>当前仍在册（尚未确认退出）的进程数量。</summary>
    public static int Count => Entries.Count;

    public static IReadOnlyList<(int ProcessId, string Purpose)> Snapshot() =>
        Entries.Values.OrderBy(x => x.ProcessId).Select(x => (x.ProcessId, x.Purpose)).ToList();

    /// <summary>
    /// 登记一个刚启动的进程。拿不到启动时间就无法做 PID 复用校验，此时不登记。
    /// </summary>
    public static bool Register(Process process, string purpose)
    {
        try
        {
            var started = process.StartTime.ToUniversalTime();
            Entries[process.Id] = new Entry(process.Id, started, purpose);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    public static void Unregister(int processId) => Entries.TryRemove(processId, out _);

    /// <summary>
    /// 终止本程序启动且仍在运行的 Python 进程（含整棵子进程树）。返回实际终止的数量。
    /// 已退出或 PID 已被系统复用的进程只会被移出登记表，不会被结束。
    /// </summary>
    public static int KillAllOwned(Action<string>? log = null)
    {
        var killed = 0;
        foreach (var entry in Entries.Values.ToList())
        {
            if (KillOne(entry, log)) killed++;
            Entries.TryRemove(entry.ProcessId, out _);
        }
        return killed;
    }

    private static bool KillOne(Entry entry, Action<string>? log)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(entry.ProcessId);
        }
        catch (ArgumentException)
        {
            return false; // 进程已经自己退出了。
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        try
        {
            if (process.HasExited) return false;

            // PID 会被系统复用：启动时间对不上，说明它不是我们启动的那个进程。
            var started = process.StartTime.ToUniversalTime();
            if (Math.Abs((started - entry.StartTimeUtc).TotalSeconds) > 1)
            {
                log?.Invoke($"跳过 PID {entry.ProcessId}：启动时间不一致，判定为其他进程（{entry.Purpose}）。");
                return false;
            }

            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
            log?.Invoke($"已终止残留 Python 进程 PID {entry.ProcessId}（{entry.Purpose}）。");
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            log?.Invoke($"终止 PID {entry.ProcessId} 失败：{ex.Message}");
            return false;
        }
        finally
        {
            process.Dispose();
        }
    }
}

/// <summary>
/// Python 进程收尾的公共动作：关闭 stdin（让子进程读到 EOF）、终止整棵进程树，
/// 并等到进程真正退出之后再释放 Process 句柄。
/// </summary>
public static class PythonProcessCleanup
{
    /// <summary>关闭写端管道，释放 FileStream 句柄。</summary>
    public static void CloseInput(Process process)
    {
        try { process.StandardInput?.Close(); } catch { }
    }

    /// <summary>同步版本：终止进程树并等待真正退出（等待有上限，不会无限阻塞）。</summary>
    public static void KillTreeAndWait(Process process, int timeoutMilliseconds = 5000)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // 进程已退出或无权结束，保持静默。
        }

        try { process.WaitForExit(timeoutMilliseconds); } catch { }
    }

    /// <summary>异步版本：终止进程树并等待真正退出（等待有上限）。</summary>
    public static async Task KillTreeAndWaitAsync(Process process, int timeoutMilliseconds = 5000)
    {
        try
        {
            if (process.HasExited) return;
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(timeoutMilliseconds);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // 超时或进程已回收。
        }
    }
}
