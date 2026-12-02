using System.IO;

namespace 插件驱动的科研算法集成平台.Infrastructure;

/// <summary>
/// 运行时资源根目录解析。开发态从 bin 向上找到仓库根；发布态允许通过
/// SCIPLATFORM_HOME 环境变量指定，否则回落到可执行文件目录。
/// </summary>
public static class AppPaths
{
    public static string Root { get; } = ResolveRoot();

    public static string Plugins => Path.Combine(Root, "Plugins");
    public static string Config => Path.Combine(Root, "Config");
    public static string Python => Path.Combine(Root, "Python");
    public static string Projects => Path.Combine(Root, "Projects");
    public static string Temp => Path.Combine(Root, "Temp");
    public static string Legacy => Path.Combine(Root, "Legacy");
    public static string RunnerScript => Path.Combine(Python, "runner.py");
    public static string TableInspectorScript => Path.Combine(Python, "inspect_table.py");
    public static string CorrelationScript => Path.Combine(Python, "analyze_correlation.py");
    public static string DataAnalysisScript => Path.Combine(Python, "analyze_data.py");
    public static string CleanDataScript => Path.Combine(Python, "clean_data.py");
    public static string ExportXlsxScript => Path.Combine(Python, "export_xlsx.py");
    public static string AppStateFile => Path.Combine(Config, "app-state.json");
    public static string CapabilitiesFile => Path.Combine(Config, "capabilities.json");

    public static void EnsureDirectories()
    {
        foreach (var path in new[] { Plugins, Config, Python, Projects, Temp })
        {
            Directory.CreateDirectory(path);
        }
    }

    private static string ResolveRoot()
    {
        var configured = Environment.GetEnvironmentVariable("SCIPLATFORM_HOME");
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
        {
            return Path.GetFullPath(configured);
        }

        var current = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && current is not null; i++, current = current.Parent)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "Plugins")) &&
                Directory.Exists(Path.Combine(current.FullName, "Python")))
            {
                return current.FullName;
            }
        }

        return AppContext.BaseDirectory;
    }
}
