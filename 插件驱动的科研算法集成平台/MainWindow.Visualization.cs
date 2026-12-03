using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using 插件驱动的科研算法集成平台.Controls;
using 插件驱动的科研算法集成平台.Infrastructure;
using 插件驱动的科研算法集成平台.Models;
using 插件驱动的科研算法集成平台.Services;

namespace 插件驱动的科研算法集成平台;

public partial class MainWindow
{
    private int _resultGeneration;
    private bool _sidebarCollapsed, _navigationCollapsed;
    private double _sidebarWidth = 270;
    private string LayoutPath => Path.Combine(AppPaths.Config, "workspace-layout.json");
    private void RestoreLayout()
    {
        try
        {
            if (File.Exists(LayoutPath))
            {
                var root = JsonNode.Parse(File.ReadAllText(LayoutPath));
                _sidebarWidth = Math.Clamp(root?["sidebarWidth"]?.GetValue<double>() ?? 270, 210, 380);
                _sidebarCollapsed = root?["sidebarCollapsed"]?.GetValue<bool>() ?? false;
                _navigationCollapsed = root?["navigationCollapsed"]?.GetValue<bool>() ?? false;
            }
        }
        catch (Exception ex) { AddLog("布局配置读取失败：" + ex.Message); }
        if (!double.IsFinite(_sidebarWidth)) _sidebarWidth = 270;
        ApplyLayout();
    }
    private void SaveLayout()
    {
        try { File.WriteAllText(LayoutPath, new JsonObject { ["sidebarWidth"] = _sidebarWidth, ["sidebarCollapsed"] = _sidebarCollapsed, ["navigationCollapsed"] = _navigationCollapsed }.ToJsonString()); }
        catch (Exception ex) { AddLog("布局配置保存失败：" + ex.Message); }
    }
    private void ApplyLayout()
    {
        SidebarColumn.MinWidth = _sidebarCollapsed ? 0 : 210;
        SidebarColumn.Width = new GridLength(_sidebarCollapsed ? 0 : _sidebarWidth);
        SidebarBorder.Visibility = SidebarSplitter.Visibility = _sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        NavigationColumn.Width = new GridLength(_navigationCollapsed ? 52 : 76);
        foreach (var label in new[] { NavLabel0, NavLabel1, NavLabel2, NavLabel3 }) label.Visibility = _navigationCollapsed ? Visibility.Collapsed : Visibility.Visible;
    }
    private void ToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        if (!_sidebarCollapsed) _sidebarWidth = Math.Clamp(SidebarColumn.ActualWidth, 210, 380);
        _sidebarCollapsed = !_sidebarCollapsed; ApplyLayout(); SaveLayout();
    }
    private void ToggleNavigation_Click(object sender, RoutedEventArgs e) { _navigationCollapsed = !_navigationCollapsed; ApplyLayout(); SaveLayout(); }
    private void Sidebar_DragCompleted(object sender, DragCompletedEventArgs e) { _sidebarWidth = Math.Clamp(SidebarColumn.ActualWidth, 210, 380); SaveLayout(); }

    private async void SelectInterpreter_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) { MessageBox.Show(this, "请等待当前 Python 任务结束后再切换解释器。"); return; }
        if (_selectedPlugin is null) return;
        var environmentId = _selectedPlugin.Manifest.Runtime.EnvironmentId;
        if (string.IsNullOrWhiteSpace(environmentId)) { MessageBox.Show(this, "当前插件未声明运行环境 ID。"); return; }
        var dialog = new OpenFileDialog { Title = $"为环境 {environmentId} 选择 Python（同环境的插件共用）", Filter = "Python 解释器|python.exe;pythonw.exe|可执行文件|*.exe" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            // 验证所选程序是 Python；先探测，成功后才写入持久配置。
            using var process = new System.Diagnostics.Process { StartInfo = new() { FileName = dialog.FileName, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
            process.StartInfo.ArgumentList.Add("--version"); process.Start();
            var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
            var exit = process.WaitForExitAsync();
            if (await Task.WhenAny(exit, Task.Delay(8000)) != exit) { process.Kill(true); throw new InvalidOperationException("解释器验证超时"); }
            var version = (await output) + (await error);
            if (process.ExitCode != 0 || !version.Trim().StartsWith("Python ")) throw new InvalidOperationException("所选程序未返回有效 Python 版本。");
            if (_isRunning) return;
            _environments.SetInterpreter(environmentId, dialog.FileName);
            RefreshCatalog();
            AddLog($"环境 {environmentId} 已选择 {dialog.FileName} · {version.Trim()}");
            MessageBox.Show(this, $"已保存 {version.Trim()}\n{dialog.FileName}\n运行插件前请确认该解释器已安装插件所需依赖包。", "解释器已更新");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "选择解释器失败"); }
    }

    private TabItem AddResultTab(string title, object content)
    {
        var tab = new TabItem { Header = title, Tag = "dynamic", Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Foreground = (Brush)FindResource("TextPrimaryBrush"), MaxHeight = 540, Padding = new Thickness(10) } };
        ResultTabs.Items.Add(tab); return tab;
    }

    /// <summary>
    /// 渲染插件声明的图件（result.json 的 visualizations）。
    ///
    /// 这里是「新增图件无需改基座」的落点：本方法对任何插件、任何模板都是同一段代码，
    /// 图件数量、模板种类、列映射全部来自 result.json，C# 里不做任何按算法 ID 的分支。
    /// 没有声明图件时不建空 Tab。
    /// </summary>
    private TabItem? RenderVisualizationTab(PluginRunResult result, RunContext context, int generation)
    {
        if (result.Visualizations.Count == 0) return null;

        var charts = new TabControl();
        var failures = new List<string>();
        foreach (var spec in result.Visualizations)
        {
            if (generation != _resultGeneration) return null;
            var (view, error) = _visualizations.Render(spec, context.ArtifactsDirectory);
            if (view is null)
            {
                var hint = new StackPanel { Margin = new Thickness(4) };
                hint.Children.Add(new TextBlock
                {
                    Text = $"图件「{spec.DisplayTitle}」未能渲染",
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)FindResource("WarningBrush")
                });
                hint.Children.Add(new TextBlock { Text = $"模板：{spec.Template}", Style = (Style)FindResource("MutedTextStyle"), Margin = new Thickness(0, 4, 0, 0) });
                hint.Children.Add(new TextBlock { Text = error ?? "未知原因", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
                charts.Items.Add(new TabItem { Header = spec.DisplayTitle, Content = hint });
                failures.Add($"图件「{spec.DisplayTitle}」：{error}");
                continue;
            }

            var panel = new StackPanel();
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            if (view is Controls.Visualization.PlotBase plot)
            {
                bar.Children.Add(ToolButton("放大", () => plot.ZoomIn()));
                bar.Children.Add(ToolButton("缩小", () => plot.ZoomOut()));
                bar.Children.Add(ToolButton("重置视图", plot.ResetView));
                bar.Children.Add(ToolButton("保存图片", () => SaveVisualizationPng(plot, spec.DisplayTitle)));
            }
            bar.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(spec.Note) ? $"数据：{Path.GetFileName(spec.Data)}" : $"数据：{Path.GetFileName(spec.Data)} ｜ {spec.Note}",
                Style = (Style)FindResource("MutedTextStyle"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            panel.Children.Add(bar);
            panel.Children.Add(view);
            charts.Items.Add(new TabItem { Header = spec.DisplayTitle, Content = panel });
        }

        if (charts.Items.Count == 0) return null;
        var tab = AddResultTab("图件", charts);
        if (failures.Count > 0) EvaluationText.Text += "\n" + string.Join("\n", failures);
        return tab;

        Button ToolButton(string text, Action action)
        {
            var button = new Button
            {
                Content = text,
                Style = (Style)FindResource("SecondaryButtonStyle"),
                Margin = new Thickness(0, 0, 6, 0),
                Padding = new Thickness(10, 4, 10, 4)
            };
            button.Click += (_, _) => { try { action(); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "图件操作失败"); } };
            return button;
        }
    }

    /// <summary>保存图件 PNG：走 PlotBase.CreateExportCopy，避免把缩放平移状态带进图片。</summary>
    private void SaveVisualizationPng(Controls.Visualization.PlotBase plot, string title)
    {
        var dialog = new SaveFileDialog { Filter = "PNG 图片|*.png", FileName = (string.IsNullOrWhiteSpace(title) ? "图件" : title) + ".png" };
        if (dialog.ShowDialog(this) != true) return;
        SavePlotPng(plot, dialog.FileName);
    }

    private async void RenderResultTabs(PluginRunResult result, RunContext context)
    {
        var generation = ++_resultGeneration;
        foreach (var tab in ResultTabs.Items.OfType<TabItem>().Where(t => Equals(t.Tag, "dynamic")).ToList()) ResultTabs.Items.Remove(tab);
        MetricsTab.Visibility = result.Metrics.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        FilesTab.Visibility = result.Artifacts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultTabs.SelectedIndex = 0;
        foreach (var group in result.Results.GroupBy(x => x.Type is "image" or "plot" ? "图表" : x.Type == "table" ? "结果数据" : x.Type == "metric" ? "评价指标（产物）" : x.Type is "log" or "logtext" ? "插件日志" : "模型与文件"))
        {
            if (group.Key == "评价指标（产物）")
            {
                MetricsTab.Visibility = Visibility.Visible;
                foreach (var item in group) MetricsPanel.Children.Add(BuildResultItem(item));
                continue;
            }
            var panel = new StackPanel();
            foreach (var item in group) { try { panel.Children.Add(BuildResultItem(item)); } catch (Exception ex) { panel.Children.Add(new TextBlock { Text = ex.Message }); } }
            AddResultTab(group.Key, panel);
        }
        var imageArtifacts = result.Artifacts.Where(a => new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff" }.Contains(Path.GetExtension(a.Path).ToLowerInvariant()) && !result.Results.Any(r => r.Path == a.Path)).ToList();
        if (imageArtifacts.Count > 0)
        {
            var images = new StackPanel();
            foreach (var artifact in imageArtifacts) images.Children.Add(BuildResultItem(new ResultItem { Type = "image", Title = artifact.Name, Path = artifact.Path }));
            AddResultTab("图表（文件）", images);
        }

        SpatialVisualizationConfig? config = null;
        try
        {
            var request = JsonNode.Parse(File.ReadAllText(context.RequestPath));
            config = request?["spatialVisualization"]?.Deserialize<SpatialVisualizationConfig>();
            // 旧运行无快照时，只使用对应插件的声明。
            if (request is JsonObject obj && !obj.ContainsKey("spatialVisualization")) config = _plugins.Plugins.FirstOrDefault(p => p.Id == context.PluginId)?.Manifest.SpatialVisualization;
        }
        catch (Exception ex) { AddLog("空间配置读取提示：" + ex.Message); }
        var paths = result.Artifacts.Select(x => x.Path).Concat(result.Results.Select(x => x.Path ?? ""))
            .Concat(Directory.Exists(context.ArtifactsDirectory) ? Directory.EnumerateFiles(context.ArtifactsDirectory, "*", SearchOption.AllDirectories) : [])
            .Where(p => File.Exists(p) && (Path.GetExtension(p).Equals(".csv", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(p).Equals(".tsv", StringComparison.OrdinalIgnoreCase))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var charts = new TabControl();
        var spatial = new TabControl(); var tables = new TabControl(); var diagnostics = new List<string>();
        var spatialRecords = new List<object>();
        foreach (var path in paths)
        {
            try
            {
                var selected = config is not null && (string.IsNullOrWhiteSpace(config.File) || Path.GetFileName(path).Equals(config.File, StringComparison.OrdinalIgnoreCase)) ? config : null;
                var data = await Task.Run(() => SpatialDataReader.Read(path, selected));
                if (generation != _resultGeneration) return;
                var grid = new DataGrid { ItemsSource = data.Table.DefaultView, IsReadOnly = true, AutoGenerateColumns = true, EnableRowVirtualization = true, EnableColumnVirtualization = true, Height = 420 };
                tables.Items.Add(new TabItem { Header = Path.GetFileName(path), Content = grid });
                if (Path.GetFileName(path).Equals("prediction.csv", StringComparison.OrdinalIgnoreCase) || (data.Table.Columns.Contains("observed") && data.Table.Columns.Contains("predicted")))
                {
                    var chart = new NumericResultPlot(data.Table, data.Table.Columns.Contains("observed") && data.Table.Columns.Contains("predicted"));
                    if (chart.HasData)
                    {
                        var chartPanel = new StackPanel();
                        var export = new Button { Content = "导出此图 PNG", Style = (Style)FindResource("SecondaryButtonStyle"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
                        export.Click += (_, _) => { var dialog = new SaveFileDialog { Filter = "PNG 图片|*.png", FileName = Path.GetFileNameWithoutExtension(path) + ".png" }; if (dialog.ShowDialog(this) == true) { try { SavePlotPng(chart, dialog.FileName); } catch (Exception ex) { MessageBox.Show(this, ex.Message); } } };
                        chartPanel.Children.Add(export); chartPanel.Children.Add(chart);
                        charts.Items.Add(new TabItem { Header = data.Table.Columns.Contains("observed") ? "验证集实测—预测" : "预测结果曲线", Content = chartPanel });
                    }
                }
                if (data.Config is null) continue;
                spatialRecords.Add(new { sourceFile = path, configuration = data.Config, validCoordinates = data.ValidCount, invalidCoordinates = data.InvalidCount, plottedPoints = data.Points.Count, totalRows = data.Table.Rows.Count });
                diagnostics.Add(Path.GetFileName(path) + "：" + data.Message);
                if (data.ValidCount == 0) continue;
                if (!data.Config.GeometryType.Equals("Point", StringComparison.OrdinalIgnoreCase)) { diagnostics.Add("第一版仅支持 Point，未渲染其他几何类型。"); continue; }
                spatial.Items.Add(new TabItem { Header = Path.GetFileName(path), Content = CreateSpatialContent(data) });
            }
            catch (Exception ex) { diagnostics.Add(Path.GetFileName(path) + "：读取失败，" + ex.Message); }
        }
        if (generation != _resultGeneration) return;
        if (spatialRecords.Count > 0)
        {
            try { File.WriteAllText(Path.Combine(context.Directory, "spatial-visualization.json"), JsonSerializer.Serialize(spatialRecords, new JsonSerializerOptions { WriteIndented = true })); }
            catch (Exception ex) { diagnostics.Add("空间元数据保存失败：" + ex.Message); }
        }
        if (charts.Items.Count > 0)
        {
            var chartTab = AddResultTab("图表", charts);
            ResultTabs.SelectedItem = chartTab;
            ResultSection.BringIntoView();
        }

        // 统一绘图描述：插件在 result.json 里声明 visualizations，这里统一按模板渲染。
        // 声明了图件时优先展示「图件」Tab，旧的内置「图表」Tab 保留作为兼容回退。
        var visualizationTab = RenderVisualizationTab(result, context, generation);
        if (visualizationTab is not null)
        {
            ResultTabs.SelectedItem = visualizationTab;
            ResultSection.BringIntoView();
        }
        if (tables.Items.Count > 0) AddResultTab("结果数据（完整文件）", tables);
        if (spatial.Items.Count > 0) AddResultTab("空间可视化", spatial);
        if (diagnostics.Count > 0) { EvaluationText.Text += "\n" + string.Join("\n", diagnostics); }
        if (config is not null && paths.Count == 0) EvaluationText.Text += "\n空间提示：未找到 CSV/TSV 结果文件。";
        if (File.Exists(context.LogPath))
        {
            var text = await Task.Run(() => File.ReadAllText(context.LogPath));
            if (generation == _resultGeneration) AddResultTab("运行日志", new TextBox { Text = text, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.NoWrap });
        }
    }
    private static void SavePlotPng(FrameworkElement plot, string path)
    {
        var width = Math.Max(600, plot.ActualWidth);
        if (plot is NumericResultPlot numeric) plot = numeric.CreateExportCopy();
        plot.Measure(new Size(width, double.PositiveInfinity));
        plot.Arrange(new Rect(0, 0, width, Math.Max(1, plot.DesiredSize.Height)));
        plot.UpdateLayout();
        var image = new RenderTargetBitmap(Math.Max(1, (int)plot.ActualWidth), Math.Max(1, (int)plot.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        image.Render(plot); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); using var file = File.Create(path); encoder.Save(file);
    }
    private void ShowLatestResult_Click(object sender, RoutedEventArgs e)
    {
        var latest = _history.FirstOrDefault();
        if (latest is null) { MessageBox.Show(this, "当前项目暂无运行结果。"); return; }
        var directory = latest.Directory;
        var plugin = _plugins.Plugins.FirstOrDefault(p => p.Id == latest.PluginId);
        if (plugin is not null) SelectNavItem(plugin.Id, plugin);
        RunHistoryList.SelectedItem = null;
        RunHistoryList.SelectedItem = _history.FirstOrDefault(r => r.Directory == directory);
        ResultSection.BringIntoView();
    }

    private void TextElementForeground(DependencyObject content) => System.Windows.Documents.TextElement.SetForeground(content, (Brush)FindResource("TextPrimaryBrush"));

    private FrameworkElement CreateSpatialContent(SpatialDataset data)
    {
        var plot = new SpatialPlot(data); var panel = new StackPanel();
        TextElementForeground(panel);
        panel.Children.Add(new TextBlock { Text = $"CRS：{data.Config!.CoordinateReferenceSystem}\n{data.Message}\n滚轮缩放 · 按住左键平移 · 悬停查看坐标", TextWrapping = TextWrapping.Wrap });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var reset = new Button { Content = "重置视图", Style = (Style)FindResource("SecondaryButtonStyle"), Margin = new Thickness(0, 8, 8, 8) }; reset.Click += (_, _) => plot.ResetView();
        var export = new Button { Content = "导出 PNG", Style = (Style)FindResource("SecondaryButtonStyle"), Margin = new Thickness(0, 8, 8, 8) };
        buttons.Children.Add(reset); buttons.Children.Add(export); panel.Children.Add(buttons);
        panel.Children.Add(plot);
        if (!string.IsNullOrWhiteSpace(data.Config.CategoryField))
        {
            var legend = new WrapPanel();
            foreach (var pair in plot.CategoryColors)
            {
                var entry = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 12, 4) };
                entry.Children.Add(new System.Windows.Shapes.Rectangle { Width = 12, Height = 12, Fill = pair.Value, Margin = new Thickness(0, 0, 4, 0) });
                entry.Children.Add(new TextBlock { Text = pair.Key }); legend.Children.Add(entry);
            }
            panel.Children.Add(new ScrollViewer { Content = legend, MaxHeight = 140, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        }
        panel.Children.Add(new TextBlock { Text = plot.Legend, TextWrapping = TextWrapping.Wrap, MaxWidth = 900 });
        export.Click += (_, _) =>
        {
            var dialog = new SaveFileDialog { Filter = "PNG 图片|*.png", FileName = "空间可视化.png" };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                SavePlotPng(CreateSpatialContent(data), dialog.FileName);
                File.WriteAllText(dialog.FileName + ".crs.txt", $"CRS: {data.Config.CoordinateReferenceSystem}\nX: {data.Config.XField}; Y: {data.Config.YField}\n{data.Message}");
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "导出失败"); }
        };
        return panel;
    }
}
