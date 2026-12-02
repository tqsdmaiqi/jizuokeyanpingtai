using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using 插件驱动的科研算法集成平台.Infrastructure;

namespace 插件驱动的科研算法集成平台.Services;

public sealed class PythonEnvironment
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Python { get; set; } = "";
    public string Description { get; set; } = "";
}

public sealed class EnvironmentConfig
{
    public List<PythonEnvironment> Environments { get; set; } = new();
}

public sealed class EnvironmentService
{
    private readonly Dictionary<string, string> _versionCache = new(StringComparer.OrdinalIgnoreCase);
    private List<PythonEnvironment> _environments = new();

    public IReadOnlyList<PythonEnvironment> Environments => _environments;
    public string? LastError { get; private set; }
    public string ConfigPath => Path.Combine(AppPaths.Config, "python-environments.json");

    public void Reload()
    {
        _versionCache.Clear();
        _environments = new List<PythonEnvironment>();
        LastError = null;

        if (!File.Exists(ConfigPath))
        {
            LastError = "未找到 Config/python-environments.json。";
            return;
        }

        try
        {
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            };
            var config = JsonSerializer.Deserialize<EnvironmentConfig>(File.ReadAllText(ConfigPath), options);
            if (config?.Environments is null || config.Environments.Count == 0)
            {
                LastError = "python-environments.json 中没有环境定义。";
                return;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var environment in config.Environments)
            {
                if (string.IsNullOrWhiteSpace(environment.Id) || string.IsNullOrWhiteSpace(environment.Python))
                {
                    LastError = "环境条目缺少 id 或 python。";
                    continue;
                }
                if (!seen.Add(environment.Id))
                {
                    LastError = $"环境 id 重复：{environment.Id}";
                    continue;
                }
                environment.Name = string.IsNullOrWhiteSpace(environment.Name) ? environment.Id : environment.Name;
                _environments.Add(environment);
            }
        }
        catch (Exception ex)
        {
            LastError = $"读取环境配置失败：{ex.Message}";
        }
    }

    public void SetInterpreter(string environmentId, string python)
    {
        if (!File.Exists(python)) throw new FileNotFoundException("解释器不存在", python);
        var environment = Get(environmentId);
        if (environment is null) { environment = new PythonEnvironment { Id = environmentId, Name = environmentId }; _environments.Add(environment); }
        environment.Python = Path.GetFullPath(python);
        Directory.CreateDirectory(AppPaths.Config);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(new EnvironmentConfig { Environments = _environments }, new JsonSerializerOptions { WriteIndented = true }));
        _versionCache.Clear();
    }

    public PythonEnvironment? Get(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return _environments.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<string?> GetVersionAsync(string environmentId)
    {
        if (_versionCache.TryGetValue(environmentId, out var cached)) return cached;
        var environment = Get(environmentId);
        if (environment is null || !File.Exists(environment.Python)) return null;

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = environment.Python,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };
        process.StartInfo.ArgumentList.Add("--version");

        try
        {
            process.Start();
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            var exitTask = process.WaitForExitAsync();
            if (await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(8))) != exitTask)
            {
                PythonProcessCleanup.CloseInput(process);
                await PythonProcessCleanup.KillTreeAndWaitAsync(process, 3000);
                return null;
            }
            await Task.WhenAll(outputTask, errorTask);
            var text = (outputTask.Result + " " + errorTask.Result).Trim();
            var version = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            if (!string.IsNullOrWhiteSpace(version))
            {
                _versionCache[environmentId] = version;
            }
            return version;
        }
        catch (Exception ex)
        {
            LastError = $"无法启动 Python：{ex.Message}";
            return null;
        }
    }
}
