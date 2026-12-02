using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Sdk;

/// <summary>插件基本身份信息，供自定义界面显示。</summary>
public sealed class PluginInfo
{
    public string Id { get; init; } = "";
    public string AlgorithmId { get; init; } = "";
    public string CapabilityId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string Description { get; init; } = "";
    public string Category { get; init; } = "";
    public string EnvironmentId { get; init; } = "";
}

/// <summary>一个输入项的取值。基座负责把它写进 request.json 的 inputs。</summary>
public sealed class PluginInputValue
{
    /// <summary>选中的文件或目录路径。</summary>
    public string Path { get; set; } = "";
    /// <summary>扩展名，基座会自动补，插件一般不用填。</summary>
    public string? Format { get; set; }
    /// <summary>命中的输入模板标识，例如 builtin.tabular。</summary>
    public string? Template { get; set; }
    /// <summary>仅表格模板使用：目标列。</summary>
    public string? Target { get; set; }
    /// <summary>仅表格模板使用：特征列。</summary>
    public List<string> Features { get; } = new();
}

/// <summary>插件界面提交的一次运行请求。</summary>
public sealed class PluginInvocation
{
    /// <summary>输入取值，键为 plugin.json 中输入的 id（缺省为 name）。</summary>
    public Dictionary<string, PluginInputValue> Inputs { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>参数取值，直接进 request.json 的 parameters。</summary>
    public JsonObject Parameters { get; } = new();
}

/// <summary>一次运行的结果摘要，交给插件界面自行展示。</summary>
public sealed class PluginRunOutcome
{
    public string Status { get; init; } = "";
    public string Summary { get; init; } = "";
    public string? RunId { get; init; }
    public string? RunDirectory { get; init; }
    /// <summary>完整的结构化结果（指标 / 表格 / 文件），可能为 null。</summary>
    public PluginRunResult? Result { get; init; }
    /// <summary>失败时的具体错误文本。</summary>
    public string? Error { get; init; }

    public bool IsSuccess => string.Equals(Status, "success", StringComparison.OrdinalIgnoreCase);
}

/// <summary>进度通知。</summary>
public sealed class PluginProgress
{
    public double Percent { get; init; }
    public string? Message { get; init; }
}

/// <summary>
/// 基座提供给插件界面的上下文。
/// 关键约束：插件界面不得自己创建 Python 进程或 Runner，
/// 一切运行都经这里转交基座已有的运行服务。
/// </summary>
public interface IPluginContext
{
    /// <summary>插件基本信息。</summary>
    PluginInfo Plugin { get; }

    /// <summary>基座已注册的输入模板，供插件界面提示与按模板选择文件。</summary>
    IReadOnlyList<InputTemplateDefinition> InputTemplates { get; }

    /// <summary>是否有任务正在运行。</summary>
    bool IsRunning { get; }

    /// <summary>最近一次运行结果。</summary>
    PluginRunOutcome? LastOutcome { get; }

    /// <summary>基座日志（含 Python 的 stdout/stderr）。</summary>
    event EventHandler<string>? LogReceived;

    /// <summary>运行进度。</summary>
    event EventHandler<PluginProgress>? ProgressChanged;

    /// <summary>运行结束。</summary>
    event EventHandler<PluginRunOutcome>? RunCompleted;

    /// <summary>弹出文件选择框；取消返回 null。</summary>
    string? PickFile(string title, IReadOnlyList<string>? extensions);

    /// <summary>弹出目录选择框；取消返回 null。</summary>
    string? PickFolder(string title);

    /// <summary>经基座统一运行服务执行插件，不会新建 Python 进程池。</summary>
    Task<PluginRunOutcome> RunAsync(PluginInvocation invocation, CancellationToken cancellationToken = default);

    /// <summary>取消当前运行。</summary>
    Task CancelAsync();

    /// <summary>在基座内容区域打开一个子页面（入栈）。</summary>
    void NavigateTo(string title, FrameworkElement view);

    /// <summary>返回上一级；已在插件首页时回到算法库。</summary>
    void GoBack();

    /// <summary>返回算法库主页。</summary>
    void GoHome();
}
