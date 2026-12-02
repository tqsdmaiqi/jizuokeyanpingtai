using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using 插件驱动的科研算法集成平台.Sdk;

namespace DemoCustomUI.Plugin.UI;

/// <summary>插件页面的入口：基座通过 plugin.json 的 ui.entryType 找到它。</summary>
public sealed class DemoPageProvider : IPluginPageProvider
{
    public FrameworkElement CreateView(IPluginContext context) => new DemoPage(context);
}

/// <summary>
/// 示例页面。只做三件事：收集输入、调用基座的运行服务、显示基座回传的日志与结果。
/// 这里没有任何 Process / Python / Runner 相关代码，这是本示例要演示的关键约束。
/// </summary>
public partial class DemoPage : UserControl
{
    private readonly IPluginContext _context;

    public DemoPage(IPluginContext context)
    {
        _context = context;
        InitializeComponent();

        TitleText.Text = context.Plugin.Name;
        SubtitleText.Text = $"{context.Plugin.Description}\n能力：{context.Plugin.CapabilityId} · 版本：{context.Plugin.Version}";

        _context.LogReceived += OnLogReceived;
        _context.ProgressChanged += OnProgressChanged;
        _context.RunCompleted += OnRunCompleted;
        Unloaded += (_, _) =>
        {
            _context.LogReceived -= OnLogReceived;
            _context.ProgressChanged -= OnProgressChanged;
            _context.RunCompleted -= OnRunCompleted;
        };
    }

    private void PickFile_Click(object sender, RoutedEventArgs e)
    {
        // 扩展名交给基座的模板注册表，插件不再自己维护一份格式清单。
        var template = _context.InputTemplates.FirstOrDefault(x => x.TemplateId == "builtin.tabular");
        var path = _context.PickFile("选择数据表", template?.SupportedExtensions);
        if (!string.IsNullOrWhiteSpace(path)) PathBox.Text = path;
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        var path = PathBox.Text.Trim();
        if (path.Length == 0)
        {
            ResultSummaryText.Text = "请先选择数据文件。";
            return;
        }
        if (!File.Exists(path))
        {
            ResultSummaryText.Text = $"文件不存在：{path}";
            return;
        }

        var target = TargetBox.Text.Trim();
        if (target.Length == 0)
        {
            ResultSummaryText.Text = "请填写目标列。";
            return;
        }

        var features = FeaturesBox.Text
            .Split(new[] { ',', '，', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => !string.Equals(x, target, StringComparison.Ordinal))
            .ToList();
        if (features.Count == 0)
        {
            ResultSummaryText.Text = "请填写至少一个特征列。";
            return;
        }

        if (!double.TryParse(TrainRatioBox.Text.Trim(), out var trainRatio))
        {
            ResultSummaryText.Text = "训练集比例不是有效数字。";
            return;
        }

        var invocation = new PluginInvocation();
        var input = new PluginInputValue { Path = path, Template = "builtin.tabular", Target = target };
        foreach (var feature in features) input.Features.Add(feature);
        invocation.Inputs["data"] = input;
        invocation.Parameters["train_ratio"] = trainRatio;
        invocation.Parameters["fit_intercept"] = FitInterceptBox.IsChecked == true;

        SetBusy(true);
        LogList.Items.Clear();
        ResultPanel.Children.Clear();
        ResultSummaryText.Text = "运行中…";
        try
        {
            var outcome = await _context.RunAsync(invocation);
            // 结果渲染在 RunCompleted 里统一做，避免两处逻辑不一致。
            _ = outcome;
        }
        catch (Exception ex)
        {
            ResultSummaryText.Text = $"运行失败：{ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        StatusText.Text = "正在取消…";
        await _context.CancelAsync();
    }

    private void Home_Click(object sender, RoutedEventArgs e) => _context.GoHome();

    private void OnLogReceived(object? sender, string message)
    {
        LogList.Items.Add(message);
        if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]);
    }

    private void OnProgressChanged(object? sender, PluginProgress progress)
    {
        RunProgress.Value = progress.Percent;
        if (!string.IsNullOrWhiteSpace(progress.Message)) StatusText.Text = progress.Message;
    }

    private void OnRunCompleted(object? sender, PluginRunOutcome outcome)
    {
        RunProgress.Value = outcome.IsSuccess ? 100 : RunProgress.Value;
        StatusText.Text = string.IsNullOrWhiteSpace(outcome.Status) ? "已结束" : outcome.Status;

        ResultPanel.Children.Clear();
        ResultSummaryText.Text = string.IsNullOrWhiteSpace(outcome.Summary) ? "（没有摘要）" : outcome.Summary;

        if (!string.IsNullOrWhiteSpace(outcome.Error))
        {
            ResultPanel.Children.Add(new TextBlock
            {
                Text = "错误：" + outcome.Error,
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.Firebrick,
                Margin = new Thickness(0, 8, 0, 0)
            });
        }

        if (outcome.Result is null) return;

        if (outcome.Result.Metrics.Count > 0)
        {
            var metricsText = string.Join("  ·  ", outcome.Result.Metrics.Select(x => $"{x.Key}={x.Value}"));
            ResultPanel.Children.Add(new TextBlock
            {
                Text = "指标：" + metricsText,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0)
            });
        }

        foreach (var item in outcome.Result.Results)
        {
            if (item.Rows.Count == 0) continue;
            ResultPanel.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 12, 0, 4)
            });
            ResultPanel.Children.Add(BuildTable(item.Columns, item.Rows));
        }

        if (outcome.Result.Artifacts.Count > 0)
        {
            ResultPanel.Children.Add(new TextBlock
            {
                Text = "结果文件：" + string.Join("；", outcome.Result.Artifacts.Select(x => $"{x.Name}（{x.Kind}）")),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 12, 0, 0)
            });
        }

        if (!string.IsNullOrWhiteSpace(outcome.RunDirectory))
        {
            ResultPanel.Children.Add(new TextBlock
            {
                Text = $"运行目录：{outcome.RunDirectory}",
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.7,
                Margin = new Thickness(0, 6, 0, 0)
            });
        }
    }

    /// <summary>把结果表格画成一个只读的简易网格，避免依赖 DataGrid 的列绑定细节。</summary>
    private static FrameworkElement BuildTable(IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        for (var c = 0; c < columns.Count; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 88 });

        for (var r = 0; r <= rows.Count; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var c = 0; c < columns.Count; c++)
        {
            grid.Children.Add(new TextBlock
            {
                Text = columns[c],
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 2, 16, 2)
            });
            Grid.SetRow((TextBlock)grid.Children[^1], 0);
            Grid.SetColumn((TextBlock)grid.Children[^1], c);
        }

        for (var r = 0; r < rows.Count; r++)
        {
            for (var c = 0; c < columns.Count; c++)
            {
                var text = c < rows[r].Count ? rows[r][c] : "";
                var cell = new TextBlock { Text = text, Margin = new Thickness(0, 2, 16, 2) };
                Grid.SetRow(cell, r + 1);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }

        return new Border
        {
            BorderThickness = new Thickness(1),
            BorderBrush = System.Windows.Media.Brushes.LightGray,
            Padding = new Thickness(8, 2, 8, 2),
            Child = grid
        };
    }

    private void SetBusy(bool busy)
    {
        RunButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        PickFileButton.IsEnabled = !busy;
        PathBox.IsEnabled = !busy;
        TargetBox.IsEnabled = !busy;
        FeaturesBox.IsEnabled = !busy;
        TrainRatioBox.IsEnabled = !busy;
        FitInterceptBox.IsEnabled = !busy;
        if (!busy) StatusText.Text = "就绪";
    }
}
