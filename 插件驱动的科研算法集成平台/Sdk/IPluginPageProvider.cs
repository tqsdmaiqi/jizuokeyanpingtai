using System.Windows;

namespace 插件驱动的科研算法集成平台.Sdk;

/// <summary>
/// 插件自定义界面入口（单独成文件，方便插件项目只引用这一个类型名）。
/// 实现类必须有无参构造函数，并把完整类型名写进 plugin.json 的 ui.entryType。
/// </summary>
public interface IPluginPageProvider
{
    /// <summary>
    /// 创建插件页面。返回值放进基座的内容区域，插件不得自行创建 MainWindow。
    /// 允许抛异常：基座会捕获并在内容区显示具体的错误文本，不影响其他插件。
    /// </summary>
    FrameworkElement CreateView(IPluginContext context);
}
