using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using 插件驱动的科研算法集成平台.Models;
using 插件驱动的科研算法集成平台.Sdk;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>
/// 加载插件自带的 WPF 界面类库（mode=custom）。
/// 约定：插件界面必须是编译好的 .NET 类库，不允许用 XamlReader 读松散 XAML 文件，
/// 这样基座只需要一个稳定的程序集入口，插件的样式、资源、代码后置都能正常工作。
/// 加载失败不抛异常、不崩溃，而是把具体错误文本渲染到内容区。
/// </summary>
public static class PluginPageLoader
{
    /// <summary>解析插件声明的程序集绝对路径，并保证不会跑出插件目录。</summary>
    public static string? ResolveAssemblyPath(PluginEntry plugin, out string? error)
    {
        error = null;
        var ui = plugin.Manifest.Ui;
        if (!ui.IsCustom)
        {
            error = "该插件未声明自定义界面（ui.mode 不是 custom）。";
            return null;
        }
        if (string.IsNullOrWhiteSpace(ui.Assembly))
        {
            error = "plugin.json 的 ui.assembly 为空。";
            return null;
        }

        var root = Path.GetFullPath(plugin.Directory);
        var full = Path.GetFullPath(Path.Combine(root, ui.Assembly));
        // 防止 ../../ 之类的路径跳出插件目录。
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            error = $"ui.assembly 指向插件目录之外：{ui.Assembly}";
            return null;
        }
        if (!File.Exists(full))
        {
            error = $"插件界面程序集不存在：{full}（请先编译插件界面类库并复制到该位置）";
            return null;
        }
        return full;
    }

    /// <summary>
    /// 创建插件页面。成功返回页面控件，失败返回一个显示错误信息的控件（绝不返回 null 让基座空着）。
    /// </summary>
    public static FrameworkElement CreatePage(PluginEntry plugin, IPluginContext context)
    {
        var path = ResolveAssemblyPath(plugin, out var pathError);
        if (path is null)
        {
            return BuildErrorPage(plugin, pathError ?? "无法定位插件界面程序集。");
        }

        if (string.IsNullOrWhiteSpace(plugin.Manifest.Ui.EntryType))
        {
            return BuildErrorPage(plugin, "plugin.json 的 ui.entryType 为空，无法实例化插件页面。");
        }

        try
        {
            var assembly = Assembly.LoadFrom(path);
            var type = assembly.GetType(plugin.Manifest.Ui.EntryType, throwOnError: false);
            if (type is null)
            {
                return BuildErrorPage(plugin, $"在 {Path.GetFileName(path)} 中找不到类型 {plugin.Manifest.Ui.EntryType}。");
            }
            if (!typeof(IPluginPageProvider).IsAssignableFrom(type))
            {
                return BuildErrorPage(plugin, $"类型 {type.FullName} 没有实现 {nameof(IPluginPageProvider)}。");
            }

            var provider = (IPluginPageProvider?)Activator.CreateInstance(type);
            if (provider is null)
            {
                return BuildErrorPage(plugin, $"类型 {type.FullName} 无法实例化（需要公共无参构造函数）。");
            }

            var view = provider.CreateView(context);
            return view ?? BuildErrorPage(plugin, "插件页面返回了 null。");
        }
        catch (Exception ex)
        {
            return BuildErrorPage(plugin, $"加载插件界面失败：{ex.GetType().Name}：{ex.Message}");
        }
    }

    /// <summary>错误页：把原因写清楚，便于插件作者自行修复。</summary>
    private static FrameworkElement BuildErrorPage(PluginEntry plugin, string message)
    {
        var panel = new StackPanel { Margin = new Thickness(4) };
        panel.Children.Add(new TextBlock
        {
            Text = $"{plugin.Name} 的自定义界面无法加载",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 10)
        });
        panel.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "请检查 plugin.json 里的 ui.mode / ui.assembly / ui.entryType，"
                 + "并确认插件界面类库已经编译，且该 dll 与基座使用相同的目标框架。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75
        });
        return new Border { Padding = new Thickness(16), Child = panel };
    }
}
