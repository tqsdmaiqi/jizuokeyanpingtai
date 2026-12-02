using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using 插件驱动的科研算法集成平台.Infrastructure;
using 插件驱动的科研算法集成平台.Models;
using 插件驱动的科研算法集成平台.Services;

namespace 插件驱动的科研算法集成平台;

/// <summary>
/// 数据输入区的「冗余数据检测与清理副本」。
///
/// 铁律：
/// - 检测与清理全部在 Python/clean_data.py 完成，判定口径与 pandas 一致；
/// - 原始数据文件永远只读，这里没有「覆盖原文件」这种选项；
/// - 清理只写到一个新的副本路径，由用户自己选位置。
/// </summary>
public partial class MainWindow
{
    private DataCleaningReport? _cleanReport;

    /// <summary>切到新数据时清空清理面板。</summary>
    private void ResetCleanPanel()
    {
        _cleanReport = null;
        if (CleanPanel is null) return;
        CleanPanel.Visibility = Visibility.Collapsed;
        CleanHeaderText.Text = "原始数据只读，清理结果只写入副本";
        CleanSummaryText.Text = "";
        CleanOriginalText.Text = "";
        CleanOriginalText.Visibility = Visibility.Collapsed;
        CleanDetailPanel.Children.Clear();
        CleanStatusText.Text = "";
        CleanDetectButton.IsEnabled = true;
        CleanGenerateButton.IsEnabled = false;
    }

    /// <summary>选了数据文件后，把清理入口显示出来（结果仍要用户点「检测」才出现）。</summary>
    private void ShowCleanPanelFor(string path)
    {
        if (CleanPanel is null) return;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ResetCleanPanel();
            return;
        }

        CleanPanel.Visibility = Visibility.Visible;
        CleanHeaderText.Text = $"源文件：{Path.GetFileName(path)}（只读，不会被修改）";
        CleanDetectButton.IsEnabled = true;
        CleanGenerateButton.IsEnabled = _cleanReport is not null;
    }

    /// <summary>只做检测，不写任何文件。</summary>
    private async void CleanDetect_Click(object sender, RoutedEventArgs e)
    {
        var path = _selectedInputPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            CleanStatusText.Text = "请先选择数据文件。";
            CleanStatusText.Foreground = (SolidColorBrush)FindResource("DangerBrush");
            return;
        }

        var python = ResolveCleanPython();
        if (string.IsNullOrWhiteSpace(python))
        {
            CleanStatusText.Text = "没有可用的 Python 环境，无法检测。";
            CleanStatusText.Foreground = (SolidColorBrush)FindResource("DangerBrush");
            return;
        }

        CleanDetectButton.IsEnabled = false;
        CleanGenerateButton.IsEnabled = false;
        CleanStatusText.Foreground = (SolidColorBrush)FindResource("TextMutedBrush");
        CleanStatusText.Text = "正在检测冗余数据…";
        try
        {
            var report = await _dataCleaning.DetectAsync(
                path, output: null, pythonPath: python, cancellationToken: CancellationToken.None);
            _cleanReport = report;
            RenderCleanReport(report);
            CleanStatusText.Foreground = (SolidColorBrush)FindResource("SuccessBrush");
            CleanStatusText.Text = "检测完成，原始文件未被修改。";
            AddLog($"冗余数据检测：{Path.GetFileName(path)} — {report.Summary}");
            CleanGenerateButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            _cleanReport = null;
            CleanStatusText.Foreground = (SolidColorBrush)FindResource("DangerBrush");
            CleanStatusText.Text = $"检测失败：{ex.Message}";
            AddLog($"冗余数据检测失败：{ex.Message}");
        }
        finally
        {
            CleanDetectButton.IsEnabled = true;
        }
    }

    /// <summary>生成清理副本：先让用户选保存位置，永不写回原文件。</summary>
    private async void CleanGenerate_Click(object sender, RoutedEventArgs e)
    {
        var path = _selectedInputPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        var python = ResolveCleanPython();
        if (string.IsNullOrWhiteSpace(python))
        {
            CleanStatusText.Text = "没有可用的 Python 环境，无法生成副本。";
            CleanStatusText.Foreground = (SolidColorBrush)FindResource("DangerBrush");
            return;
        }

        var suggested = DataCleaningService.SuggestOutputPath(path);
        var extension = Path.GetExtension(path);
        var dialog = new SaveFileDialog
        {
            Title = "保存清理副本（原始数据不会被修改）",
            Filter = extension.Equals(".csv", StringComparison.OrdinalIgnoreCase)
                ? "CSV 文件|*.csv"
                : "Excel 文件|*.xlsx",
            FileName = Path.GetFileName(suggested),
            InitialDirectory = Path.GetDirectoryName(path) ?? AppPaths.Projects,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;

        var output = dialog.FileName;
        if (string.Equals(Path.GetFullPath(output), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "清理副本不能保存为原始数据文件，请另选一个文件名。",
                "生成清理副本", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        CleanDetectButton.IsEnabled = false;
        CleanGenerateButton.IsEnabled = false;
        CleanStatusText.Foreground = (SolidColorBrush)FindResource("TextMutedBrush");
        CleanStatusText.Text = "正在生成清理副本…";
        try
        {
            var report = await _dataCleaning.DetectAsync(
                path,
                output,
                python,
                dropDuplicateRows: CleanDropDuplicateCheck.IsChecked == true,
                dropEmptyColumns: CleanDropEmptyCheck.IsChecked == true,
                dropConstantColumns: CleanDropConstantCheck.IsChecked == true,
                // 用户在保存对话框里已经确认过覆盖，这里放开。
                overwrite: true,
                cancellationToken: CancellationToken.None);

            _cleanReport = report;
            RenderCleanReport(report);
            CleanStatusText.Foreground = (SolidColorBrush)FindResource("SuccessBrush");
            CleanStatusText.Text = $"已生成清理副本：{report.Output}\n原始数据保持原样。";
            LogLine($"生成清理副本：{report.Output}（{report.OutputSummary}，原始数据未修改）");
            MessageBox.Show(this,
                $"清理副本已生成：\n{report.Output}\n\n原始数据文件：\n{path}\n\n原始文件没有被修改。",
                "生成清理副本", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            CleanStatusText.Foreground = (SolidColorBrush)FindResource("DangerBrush");
            CleanStatusText.Text = $"生成副本失败：{ex.Message}";
            AddLog($"生成清理副本失败：{ex.Message}");
        }
        finally
        {
            CleanDetectButton.IsEnabled = true;
            CleanGenerateButton.IsEnabled = _cleanReport is not null;
        }
    }

    /// <summary>把检测报告渲染到面板上：只陈列事实，不给「自动修复」按钮。</summary>
    private void RenderCleanReport(DataCleaningReport report)
    {
        if (CleanPanel is null) return;
        CleanPanel.Visibility = Visibility.Visible;

        CleanSummaryText.Text = report.HasFindings
            ? $"{report.RowCount} 行 × {report.ColumnCount} 列 · {report.Summary}"
            : $"{report.RowCount} 行 × {report.ColumnCount} 列 · 未发现重复行、全空列、常量列、高缺失列或冗余数值特征";

        CleanOriginalText.Text = report.OriginalUnmodified
            ? "原始数据文件校验通过：检测前后内容完全一致（sha256 未变）。"
            : "警告：原始数据文件在检测过程中发生了变化，请立即检查磁盘。";
        CleanOriginalText.Foreground = (SolidColorBrush)FindResource(
            report.OriginalUnmodified ? "SuccessBrush" : "DangerBrush");
        CleanOriginalText.Visibility = Visibility.Visible;

        CleanDetailPanel.Children.Clear();

        if (report.DuplicateRowCount > 0)
        {
            var sample = report.DuplicateRowSample.Count > 0
                ? $"，例如第 {string.Join("、", report.DuplicateRowSample)} 行"
                : "";
            AddCleanDetail($"完全重复的行：{report.DuplicateRowCount} 行{sample}", "WarningBrush");
        }
        if (report.EmptyColumns.Count > 0)
            AddCleanDetail($"全空列：{string.Join("、", report.EmptyColumns)}", "WarningBrush");
        if (report.ConstantColumns.Count > 0)
            AddCleanDetail($"常量列：{string.Join("、", report.ConstantColumns)}", "TextMutedBrush");
        if (report.HighMissingColumns.Count > 0)
            AddCleanDetail(
                $"高缺失列（≥ {report.MissingThreshold:P0}）：{string.Join("、", report.HighMissingColumns.Select(x => x.Display))}",
                "WarningBrush");
        if (report.MixedColumns.Count > 0)
            AddCleanDetail($"混合类型列：{string.Join("、", report.MixedColumns)}", "DangerBrush");

        if (report.RedundantPairs.Count > 0)
        {
            var top = report.RedundantPairs.Take(6).Select(x => x.Display);
            var more = report.RedundantPairs.Count > 6 ? $" 等 {report.RedundantPairs.Count} 对" : "";
            AddCleanDetail($"冗余数值特征（|r| ≥ {report.CorrelationThreshold:0.00}）：{string.Join("；", top)}{more}",
                "TextMutedBrush");
        }

        if (!string.IsNullOrWhiteSpace(report.Output))
            AddCleanDetail($"清理副本：{report.Output}（{report.OutputSummary}）", "SuccessBrush");
        else
            AddCleanDetail("本次只做检测，没有写出任何文件。原始数据保持原样。", "TextMutedBrush");
    }

    private void AddCleanDetail(string text, string brushKey)
    {
        CleanDetailPanel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "· " + text,
            Margin = new Thickness(0, 2, 0, 0),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (SolidColorBrush)FindResource(brushKey)
        });
    }

    /// <summary>清理用的 Python 解释器：优先当前插件的环境，其次任一个可用环境。</summary>
    private string ResolveCleanPython()
    {
        var environment = _selectedPlugin is null
            ? null
            : _environments.Get(_selectedPlugin.Manifest.Runtime.EnvironmentId);
        if (environment is not null && File.Exists(environment.Python)) return environment.Python;
        return _environments.Environments
            .Select(x => x.Python)
            .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x) && File.Exists(x)) ?? "";
    }
}
