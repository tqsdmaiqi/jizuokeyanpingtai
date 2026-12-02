using System.Windows;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>导航栈中的一页：标题 + 内容。</summary>
public sealed class PluginNavigationEntry
{
    public required string Title { get; init; }
    public required FrameworkElement View { get; init; }
}

/// <summary>
/// 统一页面导航。算法库 → 插件页面、插件主页 → 内部子页面、返回上一级、返回算法库，
/// 都走这一套栈，页面始终渲染在基座主窗口的内容区域里（由外部传入的渲染回调决定）。
/// 插件不需要也不允许自己创建 MainWindow。
/// </summary>
public sealed class PluginNavigationService
{
    private readonly List<PluginNavigationEntry> _stack = new();
    private Action<PluginNavigationEntry?>? _renderer;

    /// <summary>注册渲染回调。传 null 表示清空内容区。</summary>
    public void SetRenderer(Action<PluginNavigationEntry?> renderer) => _renderer = renderer;

    /// <summary>当前页；栈空时返回 null。</summary>
    public PluginNavigationEntry? Current => _stack.Count == 0 ? null : _stack[^1];

    /// <summary>是否能返回上一级。</summary>
    public bool CanGoBack => _stack.Count > 1;

    /// <summary>栈深度，便于诊断。</summary>
    public int Depth => _stack.Count;

    /// <summary>清空导航栈并刷新内容区。</summary>
    public void Reset()
    {
        _stack.Clear();
        _renderer?.Invoke(null);
    }

    /// <summary>入栈一个新页面（插件主页或内部子页面）。</summary>
    public void Push(PluginNavigationEntry entry)
    {
        _stack.Add(entry);
        _renderer?.Invoke(entry);
    }

    /// <summary>返回上一级。已在最上层时返回 false，由调用方决定回算法库。</summary>
    public bool Pop()
    {
        if (_stack.Count <= 1) return false;
        _stack.RemoveAt(_stack.Count - 1);
        _renderer?.Invoke(Current);
        return true;
    }
}
