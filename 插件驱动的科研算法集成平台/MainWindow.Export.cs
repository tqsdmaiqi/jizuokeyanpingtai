using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using 插件驱动的科研算法集成平台.Infrastructure;
using 插件驱动的科研算法集成平台.Models;
using 插件驱动的科研算法集成平台.Services;

namespace 插件驱动的科研算法集成平台;

/// <summary>
/// 结果区的「多格式导出」：把当前展示的运行结果另存为 CSV / XLSX / PNG / SVG / JSON。
///
/// 约束：
/// - 只读运行目录，所有产物写到用户选定的位置；
/// - 运行目录里的正式结果永远不被覆盖或删除；
/// - 格式能力由实际数据决定（没有数值列的表就不会提供 SVG）。
/// </summary>
public partial class MainWindow
{
    /// <summary>当前结果变了以后，重建导出下拉框。</summary>
    private void RefreshExportItems(PluginRunResult result, RunContext context)
    {
        if (ExportItemCombo is null || ExportFormatCombo is null) return;

        _suppressExportEvents = true;
        try
        {
            _exportItems.Clear();
            _exportItems.AddRange(_exports.Discover(result, context));

            ExportItemCombo.Items.Clear();
            foreach (var item in _exportItems)
                ExportItemCombo.Items.Add(new ComboBoxItem { Content = item.Title, Tag = item });

            if (_exportItems.Count > 0) ExportItemCombo.SelectedIndex = 0;
            else
            {
                ExportFormatCombo.Items.Clear();
                _exportFormats.Clear();
            }

            var has = _exportItems.Count > 0;
            if (ExportSelectedButton is not null) ExportSelectedButton.IsEnabled = has;
            if (ExportAllButton is not null) ExportAllButton.IsEnabled = has;

            if (ExportHintText is not null)
            {
                ExportHintText.Text = has
                    ? $"共 {_exportItems.Count} 项可导出内容。只写入你选定的位置，运行目录里的正式结果保持原样。"
                    : "本次运行没有可导出为 CSV / Excel / 图片 / JSON 的结构化结果。";
            }
            if (ExportStatusText is not null) ExportStatusText.Text = "";
        }
        finally
        {
            _suppressExportEvents = false;
        }

        if (_exportItems.Count > 0) RefreshExportFormats();
    }

    private void ResetExportPanel()
    {
        _suppressExportEvents = true;
        try
        {
            _exportItems.Clear();
            _exportFormats.Clear();
            ExportItemCombo?.Items.Clear();
            ExportFormatCombo?.Items.Clear();
            if (ExportSelectedButton is not null) ExportSelectedButton.IsEnabled = false;
            if (ExportAllButton is not null) ExportAllButton.IsEnabled = false;
            if (ExportStatusText is not null) ExportStatusText.Text = "";
        }
        finally
        {
            _suppressExportEvents = false;
        }
    }

    /// <summary>当前选中条目支持的格式→填充格式下拉框，并默认选最贴近原始形态的一种。</summary>
    private void RefreshExportFormats()
    {
        if (ExportFormatCombo is null) return;
        var previous = ExportFormatCombo.SelectedIndex;

        _suppressExportEvents = true;
        try
        {
            ExportFormatCombo.Items.Clear();
            _exportFormats.Clear();

            if (ExportItemCombo?.SelectedItem is not ComboBoxItem { Tag: ExportItem item })
            {
                if (ExportSelectedButton is not null) ExportSelectedButton.IsEnabled = false;
                return;
            }

            foreach (ExportFormat format in new[]
                     { ExportFormat.Csv, ExportFormat.Xlsx, ExportFormat.Png, ExportFormat.Svg, ExportFormat.Json })
            {
                if (!item.Supports(format)) continue;
                _exportFormats.Add(format);
                ExportFormatCombo.Items.Add(new ComboBoxItem
                {
                    Content = ResultExportService.FormatLabel(format),
                    Tag = format
                });
            }

            if (_exportFormats.Count > 0)
                ExportFormatCombo.SelectedIndex = Math.Clamp(previous, 0, _exportFormats.Count - 1);
            if (ExportSelectedButton is not null) ExportSelectedButton.IsEnabled = _exportFormats.Count > 0;
        }
        finally
        {
            _suppressExportEvents = false;
        }
    }

    private void ExportItemCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressExportEvents) return;
        RefreshExportFormats();
    }

    private async void ExportSelected_Click(object sender, RoutedEventArgs e)
    {
        if (ExportItemCombo?.SelectedItem is not ComboBoxItem { Tag: ExportItem item }) return;
        if (ExportFormatCombo?.SelectedItem is not ComboBoxItem { Tag: ExportFormat format })
        {
            MessageBox.Show(this, "请选择导出格式。", "导出结果", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var extension = ResultExportService.Extension(format);
        var dialog = new SaveFileDialog
        {
            Title = "导出结果",
            Filter = $"{ResultExportService.FormatLabel(format)}|*{extension}",
            FileName = ResultExportService.SuggestedName(item) + extension,
            InitialDirectory = _lastResultContext?.Directory ?? AppPaths.Projects
        };
        if (dialog.ShowDialog(this) != true) return;

        if (ExportSelectedButton is not null) ExportSelectedButton.IsEnabled = false;
        if (ExportStatusText is not null) ExportStatusText.Text = "正在导出…";
        try
        {
            await _exports.ExportSingleAsync(item, format, dialog.FileName, ResolveActivePython(), CancellationToken.None);
            if (ExportStatusText is not null) ExportStatusText.Text = $"已导出：{Path.GetFileName(dialog.FileName)}";
            LogLine($"已导出结果：{dialog.FileName}（{ResultExportService.FormatLabel(format)}）");
        }
        catch (Exception ex)
        {
            if (ExportStatusText is not null) ExportStatusText.Text = $"导出失败：{ex.Message}";
            MessageBox.Show(this, ex.Message, "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            AddLog($"导出失败：{ex.Message}");
        }
        finally
        {
            if (ExportSelectedButton is not null) ExportSelectedButton.IsEnabled = _exportFormats.Count > 0;
        }
    }

    /// <summary>
    /// 批量导出：每项取它的首选格式（Excel 优先于 CSV），写入用户选定的目录。
    /// 只新增文件，绝不覆盖已有文件、绝不改动运行目录。
    /// </summary>
    private async void ExportAll_Click(object sender, RoutedEventArgs e)
    {
        if (_exportItems.Count == 0) return;

        var dialog = new OpenFolderDialog
        {
            Title = "选择批量导出的输出目录",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;

        var requests = _exportItems
            .Select(item => new ExportRequest(item, PreferredFormat(item)))
            .Where(x => x.Format != ExportFormat.None)
            .ToList();
        if (requests.Count == 0)
        {
            MessageBox.Show(this, "没有可批量导出的结果项。", "批量导出", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (ExportAllButton is not null) ExportAllButton.IsEnabled = false;
        if (ExportStatusText is not null) ExportStatusText.Text = $"正在导出 {requests.Count} 项…";
        try
        {
            var outcome = await _exports.ExportAsync(requests, dialog.FolderName, ResolveActivePython(), CancellationToken.None);
            if (ExportStatusText is not null)
            {
                ExportStatusText.Text = outcome.IsSuccess
                    ? $"已导出 {outcome.Files.Count} 个文件到 {dialog.FolderName}"
                    : $"成功 {outcome.Files.Count} 个，失败 {outcome.Errors.Count} 个";
            }
            LogLine($"批量导出：成功 {outcome.Files.Count} 个，失败 {outcome.Errors.Count} 个 → {dialog.FolderName}");
            foreach (var error in outcome.Errors) AddLog($"导出失败：{error}");
            if (outcome.Errors.Count > 0)
            {
                MessageBox.Show(this,
                    "部分结果导出失败：\n" + string.Join("\n", outcome.Errors.Take(8)),
                    "批量导出", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            if (ExportStatusText is not null) ExportStatusText.Text = $"批量导出失败：{ex.Message}";
            MessageBox.Show(this, ex.Message, "批量导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            AddLog($"批量导出失败：{ex.Message}");
        }
        finally
        {
            if (ExportAllButton is not null) ExportAllButton.IsEnabled = _exportItems.Count > 0;
        }
    }

    private static ExportFormat PreferredFormat(ExportItem item)
    {
        if (item.Supports(ExportFormat.Xlsx)) return ExportFormat.Xlsx;
        if (item.Supports(ExportFormat.Csv)) return ExportFormat.Csv;
        if (item.Supports(ExportFormat.Png)) return ExportFormat.Png;
        if (item.Supports(ExportFormat.Json)) return ExportFormat.Json;
        if (item.Supports(ExportFormat.Svg)) return ExportFormat.Svg;
        return ExportFormat.None;
    }

    /// <summary>XLSX 转换需要 pandas + openpyxl，用当前结果所属环境；没有就回落到第一个可用环境。</summary>
    private string? ResolveActivePython()
    {
        var environmentId = _lastResultContext?.PythonEnvironmentId;
        var environment = _environments.Get(environmentId);
        if (environment is not null && File.Exists(environment.Python)) return environment.Python;

        environment = _environments.Get(_selectedPlugin?.Manifest.Runtime.EnvironmentId);
        if (environment is not null && File.Exists(environment.Python)) return environment.Python;

        return _environments.Environments.FirstOrDefault(x => File.Exists(x.Python))?.Python;
    }
}
