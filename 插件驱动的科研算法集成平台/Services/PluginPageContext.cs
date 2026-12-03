using System.Windows;
using 插件驱动的科研算法集成平台.Models;
using 插件驱动的科研算法集成平台.Sdk;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>
/// 基座侧的一组回调，把 MainWindow 已有的能力转交给插件界面。
/// 用委托而不是让插件界面直接持有 MainWindow，避免插件反向依赖基座全部实现细节。
/// </summary>
public sealed class PluginHostBridge
{
    public required PluginEntry Plugin { get; init; }
    public required IReadOnlyList<InputTemplateDefinition> Templates { get; init; }
    public required Func<bool> IsRunningFunc { get; init; }
    public required Func<PluginRunOutcome?> LastOutcomeFunc { get; init; }
    public required Func<PluginInvocation, CancellationToken, Task<PluginRunOutcome>> ExecuteFunc { get; init; }
    public required Func<Task> CancelFunc { get; init; }
    public required Action<string, FrameworkElement> NavigateAction { get; init; }
    public required Action GoBackAction { get; init; }
    public required Action GoHomeAction { get; init; }
    public required Func<string, IReadOnlyList<string>?, string?> PickFileFunc { get; init; }
    public required Func<string, string?> PickFolderFunc { get; init; }
    /// <summary>参数优化能力描述。由基座按 plugin.json 的 optimization 声明计算。</summary>
    public required Func<PluginOptimizationInfo> OptimizationInfoFunc { get; init; }
    /// <summary>生成优化请求（含试验清单）。缺省时说明该插件不支持优化。</summary>
    public required Func<string, string, string, int, int, PluginOptimizationPlan> BuildOptimizationPlanFunc { get; init; }
}

/// <summary>
/// IPluginContext 的唯一实现。所有运行都转交基座统一的运行管线，
/// 这里不创建任何 Python 进程、不创建任何窗口。
/// </summary>
public sealed class PluginPageContext : IPluginContext
{
    private readonly PluginHostBridge _bridge;
    private PluginRunOutcome? _lastOutcome;

    public PluginPageContext(PluginHostBridge bridge)
    {
        _bridge = bridge;
        Plugin = new PluginInfo
        {
            Id = bridge.Plugin.Id,
            AlgorithmId = bridge.Plugin.AlgorithmId,
            CapabilityId = bridge.Plugin.Capabilities.FirstOrDefault() ?? "",
            Name = bridge.Plugin.Name,
            Version = bridge.Plugin.Version,
            Description = bridge.Plugin.Description,
            Category = bridge.Plugin.Category,
            EnvironmentId = bridge.Plugin.Manifest.Runtime.EnvironmentId
        };
    }

    public PluginInfo Plugin { get; }

    public IReadOnlyList<InputTemplateDefinition> InputTemplates => _bridge.Templates;

    public bool IsRunning => _bridge.IsRunningFunc();

    public PluginRunOutcome? LastOutcome => _lastOutcome ?? _bridge.LastOutcomeFunc();

    public event EventHandler<string>? LogReceived;
    public event EventHandler<PluginProgress>? ProgressChanged;
    public event EventHandler<PluginRunOutcome>? RunCompleted;

    public string? PickFile(string title, IReadOnlyList<string>? extensions)
        => _bridge.PickFileFunc(string.IsNullOrWhiteSpace(title) ? "选择文件" : title, extensions);

    public string? PickFolder(string title)
        => _bridge.PickFolderFunc(string.IsNullOrWhiteSpace(title) ? "选择目录" : title);

    public PluginOptimizationInfo Optimization => _bridge.OptimizationInfoFunc();

    public PluginOptimizationPlan BuildOptimizationPlan(
        string method, string metric, string validation, int trialCount, int seed)
        => _bridge.BuildOptimizationPlanFunc(method, metric, validation, trialCount, seed);

    public async Task<PluginRunOutcome> RunAsync(PluginInvocation invocation, CancellationToken cancellationToken = default)
    {
        // 基座同一时刻只允许一个 Python 任务，这里前置拦截，避免插件连点。
        if (IsRunning)
            return new PluginRunOutcome { Status = "error", Summary = "已有任务正在运行。", Error = "已有任务正在运行。" };

        PluginRunOutcome outcome;
        try
        {
            outcome = await _bridge.ExecuteFunc(invocation, cancellationToken);
        }
        catch (Exception ex)
        {
            outcome = new PluginRunOutcome { Status = "error", Summary = ex.Message, Error = ex.Message };
        }

        _lastOutcome = outcome;
        RunCompleted?.Invoke(this, outcome);
        return outcome;
    }

    public Task CancelAsync() => _bridge.CancelFunc();

    public void NavigateTo(string title, FrameworkElement view)
    {
        if (view is null) return;
        _bridge.NavigateAction(string.IsNullOrWhiteSpace(title) ? Plugin.Name : title, view);
    }

    public void GoBack() => _bridge.GoBackAction();

    public void GoHome() => _bridge.GoHomeAction();

    /// <summary>基座日志转发。由 MainWindow 主动调用。</summary>
    internal void RaiseLog(string message) => LogReceived?.Invoke(this, message);

    /// <summary>进度转发。由 MainWindow 主动调用。</summary>
    internal void RaiseProgress(double percent, string? message)
        => ProgressChanged?.Invoke(this, new PluginProgress { Percent = percent, Message = message });
}
