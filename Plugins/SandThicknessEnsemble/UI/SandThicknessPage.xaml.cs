using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using 插件驱动的科研算法集成平台.Models;
using 插件驱动的科研算法集成平台.Sdk;

namespace SandThicknessEnsemble.Plugin.UI;

/// <summary>插件页面入口：基座通过 plugin.json 的 ui.entryType 找到它。</summary>
public sealed class SandThicknessPageProvider : IPluginPageProvider
{
    public FrameworkElement CreateView(IPluginContext context) => new SandThicknessPage(context);
}

/// <summary>数据集文件夹条目。路径在算法侧还会再判定一次，这里只用于展示。</summary>
public sealed class DatasetFolderItem
{
    public string FolderPath { get; init; } = "";
    public string KindLabel { get; init; } = "";
}

/// <summary>
/// 砂厚预测插件页面。职责只有三件：收集数据集文件夹与参数、调用基座运行服务、展示日志与结果。
/// 页面里没有任何 Process / Python / Runner 逻辑（唯一例外是用资源管理器打开产物目录）。
/// </summary>
public partial class SandThicknessPage : UserControl
{
    private readonly IPluginContext _context;
    private readonly ObservableCollection<DatasetFolderItem> _folders = new();
    private string? _lastRunDirectory;

    /// <summary>最近一次参数优化得到的最优超参数；为 null 表示还没搜过。</summary>
    private JsonObject? _bestParameters;

    /// <summary>当前这次运行是不是参数优化（用于决定要不要提示“用最优参数正式复跑”）。</summary>
    private bool _isOptimizationRun;

    public SandThicknessPage(IPluginContext context)
    {
        _context = context;
        InitializeComponent();

        TitleText.Text = context.Plugin.Name;
        SubtitleText.Text =
            $"{context.Plugin.Description}\n能力：{context.Plugin.CapabilityId} · 版本：{context.Plugin.Version}";

        FolderList.ItemsSource = _folders;
        InitializeOptimizationUi();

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

    // ------------------------------------------------------------------
    // 数据集文件夹
    // ------------------------------------------------------------------

    private void AddRoot_Click(object sender, RoutedEventArgs e) => AddFolder("选择数据根目录（其下每个子目录是一个层位）");

    private void AddLayer_Click(object sender, RoutedEventArgs e) => AddFolder("选择层位子目录（目录内应含标签文件）");

    private void AddFolder(string title)
    {
        var picked = _context.PickFolder(title);
        if (string.IsNullOrWhiteSpace(picked)) return;

        var full = Path.GetFullPath(picked.Trim());
        if (!Directory.Exists(full))
        {
            ResultSummaryText.Text = $"目录不存在：{full}";
            return;
        }

        var existing = _folders.FirstOrDefault(x =>
            string.Equals(x.FolderPath, full, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            ResultSummaryText.Text = $"该目录已在列表中：{full}";
            return;
        }

        // 判定只看“目录内有没有标签文件”，与算法侧 _resolve_dataset 的规则保持一致。
        var label = string.IsNullOrWhiteSpace(LabelFileBox.Text) ? "砂厚.csv" : LabelFileBox.Text.Trim();
        var kind = File.Exists(Path.Combine(full, label)) ? "层位目录" : "数据根目录";

        _folders.Add(new DatasetFolderItem { FolderPath = full, KindLabel = kind });
        ResultSummaryText.Text = $"已添加（{kind}）：{full}";
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        var selected = FolderList.SelectedItems.Cast<DatasetFolderItem>().ToList();
        if (selected.Count == 0) return;
        foreach (var item in selected) _folders.Remove(item);
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => _folders.Clear();

    // ------------------------------------------------------------------
    // 运行
    // ------------------------------------------------------------------

    /// <summary>
    /// 收集界面上的数据集文件夹与参数，组装一次运行请求。
    /// 常规运行、参数优化、最优参数正式复跑三条路径共用，保证参数口径一致。
    /// </summary>
    private PluginInvocation? TryBuildInvocation(bool testModeOverride, bool? testModeValue = null)
    {
        if (_folders.Count == 0)
        {
            ResultSummaryText.Text = "请先添加至少一个数据集文件夹（数据根目录或层位子目录）。";
            return null;
        }

        // 数值参数逐项校验，避免把非法值送进 Python 才报错。
        if (!TryReadInt(NModelsBox, "集成模型数", 1, 64, out var nModels)) return null;
        if (!TryReadInt(EpochsBox, "训练轮数", 10, 20000, out var epochs)) return null;
        if (!TryReadInt(NTrialsBox, "调参搜索次数", 1, 200, out var nTrials)) return null;
        if (!TryReadInt(TopKBox, "保留属性数", 1, 64, out var topK)) return null;
        if (!TryReadInt(SeedBox, "随机种子", 0, int.MaxValue, out var seed)) return null;

        var invocation = new PluginInvocation();

        // folders 用数组传给算法；算法同时也接受 ; , 换行分隔的字符串。
        var folders = new JsonArray();
        foreach (var item in _folders) folders.Add(item.FolderPath);
        invocation.Parameters["folders"] = folders;

        invocation.Parameters["label_file"] = string.IsNullOrWhiteSpace(LabelFileBox.Text)
            ? "砂厚.csv"
            : LabelFileBox.Text.Trim();
        invocation.Parameters["layers"] = LayersBox.Text.Trim();
        invocation.Parameters["test_mode"] = testModeOverride
            ? testModeValue ?? false
            : TestModeBox.IsChecked == true;
        invocation.Parameters["no_clean"] = NoCleanBox.IsChecked == true;
        invocation.Parameters["skip_tune"] = SkipTuneBox.IsChecked == true;
        invocation.Parameters["use_xy_features"] = UseXyBox.IsChecked == true;
        invocation.Parameters["selected_only"] = SelectedOnlyBox.IsChecked == true;
        invocation.Parameters["n_models"] = nModels;
        invocation.Parameters["epochs"] = epochs;
        invocation.Parameters["n_trials"] = nTrials;
        invocation.Parameters["top_k"] = topK;
        invocation.Parameters["seed"] = seed;
        invocation.Parameters["device"] = (DeviceCombo.SelectedItem as ComboBoxItem)?.Content as string ?? "auto";
        return invocation;
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        var invocation = TryBuildInvocation(false);
        if (invocation is null) return;

        _isOptimizationRun = false;
        await ExecuteAsync(invocation);
    }

    /// <summary>统一的运行入口：清界面状态、置忙、调用基座运行、还原界面。</summary>
    private async Task ExecuteAsync(PluginInvocation invocation)
    {
        SetBusy(true);
        LogList.Items.Clear();
        ResultPanel.Children.Clear();
        RunProgress.Value = 0;
        ResultSummaryText.Text = _isOptimizationRun
            ? "参数优化中…（每次试验都会在日志里报告最优值）"
            : "运行中…（进度与日志会实时刷新）";
        try
        {
            await _context.RunAsync(invocation);
            // 结果统一在 OnRunCompleted 里渲染，避免两处逻辑不一致。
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

    private bool TryReadInt(TextBox box, string label, int min, int max, out int value)
    {
        if (!int.TryParse(box.Text.Trim(), out value))
        {
            ResultSummaryText.Text = $"「{label}」不是有效整数。";
            return false;
        }
        if (value < min || value > max)
        {
            ResultSummaryText.Text = $"「{label}」应在 {min} ~ {max} 之间。";
            return false;
        }
        return true;
    }

    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        StatusText.Text = "正在取消…";
        await _context.CancelAsync();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastRunDirectory) || !Directory.Exists(_lastRunDirectory)) return;
        // 仅用资源管理器打开目录，不涉及任何 Python 进程。
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_lastRunDirectory}\"") { UseShellExecute = true });
    }

    private void Home_Click(object sender, RoutedEventArgs e) => _context.GoHome();

    // ------------------------------------------------------------------
    // 参数优化
    // ------------------------------------------------------------------

    /// <summary>
    /// 按 plugin.json 的 optimization 声明填充下拉框。
    /// 插件没声明优化能力时整个“参数优化”入口都隐藏，保持和基座自动界面一致的行为。
    /// </summary>
    private void InitializeOptimizationUi()
    {
        var info = _context.Optimization;
        if (!info.Enabled)
        {
            OptimizationToggleButton.Visibility = Visibility.Collapsed;
            OptimizationPanel.Visibility = Visibility.Collapsed;
            return;
        }

        Fill(OptMethodCombo, info.Methods, info.DefaultMethod);
        Fill(OptMetricCombo, info.Metrics, info.DefaultMetric);
        Fill(OptValidationCombo, info.Validations, info.DefaultValidation);
        OptTrialsBox.Text = Math.Max(1, info.DefaultTrials).ToString();
        OptScopeText.Text = string.IsNullOrWhiteSpace(info.Scope)
            ? "搜索范围：由 plugin.json 的 optimization.parameters 决定。"
            : info.Scope;
        OptHintText.Text = "";
    }

    private static void Fill(ComboBox combo, IReadOnlyList<string> items, string? preferred)
    {
        combo.Items.Clear();
        foreach (var item in items) combo.Items.Add(new ComboBoxItem { Content = item });
        var index = 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i], preferred, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = index;
    }

    private static string ReadCombo(ComboBox combo, string fallback)
    {
        if (combo.SelectedItem is ComboBoxItem item && item.Content is string text && text.Length > 0)
            return text;
        return fallback;
    }

    private void OptimizationToggle_Click(object sender, RoutedEventArgs e)
    {
        var show = OptimizationPanel.Visibility != Visibility.Visible;
        OptimizationPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        OptimizationToggleButton.Content = show ? "收起优化面板" : "参数优化";
    }

    private async void OptimizationRun_Click(object sender, RoutedEventArgs e)
    {
        var info = _context.Optimization;
        if (!info.Enabled)
        {
            OptHintText.Text = "当前插件没有声明参数优化能力。";
            return;
        }

        if (!TryReadInt(OptTrialsBox, "优化试验次数", 1, 200, out var trials)) return;
        if (!TryReadInt(OptSeedBox, "搜索种子", 0, int.MaxValue, out var seed)) return;

        var method = ReadCombo(OptMethodCombo, info.DefaultMethod);
        var metric = ReadCombo(OptMetricCombo, info.DefaultMetric);
        var validation = ReadCombo(OptValidationCombo, info.DefaultValidation);

        var plan = _context.BuildOptimizationPlan(method, metric, validation, trials, seed);
        if (!plan.IsValid)
        {
            OptHintText.Text = "无法生成优化请求：" + (plan.Error ?? "未知原因");
            return;
        }

        // 试验强制按 test_mode 规模跑：用户要求试验阶段用小规模，最后再用最优参数正式复跑。
        // 同时打开“跳过超参搜索”，避免每次试验内部又做一遍阶段 9 搜索。
        var invocation = TryBuildInvocation(true, testModeValue: true);
        if (invocation is null) return;
        invocation.Parameters["skip_tune"] = true;

        invocation.RunMode = RunContext.ModeOptimization;
        invocation.Optimization = plan.Request!.DeepClone() as JsonObject;

        _isOptimizationRun = true;
        _bestParameters = null;
        OptRerunBestButton.IsEnabled = false;
        OptHintText.Text = plan.Scope;
        OptScopeText.Text = string.IsNullOrWhiteSpace(plan.Scope) ? OptScopeText.Text : plan.Scope;

        await ExecuteAsync(invocation);

        if (_isOptimizationRun && _bestParameters is null)
        {
            // 优化没成功时清掉标志，避免后续常规运行被误当成优化。
            _isOptimizationRun = false;
        }
    }

    /// <summary>用最近一次优化得到的最优超参数，按正式规模（关闭 test_mode）再跑一次。</summary>
    private async void OptimizationRerunBest_Click(object sender, RoutedEventArgs e)
    {
        if (_bestParameters is null)
        {
            OptHintText.Text = "还没有可用的最优参数，请先完成一次参数优化。";
            return;
        }

        var invocation = TryBuildInvocation(true, testModeValue: false);
        if (invocation is null) return;

        foreach (var pair in _bestParameters)
        {
            if (pair.Value is null) continue;
            invocation.Parameters[pair.Key] = pair.Value.DeepClone();
        }

        _isOptimizationRun = false;
        await ExecuteAsync(invocation);
    }

    /// <summary>从运行结果里取出优化摘要，缓存最优超参数并渲染一行说明。</summary>
    private void RenderOptimizationBlock(PluginRunOutcome outcome)
    {
        var block = outcome.Result?.Optimization;
        if (block is null) return;

        if (block["bestParameters"] is JsonObject best)
        {
            _bestParameters = (JsonObject)best.DeepClone();
            OptRerunBestButton.IsEnabled = true;
        }

        var label = block["metricLabel"]?.GetValue<string>() ?? block["metric"]?.GetValue<string>() ?? "指标";
        var valueText = block["bestValue"]?.ToJsonString() ?? "";
        var trial = block["bestTrial"]?.ToJsonString() ?? "";
        var count = block["trialCount"]?.ToJsonString() ?? "";

        var lines = new List<string>
        {
            $"参数优化：共 {count} 次试验，第 {trial} 次试验给出最优 {label} = {valueText}"
        };
        if (_bestParameters is not null)
        {
            var pairs = _bestParameters.Select(x => $"{x.Key}={x.Value?.ToJsonString()}");
            lines.Add("最优超参数：" + string.Join("，", pairs));
        }

        ResultPanel.Children.Add(new TextBlock
        {
            Text = string.Join("\n", lines),
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 0)
        });
        OptHintText.Text = lines[^1];
    }

    // ------------------------------------------------------------------
    // 基座事件
    // ------------------------------------------------------------------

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

        _lastRunDirectory = outcome.RunDirectory;
        OpenFolderButton.IsEnabled = !string.IsNullOrWhiteSpace(outcome.RunDirectory)
                                     && Directory.Exists(outcome.RunDirectory);

        ResultPanel.Children.Clear();
        ResultSummaryText.Text = string.IsNullOrWhiteSpace(outcome.Summary) ? "（没有摘要）" : outcome.Summary;

        if (!string.IsNullOrWhiteSpace(outcome.Error))
        {
            ResultPanel.Children.Add(new TextBlock
            {
                Text = "错误：" + outcome.Error,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.Firebrick,
                Margin = new Thickness(0, 8, 0, 0)
            });
        }

        if (outcome.Result is null) return;

        // 参数优化摘要排在最前面：最优超参数、最优指标、试验次数。
        RenderOptimizationBlock(outcome);

        // 表格结果（多数据集精度对比 + 每个数据集的明细）
        foreach (var item in outcome.Result.Results)
        {
            if (item.Rows.Count == 0) continue;
            ResultPanel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(item.Title) ? "结果表" : item.Title,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 12, 0, 4)
            });
            ResultPanel.Children.Add(BuildTable(item.Columns, item.Rows));
        }

        // 指标（键值对）放在表格后面，作为速览
        if (outcome.Result.Metrics.Count > 0)
        {
            var metricsText = string.Join("  ·  ", outcome.Result.Metrics.Select(x => $"{x.Key}={x.Value}"));
            ResultPanel.Children.Add(new TextBlock
            {
                Text = "指标：" + metricsText,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.8,
                Margin = new Thickness(0, 12, 0, 0)
            });
        }

        if (outcome.Result.Artifacts.Count > 0)
        {
            const int limit = 40;
            var shown = outcome.Result.Artifacts.Take(limit).Select(x => $"{x.Name}");
            var suffix = outcome.Result.Artifacts.Count > limit
                ? $"…（共 {outcome.Result.Artifacts.Count} 个文件，完整清单见产物目录）"
                : "";
            ResultPanel.Children.Add(new TextBlock
            {
                Text = "结果文件：" + string.Join("；", shown) + suffix,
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

    /// <summary>把表格画成只读网格，避免依赖 DataGrid 的列绑定细节。</summary>
    private static FrameworkElement BuildTable(IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        for (var c = 0; c < columns.Count; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 76 });

        for (var r = 0; r <= rows.Count; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var c = 0; c < columns.Count; c++)
        {
            var header = new TextBlock
            {
                Text = columns[c],
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 2, 16, 2)
            };
            Grid.SetRow(header, 0);
            Grid.SetColumn(header, c);
            grid.Children.Add(header);
        }

        for (var r = 0; r < rows.Count; r++)
        {
            for (var c = 0; c < columns.Count; c++)
            {
                var cell = new TextBlock
                {
                    Text = c < rows[r].Count ? rows[r][c] : "",
                    Margin = new Thickness(0, 2, 16, 2)
                };
                Grid.SetRow(cell, r + 1);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }

        return new Border
        {
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.LightGray,
            Padding = new Thickness(8, 2, 8, 2),
            Child = grid
        };
    }

    private void SetBusy(bool busy)
    {
        RunButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        AddRootButton.IsEnabled = !busy;
        AddLayerButton.IsEnabled = !busy;
        RemoveButton.IsEnabled = !busy;
        ClearButton.IsEnabled = !busy;
        FolderList.IsEnabled = !busy;

        LayersBox.IsEnabled = !busy;
        LabelFileBox.IsEnabled = !busy;
        NModelsBox.IsEnabled = !busy;
        EpochsBox.IsEnabled = !busy;
        NTrialsBox.IsEnabled = !busy;
        TopKBox.IsEnabled = !busy;
        SeedBox.IsEnabled = !busy;
        DeviceCombo.IsEnabled = !busy;
        TestModeBox.IsEnabled = !busy;
        NoCleanBox.IsEnabled = !busy;
        SkipTuneBox.IsEnabled = !busy;
        UseXyBox.IsEnabled = !busy;
        SelectedOnlyBox.IsEnabled = !busy;

        // 参数优化面板：运行中一律禁用，避免并发提交。
        OptimizationToggleButton.IsEnabled = !busy;
        OptMethodCombo.IsEnabled = !busy;
        OptMetricCombo.IsEnabled = !busy;
        OptValidationCombo.IsEnabled = !busy;
        OptTrialsBox.IsEnabled = !busy;
        OptSeedBox.IsEnabled = !busy;
        OptRunButton.IsEnabled = !busy;
        // “正式复跑”只在空闲且已有最优参数时可用。
        OptRerunBestButton.IsEnabled = !busy && _bestParameters is not null;

        // 不在结束时改写 StatusText：运行结果的状态由 OnRunCompleted 写入，
        // 这里再写“就绪”会把“运行成功/运行失败”冲掉。
        if (busy) StatusText.Text = "运行中…";
    }
}
