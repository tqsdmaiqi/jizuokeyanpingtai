using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using 插件驱动的科研算法集成平台.Infrastructure;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>
/// 运行事件。RunId 由插件输出携带，界面据此丢弃过期任务的事件。
/// </summary>
public sealed record PythonEvent(string Type, string? Message, int? Percent, JsonElement? Data, string? RunId = null);

public sealed class PythonRunHandle : IDisposable, IAsyncDisposable
{
    private readonly Process _process;
    private readonly Action<PythonEvent> _callback;
    private readonly TaskCompletionSource<int> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _stdoutTask;
    private readonly Task _stderrTask;
    private readonly int _processId;
    private int _cancelRequested;
    private int _disposed;
    private int _resourceReleased;

    public string ResultJsonText { get; private set; } = "";
    public int ExitCode { get; private set; }
    public Task<int> Completion => _completion.Task;
    /// <summary>子进程 PID，便于日志与残留排查。</summary>
    public int ProcessId => _processId;
    /// <summary>子进程是否已经真正退出（资源清理的判定依据，不是“已请求终止”）。</summary>
    public bool HasExited
    {
        get
        {
            try { return _process.HasExited; } catch { return true; }
        }
    }

    internal PythonRunHandle(Process process, Action<PythonEvent> callback)
    {
        _process = process;
        _callback = callback;
        _processId = process.Id;
        // 登记到进程表：软件异常退出时仍能按 PID + 启动时间找回并清理。
        PythonProcessRegistry.Register(process, "插件算法运行");
        _stdoutTask = ReadStdoutAsync();
        _stderrTask = ReadStderrAsync();
        _ = WaitForExitAsync();
    }

    public async Task CancelAsync()
    {
        if (Interlocked.Exchange(ref _cancelRequested, 1) == 1) return;
        try
        {
            await _process.StandardInput.WriteLineAsync("cancel");
            await _process.StandardInput.FlushAsync();
        }
        catch
        {
            // 进程可能已经退出。
        }

        // 先给插件一次协作退出的机会，超时后终止整棵进程树并等它真正退出。
        var completed = await Task.WhenAny(_completion.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        if (completed != _completion.Task)
        {
            KillNow();
            await WaitExitAsync(TimeSpan.FromSeconds(5));
        }
    }

    public void KillNow()
    {
        // 关闭写端管道：子进程的 stdin 读到 EOF，读线程可以正常结束。
        PythonProcessCleanup.CloseInput(_process);
        PythonProcessCleanup.KillTreeAndWait(_process);
    }

    /// <summary>等待进程真正退出；超时返回 false，不抛异常。</summary>
    public async Task<bool> WaitExitAsync(TimeSpan timeout)
    {
        var completed = await Task.WhenAny(_completion.Task, Task.Delay(timeout));
        return completed == _completion.Task;
    }

    private async Task ReadStdoutAsync()
    {
        try
        {
            while (true)
            {
                var line = await _process.StandardOutput.ReadLineAsync();
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                HandleLine(line);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SafeCallback(new PythonEvent("stderr", $"读取 stdout 失败：{ex.Message}", null, null));
        }
    }

    private async Task ReadStderrAsync()
    {
        try
        {
            while (true)
            {
                var line = await _process.StandardError.ReadLineAsync();
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                SafeCallback(new PythonEvent("stderr", line, null, null));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SafeCallback(new PythonEvent("stderr", $"读取 stderr 失败：{ex.Message}", null, null));
        }
    }

    private void HandleLine(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var type = root.TryGetProperty("type", out var typeNode) && typeNode.ValueKind == JsonValueKind.String
                ? typeNode.GetString() ?? "log"
                : "log";
            var message = root.TryGetProperty("message", out var messageNode) && messageNode.ValueKind == JsonValueKind.String
                ? messageNode.GetString()
                : null;
            int? percent = null;
            if (root.TryGetProperty("percent", out var percentNode) && percentNode.ValueKind == JsonValueKind.Number)
                percent = (int)Math.Round(percentNode.GetDouble());
            var runId = root.TryGetProperty("runId", out var runIdNode) && runIdNode.ValueKind == JsonValueKind.String
                ? runIdNode.GetString()
                : null;

            if (type == "result") ResultJsonText = line;
            SafeCallback(new PythonEvent(type, message, percent, root.Clone(), runId));
        }
        catch (JsonException)
        {
            SafeCallback(new PythonEvent("stderr", $"插件输出了非 JSONL 内容：{line}", null, null));
        }
    }

    private void SafeCallback(PythonEvent evt)
    {
        try { _callback(evt); } catch { }
    }

    private async Task WaitForExitAsync()
    {
        try
        {
            await _process.WaitForExitAsync();
            ExitCode = _process.ExitCode;
            try { await Task.WhenAll(_stdoutTask, _stderrTask); } catch { }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SafeCallback(new PythonEvent("stderr", $"等待进程退出失败：{ex.Message}", null, null));
        }
        finally
        {
            // 进程已确认退出（或已无法等待）：先出册，再放行等待者。
            PythonProcessRegistry.Unregister(_processId);
            _completion.TrySetResult(ExitCode);
        }
    }

    /// <summary>
    /// 释放本次运行占用的进程资源：关闭 stdin、必要时终止整棵进程树，
    /// 等进程真正退出后再 Dispose。等不到退出就不释放句柄，避免留下僵尸进程。
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        ReleaseProcess(waitForExit: true);
        _process.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try
        {
            PythonProcessCleanup.CloseInput(_process);
            if (!HasExited)
            {
                await PythonProcessCleanup.KillTreeAndWaitAsync(_process, 5000);
            }
            await WaitExitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            PythonProcessRegistry.Unregister(_processId);
            _process.Dispose();
        }
    }

    private void ReleaseProcess(bool waitForExit)
    {
        if (Interlocked.Exchange(ref _resourceReleased, 1) == 1) return;
        PythonProcessCleanup.CloseInput(_process);
        if (!HasExited) PythonProcessCleanup.KillTreeAndWait(_process, 5000);
        else if (waitForExit) PythonProcessCleanup.KillTreeAndWait(_process, 1000);
        PythonProcessRegistry.Unregister(_processId);
    }
}

public sealed class PythonRunnerService
{
    public PythonRunHandle Start(PluginEntry plugin, PythonEnvironment environment, string requestPath, Action<PythonEvent> callback)
    {
        if (!File.Exists(AppPaths.RunnerScript))
            throw new FileNotFoundException($"缺少统一运行器：{AppPaths.RunnerScript}");
        if (!File.Exists(environment.Python))
            throw new FileNotFoundException($"Python 解释器不存在：{environment.Python}");
        if (!File.Exists(requestPath))
            throw new FileNotFoundException($"请求文件不存在：{requestPath}");

        var startInfo = new ProcessStartInfo
        {
            FileName = environment.Python,
            WorkingDirectory = AppPaths.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // 写端不能带 BOM：否则 Python 收到的是 "\ufeffcancel"，取消指令永远匹配不上。
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-u");
        startInfo.ArgumentList.Add(AppPaths.RunnerScript);
        startInfo.ArgumentList.Add("--request");
        startInfo.ArgumentList.Add(requestPath);
        startInfo.ArgumentList.Add("--plugin-dir");
        startInfo.ArgumentList.Add(plugin.Directory);
        startInfo.Environment["PYTHONUNBUFFERED"] = "1";
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONUTF8"] = "1";

        var process = new Process { StartInfo = startInfo };
        process.Start();
        // 句柄构造时即登记到全局进程表，保证任何时刻都能找回本程序启动的子进程。
        return new PythonRunHandle(process, callback);
    }
}
