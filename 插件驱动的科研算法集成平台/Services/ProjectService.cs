using System.IO;
using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Infrastructure;

namespace 插件驱动的科研算法集成平台.Services;

public sealed class ProjectService
{
    private const string DefaultProjectName = "默认项目";

    public string CurrentProject { get; private set; } = DefaultProjectName;
    public string? LastError { get; private set; }

    public ProjectService()
    {
        Directory.CreateDirectory(AppPaths.Projects);
        var projects = RefreshProjects();
        var saved = ReadSavedProject();
        CurrentProject = projects.Contains(saved ?? "", StringComparer.OrdinalIgnoreCase)
            ? projects.First(x => string.Equals(x, saved, StringComparison.OrdinalIgnoreCase))
            : projects.FirstOrDefault() ?? DefaultProjectName;
        EnsureProject(CurrentProject);
    }

    public string CurrentProjectDirectory => Path.Combine(AppPaths.Projects, CurrentProject);
    public string CurrentRunsDirectory => Path.Combine(CurrentProjectDirectory, "Runs");

    public IReadOnlyList<string> RefreshProjects()
    {
        Directory.CreateDirectory(AppPaths.Projects);
        var projects = Directory.GetDirectories(AppPaths.Projects)
            .Select(Path.GetFileName)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!)
            .OrderBy(x => x, StringComparer.CurrentCulture)
            .ToList();
        if (!projects.Contains(DefaultProjectName))
        {
            EnsureProject(DefaultProjectName);
            projects.Insert(0, DefaultProjectName);
        }
        return projects;
    }

    public void SetCurrent(string projectName)
    {
        if (!Directory.Exists(Path.Combine(AppPaths.Projects, projectName))
            && !string.Equals(projectName, DefaultProjectName, StringComparison.Ordinal))
        {
            throw new DirectoryNotFoundException($"项目不存在：{projectName}");
        }
        CurrentProject = projectName;
        EnsureProject(projectName);
        SaveCurrentProject();
    }

    public string CreateProject(string rawName)
    {
        var name = rawName.Trim();
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("项目名称不能为空。");
        if (name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\'))
            throw new ArgumentException("项目名称包含非法字符。");
        var directory = Path.Combine(AppPaths.Projects, name);
        if (Directory.Exists(directory)) throw new InvalidOperationException("同名项目已存在。");

        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(Path.Combine(directory, "Runs"));
        CurrentProject = name;
        SaveCurrentProject();
        return name;
    }

    public void EnsureProject(string projectName)
    {
        var directory = Path.Combine(AppPaths.Projects, projectName);
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(Path.Combine(directory, "Runs"));
    }

    private string? ReadSavedProject()
    {
        try
        {
            if (!File.Exists(AppPaths.AppStateFile)) return null;
            var root = JsonNode.Parse(File.ReadAllText(AppPaths.AppStateFile)) as JsonObject;
            return root?["currentProject"]?.GetValue<string>();
        }
        catch
        {
            return null;
        }
    }

    private void SaveCurrentProject()
    {
        try
        {
            var root = new JsonObject { ["currentProject"] = CurrentProject };
            var temp = AppPaths.AppStateFile + ".tmp";
            File.WriteAllText(temp, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, AppPaths.AppStateFile, true);
        }
        catch (Exception ex)
        {
            LastError = $"保存当前项目失败：{ex.Message}";
        }
    }
}
