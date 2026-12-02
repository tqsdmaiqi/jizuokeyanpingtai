using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using 插件驱动的科研算法集成平台.Services;

namespace 插件驱动的科研算法集成平台;

/// <summary>
/// 轻量级「文件清理」入口：展示磁盘占用、预计释放空间、清理结果，
/// 并允许用户逐条勾选删除历史运行结果。所有删除都由 FileCleanupService 校验路径。
/// </summary>
public partial class FileCleanupWindow : Window
{
    private readonly FileCleanupService _cleanup;
    private readonly Action<string>? _log;
    private readonly ObservableCollection<RunItem> _runs = new();

    // 加载 XAML 时会设置 TextBox.Text 并触发 TextChanged，此时其它控件尚未创建，先屏蔽。
    private bool _suppressRetention = true;

    public FileCleanupWindow(FileCleanupService cleanup, Action<string>? log = null)
    {
        _cleanup = cleanup;
        _log = log;
        InitializeComponent();
        RunList.ItemsSource = _runs;
        RetentionBox.Text = _cleanup.LogRetentionDays.ToString();
        _suppressRetention = false;
        RefreshAll();
    }

    private void RefreshAll()
    {
        var usage = _cleanup.Scan();
        UsagePanel.Children.Clear();
        foreach (var row in usage.Rows)
        {
            var line = new System.Windows.Controls.TextBlock
            {
                FontSize = 12,
                Margin = new Thickness(0, 2, 0, 2),
                TextWrapping = TextWrapping.Wrap
            };
            line.Inlines.Add(new System.Windows.Documents.Run($"{row.Name}　")
            {
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
                FontWeight = FontWeights.SemiBold
            });
            line.Inlines.Add(new System.Windows.Documents.Run(
                $"{FileCleanupService.FormatSize(row.Bytes)}　{row.Files} 个文件　{row.Detail}")
            {
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush")
            });
            UsagePanel.Children.Add(line);
        }
        UsageTotalText.Text = $"合计 {FileCleanupService.FormatSize(usage.TotalBytes)}，{usage.TotalFiles} 个文件。";

        var plan = _cleanup.Plan();
        PreviewText.Text = plan.Count == 0
            ? "当前没有符合清理条件的文件。"
            : $"可清理 {plan.Count} 个文件，预计释放 {FileCleanupService.FormatSize(plan.Bytes)}" +
              $"（临时缓存 {plan.TempCount} 个 / 过期日志 {plan.LogCount} 个）。";
        CleanButton.IsEnabled = plan.Count > 0;

        _runs.Clear();
        foreach (var run in _cleanup.ListRuns())
        {
            _runs.Add(new RunItem
            {
                Directory = run.Directory,
                Title = $"{run.RunId}　{FileCleanupService.FormatSize(run.Bytes)}　{run.Files} 个文件" +
                        (run.HasResult ? "　有结果" : "　无结果") +
                        (run.Archived ? "　已归档" : ""),
                Detail = $"{run.LastWrite:yyyy-MM-dd HH:mm}　{run.Directory}"
            });
        }
        DeleteRunsButton.IsEnabled = _runs.Count > 0;
        RunHintText.Text = _runs.Count == 0
            ? "当前项目没有历史运行结果。"
            : "勾选要删除的运行结果，不勾选就不会删除。";
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshAll();

    /// <summary>全选 / 全不选：只要还有未勾选的项就全选，否则全部取消。</summary>
    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_runs.Count == 0) return;
        var selectAll = _runs.Any(x => !x.IsSelected);
        foreach (var run in _runs) run.IsSelected = selectAll;
    }

    private void RetentionBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_suppressRetention) return;
        if (!int.TryParse(RetentionBox.Text.Trim(), out var days)) return;
        if (days < 1) days = 30;
        _cleanup.SaveRetentionDays(days);
        RefreshAll();
    }

    private void Clean_Click(object sender, RoutedEventArgs e)
    {
        var plan = _cleanup.Plan();
        if (plan.Count == 0) return;

        var message = $"即将删除 {plan.Count} 个文件，预计释放 {FileCleanupService.FormatSize(plan.Bytes)}。" +
                      $"{Environment.NewLine}临时缓存 {plan.TempCount} 个，超过 {_cleanup.LogRetentionDays} 天的运行日志 {plan.LogCount} 个。" +
                      $"{Environment.NewLine}{Environment.NewLine}" +
                      "Plugins、Config、用户原始数据、result.json、artifacts 与模型权重都不会被删除。" +
                      $"{Environment.NewLine}{Environment.NewLine}确认清理？";
        if (MessageBox.Show(this, message, "文件清理", MessageBoxButton.OKCancel, MessageBoxImage.Question)
            != MessageBoxResult.OK) return;

        var outcome = _cleanup.Execute(plan);
        var summary = outcome.Describe();
        LastRunText.Text = summary;
        _log?.Invoke("文件清理：" + summary);
        RefreshAll();
    }

    private void DeleteRuns_Click(object sender, RoutedEventArgs e)
    {
        var selected = _runs.Where(x => x.IsSelected).Select(x => x.Directory).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "请先勾选要删除的运行结果。", "文件清理",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var message = $"即将删除 {selected.Count} 个运行目录（含其中的结果、日志与产物）：{Environment.NewLine}" +
                      string.Join(Environment.NewLine, selected.Select(Path.GetFileName)) +
                      $"{Environment.NewLine}{Environment.NewLine}这是不可恢复的操作，确认删除？"; if (MessageBox.Show(this, message, "删除运行结果", MessageBoxButton.OKCancel, MessageBoxImage.Warning)
            != MessageBoxResult.OK) return;

        var removed = _cleanup.DeleteRuns(selected);
        var text = removed == 0
            ? $"没有目录被删除。{(string.IsNullOrWhiteSpace(_cleanup.LastError) ? "" : " " + _cleanup.LastError)}"
            : $"已删除 {removed} 个运行目录。";
        LastRunText.Text = text;
        _log?.Invoke("删除运行结果：" + text);
        RefreshAll();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private sealed class RunItem : INotifyPropertyChanged
    {
        private bool _isSelected;

        public string Directory { get; init; } = "";
        public string Title { get; init; } = "";
        public string Detail { get; init; } = "";

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
