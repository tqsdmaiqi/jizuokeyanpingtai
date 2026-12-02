using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Infrastructure;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>
/// 平台级相关性分析：在选定数据文件与候选属性后，先算一次相关性，
/// 让用户据此挑选响应明显的属性，再进入建模。
/// 计算逻辑全部在 Python/correlation_analysis.py，这里只负责调用与解析。
/// </summary>
public sealed class CorrelationService
{
    public string? LastError { get; private set; }

    public async Task<JsonObject> AnalyzeAsync(
        string path,
        string target,
        IReadOnlyList<string> features,
        string method,
        string pythonPath,
        CancellationToken cancellationToken = default)
    {
        LastError = null;
        if (!File.Exists(path)) throw new FileNotFoundException("数据文件不存在。", path);
        if (!File.Exists(pythonPath)) throw new FileNotFoundException("Python 解释器不存在。", pythonPath);
        if (!File.Exists(AppPaths.CorrelationScript))
            throw new FileNotFoundException($"缺少相关性分析脚本：{AppPaths.CorrelationScript}");

        var requestPath = Path.Combine(AppPaths.Temp, $"correlation-{Guid.NewGuid():N}.json");
        var request = new JsonObject
        {
            ["path"] = path,
            ["target"] = target,
            ["method"] = method,
            ["features"] = new JsonArray(features.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray())
        };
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
            process.StartInfo.ArgumentList.Add(AppPaths.CorrelationScript);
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
                throw new TimeoutException("相关性分析超时。");
            }

            var stdout = (await outputTask).Trim();
            var stderr = (await errorTask).Trim();
            if (process.ExitCode != 0)
            {
                LastError = stderr;
                throw new InvalidDataException($"相关性分析失败：{stderr}");
            }

            var jsonLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (jsonLine is null) throw new InvalidDataException("相关性分析没有返回结果。");

            return JsonNode.Parse(jsonLine) as JsonObject
                   ?? throw new InvalidDataException("相关性分析结果格式不正确。");
        }
        finally
        {
            try { File.Delete(requestPath); } catch { }
        }
    }
}
