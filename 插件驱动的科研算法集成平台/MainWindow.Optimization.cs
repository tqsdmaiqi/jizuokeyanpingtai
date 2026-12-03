using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using 插件驱动的科研算法集成平台.Models;
using 插件驱动的科研算法集成平台.Sdk;
using 插件驱动的科研算法集成平台.Services;

namespace 插件驱动的科研算法集成平台;

/// <summary>
/// 超参数优化的界面接线。只使用现有算法工作区里的运行区域，
/// 不新建独立页面；试验执行复用已有的 Python Runner 与运行管线。
/// </summary>
public partial class MainWindow
{
    private readonly HyperparameterOptimizationService _optimization = new();
    /// <summary>上次优化时冻结的上下文（插件、试验清单、数据集隔离键）。</summary>
    private PendingOptimization? _pendingOptimization;
    /// <summary>最近一次完成、且被界面认可的最优结果。</summary>
    private OptimizationRecord? _lastOptimizationRecord;
    /// <summary>记录提示的缓存键，避免每次刷新都去读磁盘。</summary>
    private string? _optimizationHintKey;
    /// <summary>当前插件的搜索空间是否可用。</summary>
    private bool _optimizationReady;
    /// <summary>初始化 / 程序化赋值期间抑制界面校验回调。</summary>
    private bool _suppressOptimizationEvents;
    private readonly List<string> _optimizationTrace = new();

    /// <summary>一次优化任务的冻结上下文。</summary>
    private sealed class PendingOptimization
    {
        public required PluginEntry Plugin { get; init; }
        public required OptimizationRequestSpec Spec { get; init; }
        public required string IsolationKey { get; init; }
        public required string DatasetFingerprint { get; init; }
        public required string InputPath { get; init; }
        public required string Target { get; init; }
        public required List<string> Features { get; init; }
        public required JsonObject BaseParameters { get; init; }
    }

    /// <summary>下拉框条目：Id 是协议里的标识，Display 是给用户看的中文名。</summary>
    private sealed class OptimizationOption
    {
        public OptimizationOption(string id, string display)
        {
            Id = id;
            Display = display;
        }

        public string Id { get; }
        public string Display { get; }

        public override string ToString() => Display;
    }

    // ---------- 面板刷新 ----------

    /// <summary>XAML 里的命名控件在 InitializeComponent 期间尚未全部赋值，这里统一做空判断。</summary>
    private bool OptimizationUiReady() =>
        OptimizationPanel is not null
        && OptimizeHyperparametersButton is not null
        && OptimizationMethodCombo is not null
        && OptimizationMetricCombo is not null
        && OptimizationValidationCombo is not null
        && OptimizationTrialsBox is not null
        && OptimizationSeedBox is not null
        && OptimizationScopeText is not null
        && OptimizationErrorText is not null
        && StartOptimizationButton is not null
        && ApplyBestParametersButton is not null
        && CloseOptimizationResultButton is not null
        && OptimizationStatusText is not null;

    /// <summary>
    /// 切换插件后重建优化面板：只有插件声明了 optimization 且存在可用搜索空间时才出现入口。
    /// 参数类型、默认值、取值范围全部来自 plugin.json，基座不写死任何算法参数。
    /// </summary>
    private void RefreshOptimizationPanel()
    {
        if (!OptimizationUiReady()) return;

        var plugin = _selectedPlugin;
        var config = plugin?.Manifest.Optimization;
        var supported = plugin is not null && plugin.IsValid && config is { Enabled: true };

        _suppressOptimizationEvents = true;
        try
        {
            _optimizationTrace.Clear();
            _optimizationHintKey = null;
            _lastOptimizationRecord = null;
            _pendingOptimization = null;
            OptimizationPanel.Visibility = Visibility.Collapsed;
            ApplyBestParametersButton.Visibility = Visibility.Collapsed;
            CloseOptimizationResultButton.Visibility = Visibility.Collapsed;
            OptimizationStatusText.Text = "";
            OptimizationErrorText.Text = "";
            OptimizationErrorText.Visibility = Visibility.Collapsed;

            if (!supported || plugin is null || config is null)
            {
                _optimizationReady = false;
                OptimizeHyperparametersButton.Visibility = Visibility.Collapsed;
                OptimizeHyperparametersButton.ToolTip = "该算法未声明参数优化信息。";
                OptimizeHyperparametersButton.IsEnabled = false;
                OptimizationScopeText.Text = "";
                OptimizationMethodCombo.ItemsSource = null;
                OptimizationMetricCombo.ItemsSource = null;
                OptimizationValidationCombo.ItemsSource = null;
                StartOptimizationButton.IsEnabled = false;
                return;
            }

            var methods = (config.Methods.Count > 0 ? config.Methods : new List<string> { "random" })
                .Select(x => new OptimizationOption(x, HyperparameterOptimizationService.MethodLabel(x)))
                .ToList();
            OptimizationMethodCombo.ItemsSource = methods;
            OptimizationMethodCombo.SelectedIndex = 0;

            var metrics = (config.SupportedMetrics.Count > 0 ? config.SupportedMetrics : new List<string> { config.DefaultMetric })
                .Select(x => new OptimizationOption(x, HyperparameterOptimizationService.MetricLabel(x)))
                .ToList();
            OptimizationMetricCombo.ItemsSource = metrics;
            OptimizationMetricCombo.SelectedItem =
                metrics.FirstOrDefault(x => string.Equals(x.Id, config.DefaultMetric, StringComparison.OrdinalIgnoreCase))
                ?? metrics[0];

            var validations = (config.SupportedValidation.Count > 0 ? config.SupportedValidation : new List<string> { config.DefaultValidation })
                .Select(x => new OptimizationOption(x, HyperparameterOptimizationService.ValidationLabel(x)))
                .ToList();
            OptimizationValidationCombo.ItemsSource = validations;
            OptimizationValidationCombo.SelectedItem =
                validations.FirstOrDefault(x => string.Equals(x.Id, config.DefaultValidation, StringComparison.OrdinalIgnoreCase))
                ?? validations[0];

            OptimizationTrialsBox.Text = (config.DefaultTrials > 0 ? config.DefaultTrials : 20).ToString(CultureInfo.InvariantCulture);
            OptimizationSeedBox.Text = "42";

            var domains = _optimization.DescribeDomains(plugin.Manifest, out var skipped);
            _optimizationReady = domains.Count > 0;
            OptimizationScopeText.Text = HyperparameterOptimizationService.DescribeScope(domains, skipped);

            OptimizeHyperparametersButton.Visibility = Visibility.Visible;
            OptimizeHyperparametersButton.ToolTip = "在当前数据上试若干组参数，取指标最好的一组。";
        }
        finally
        {
            _suppressOptimizationEvents = false;
        }

        RevalidateOptimizationForm();
    }

    /// <summary>运行按钮状态变化时同步优化按钮：运行中禁用，保证同一时刻只有一个 Python 任务。</summary>
    private void RefreshOptimizationButtonState(bool customUiVisible)
    {
        if (OptimizeHyperparametersButton is null) return;

        var plugin = _selectedPlugin;
        var supported = !customUiVisible && plugin is not null && plugin.IsValid && plugin.SupportsOptimization;
        OptimizeHyperparametersButton.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        OptimizeHyperparametersButton.IsEnabled = supported && !_isRunning;
        if (!supported && OptimizationPanel is not null)
            OptimizationPanel.Visibility = Visibility.Collapsed;

        RefreshOptimizationRecordHint();
        RevalidateOptimizationForm();
    }

    // ---------- 事件处理器 ----------

    private void OptimizeHyperparameters_Click(object sender, RoutedEventArgs e)
    {
        if (!OptimizationUiReady()) return;

        var show = OptimizationPanel.Visibility != Visibility.Visible;
        OptimizationPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;

        RefreshOptimizationRecordHint();
        RevalidateOptimizationForm();
    }

    private void OptimizationConfig_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressOptimizationEvents) return;
        RevalidateOptimizationForm();
    }

    private async void StartOptimization_Click(object sender, RoutedEventArgs e)
    {
        // 与「运行算法」共用同一把原子闸门，避免两个入口同时启动 Python 进程。
        if (Interlocked.CompareExchange(ref _runGate, 1, 0) != 0)
        {
            SetOptimizationStatus("已有任务在运行，忽略本次优化请求。", isError: true);
            return;
        }

        try
        {
            await RunOptimizationCoreAsync();
        }
        finally
        {
            Interlocked.Exchange(ref _runGate, 0);
        }
    }

    private void ApplyBestParameters_Click(object sender, RoutedEventArgs e)
    {
        var plugin = _selectedPlugin;
        var record = _lastOptimizationRecord;
        if (plugin is null || record is null || _parameterForm is null)
        {
            SetOptimizationStatus("当前没有可回填的最优参数。", isError: true);
            return;
        }

        if (!string.Equals(record.PluginId, plugin.Id, StringComparison.OrdinalIgnoreCase))
        {
            SetOptimizationStatus("该最优参数来自另一个插件，不能直接回填。", isError: true);
            return;
        }

        // 以用户当前参数为底，只覆盖被搜索的那几个参数，其它设置保持不变。
        var merged = _parameterForm.Collect();
        foreach (var pair in record.BestParameters)
        {
            if (string.IsNullOrWhiteSpace(pair.Key)) continue;
            merged[pair.Key] = pair.Value?.DeepClone();
        }

        BuildParameterForm(plugin, merged);
        SaveCurrentState();
        SetOptimizationStatus("已把最优参数写入参数配置：" + HyperparameterOptimizationService.DescribeBest(record));
        AddLog("已回填参数优化的最优参数到参数配置。");
    }

    private void CloseOptimizationResult_Click(object sender, RoutedEventArgs e)
    {
        _lastOptimizationRecord = null;
        if (ApplyBestParametersButton is not null) ApplyBestParametersButton.Visibility = Visibility.Collapsed;
        if (CloseOptimizationResultButton is not null) CloseOptimizationResultButton.Visibility = Visibility.Collapsed;
        if (OptimizationStatusText is not null) OptimizationStatusText.Text = "";
    }

    // ---------- 校验 ----------

    private string? ValidateOptimizationForm()
    {
        var plugin = _selectedPlugin;
        if (plugin is null || !plugin.IsValid) return "插件无效。";
        if (plugin.Manifest.Optimization is null || !plugin.Manifest.Optimization.Enabled)
            return "该算法未声明参数优化信息。";
        if (!_optimizationReady) return "当前插件没有可搜索的参数。";
        if (OptimizationMethodCombo.SelectedItem is null) return "请选择搜索方法。";
        if (OptimizationMetricCombo.SelectedItem is null) return "请选择优化指标。";
        if (OptimizationValidationCombo.SelectedItem is null) return "请选择验证策略。";

        var trialsText = OptimizationTrialsBox.Text.Trim();
        if (!int.TryParse(trialsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var trials))
            return "搜索次数必须是整数。";
        if (trials < 1) return "搜索次数至少为 1。";
        if (trials > 200) return "搜索次数上限为 200，避免一次优化耗时过长。";

        var seedText = OptimizationSeedBox.Text.Trim();
        if (!int.TryParse(seedText, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            return "随机种子必须是整数。";
        return null;
    }

    private void RevalidateOptimizationForm()
    {
        if (!OptimizationUiReady() || _suppressOptimizationEvents) return;

        var problem = ValidateOptimizationForm();
        StartOptimizationButton.IsEnabled = problem is null && !_isRunning;
        StartOptimizationButton.Content = _isRunning ? "优化中…" : "开始优化";
        OptimizationErrorText.Text = problem ?? "";
        OptimizationErrorText.Visibility = string.IsNullOrWhiteSpace(problem) ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------- 执行 ----------

    private async Task RunOptimizationCoreAsync()
    {
        if (_isRunning || _selectedPlugin is null || _parameterForm is null) return;
        var plugin = _selectedPlugin;

        var problem = ValidateOptimizationForm();
        if (problem is not null)
        {
            SetOptimizationStatus(problem, isError: true);
            return;
        }

        var error = ValidateBeforeRun(plugin);
        if (error is not null)
        {
            SetRunStatus("无法优化", "DangerBrush");
            AddLog($"无法优化：{error}");
            SetOptimizationStatus(error, isError: true);
            return;
        }

        var method = (OptimizationMethodCombo.SelectedItem as OptimizationOption)?.Id ?? "random";
        var metric = (OptimizationMetricCombo.SelectedItem as OptimizationOption)?.Id ?? "rmse";
        var validation = (OptimizationValidationCombo.SelectedItem as OptimizationOption)?.Id ?? "holdout";
        int.TryParse(OptimizationTrialsBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var trials);
        int.TryParse(OptimizationSeedBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seed);

        OptimizationRequestSpec spec;
        try
        {
            spec = _optimization.BuildRequest(plugin.Manifest, method, metric, validation, trials, seed);
        }
        catch (Exception ex)
        {
            SetOptimizationStatus(ex.Message, isError: true);
            return;
        }

        JsonObject inputs;
        JsonObject parameters;
        try
        {
            _selectedFeatures = new HashSet<string>(CurrentSelectedFeatures(), StringComparer.Ordinal);
            inputs = BuildInputs(plugin);
            parameters = _parameterForm.Collect();
        }
        catch (Exception ex)
        {
            SetRunStatus("输入不完整", "DangerBrush");
            AddLog($"输入不完整：{ex.Message}");
            SetOptimizationStatus($"输入不完整：{ex.Message}", isError: true);
            return;
        }

        // 冻结本次优化的数据集标识：优化结果之后只认这份数据的组合。
        var inputPath = _selectedInputPath ?? "";
        var target = _selectedTarget ?? "";
        var features = _selectedFeatures.OrderBy(x => x, StringComparer.Ordinal).ToList();
        var fingerprint = InputFingerprint.Compute(inputPath);
        var isolationKey = HyperparameterOptimizationService.BuildIsolationKey(plugin, fingerprint, target, features);
        _pendingOptimization = new PendingOptimization
        {
            Plugin = plugin,
            Spec = spec,
            IsolationKey = isolationKey,
            DatasetFingerprint = fingerprint,
            InputPath = inputPath,
            Target = target,
            Features = features,
            BaseParameters = (JsonObject)parameters.DeepClone()
        };

        _optimizationTrace.Clear();
        _lastOptimizationRecord = null;
        ApplyBestParametersButton.Visibility = Visibility.Collapsed;
        CloseOptimizationResultButton.Visibility = Visibility.Collapsed;
        SetOptimizationTrace($"开始参数优化：{HyperparameterOptimizationService.MethodLabel(spec.Method)}，"
            + $"共 {spec.TrialCount} 次试验，指标 {spec.MetricLabel}，种子 {spec.Seed}。");

        var outcome = await RunPipelineAsync(
            plugin,
            inputs,
            parameters,
            RunContext.ModeOptimization,
            spec.ToJson());

        var pending = _pendingOptimization;
        _pendingOptimization = null;
        if (pending is null) return;

        if (outcome.Result?.Optimization is not JsonObject block)
        {
            var reason = string.IsNullOrWhiteSpace(outcome.Summary) ? "优化没有产出结果。" : outcome.Summary;
            SetOptimizationStatus("参数优化未完成：" + reason, isError: true);
            return;
        }

        try
        {
            var record = _optimization.BuildRecord(
                pending.Plugin,
                _projects.CurrentProject,
                pending.IsolationKey,
                pending.DatasetFingerprint,
                pending.InputPath,
                pending.Target,
                pending.Features,
                outcome.RunId ?? "",
                pending.BaseParameters,
                block);
            var savedPath = _optimization.SaveRecord(_projects.CurrentProject, pending.Plugin, record);
            _lastOptimizationRecord = record;
            _optimizationHintKey = record.IsolationKey;
            SetOptimizationStatus("优化完成：" + HyperparameterOptimizationService.DescribeBest(record)
                + $"\n记录已保存：{savedPath}");
            ApplyBestParametersButton.Visibility = Visibility.Visible;
            CloseOptimizationResultButton.Visibility = Visibility.Visible;
            AddLog($"参数优化完成：{HyperparameterOptimizationService.DescribeBest(record)}");
            LogLine($"优化记录：{savedPath}");
        }
        catch (Exception ex)
        {
            // 结果渲染成功但归档失败时，仍然把最优参数交给界面，避免白跑一次。
            SetOptimizationStatus($"优化已完成，但记录保存失败：{ex.Message}", isError: true);
            AddLog($"优化记录保存失败：{ex.Message}");
        }
    }

    // ---------- Python 事件 ----------

    /// <summary>处理优化流程的进度事件；事件通道与常规运行完全一致，不新增协议。</summary>
    private void HandleOptimizationEvent(PythonEvent evt, RunContext context)
    {
        var data = evt.Data;
        switch (evt.Type)
        {
            case "trial_started":
                {
                    var index = ReadInt(data, "index");
                    var total = ReadInt(data, "total");
                    if (total > 0)
                    {
                        RunProgress.Value = Math.Clamp((index - 1) * 100.0 / total, 0, 100);
                        SetRunStatus($"参数优化 {index}/{total}", "PrimaryBrush");
                    }
                    break;
                }
            case "trial_completed":
                {
                    var index = ReadInt(data, "index");
                    var total = ReadInt(data, "total");
                    var status = ReadString(data, "status") ?? "success";
                    var metric = ReadString(data, "metric") ?? "rmse";
                    var value = ReadDouble(data, "value");
                    var label = HyperparameterOptimizationService.MetricLabel(metric);
                    var valueText = value is null ? "NA" : value.Value.ToString("0.####", CultureInfo.InvariantCulture);
                    if (total > 0) RunProgress.Value = Math.Clamp(index * 100.0 / total, 0, 100);
                    var error = ReadString(data, "error");
                    var line = status == "success"
                        ? $"第 {index}/{total} 次试验：{label} = {valueText}"
                        : $"第 {index}/{total} 次试验失败：{error}";
                    SetOptimizationTrace(line);
                    _runs.AppendLog(context, line);
                    break;
                }
            case "best_updated":
                {
                    var index = ReadInt(data, "index");
                    var metric = ReadString(data, "metric") ?? "rmse";
                    var value = ReadDouble(data, "value");
                    var label = HyperparameterOptimizationService.MetricLabel(metric);
                    var valueText = value is null ? "NA" : value.Value.ToString("0.####", CultureInfo.InvariantCulture);
                    SetOptimizationTrace($"当前最优：第 {index} 次试验 {label} = {valueText}");
                    break;
                }
            case "optimization_completed":
                {
                    var total = ReadInt(data, "total");
                    var metric = ReadString(data, "metric") ?? "rmse";
                    var value = ReadDouble(data, "value");
                    var bestTrial = ReadInt(data, "bestTrial");
                    var label = HyperparameterOptimizationService.MetricLabel(metric);
                    var valueText = value is null ? "NA" : value.Value.ToString("0.####", CultureInfo.InvariantCulture);
                    RunProgress.Value = 100;
                    SetOptimizationTrace($"搜索结束：共 {total} 次试验，最优 {label} = {valueText}（第 {bestTrial} 次试验）");
                    break;
                }
        }
    }

    private void SetOptimizationTrace(string line)
    {
        _optimizationTrace.Add(line);
        while (_optimizationTrace.Count > 6) _optimizationTrace.RemoveAt(0);
        SetOptimizationStatus(string.Join("\n", _optimizationTrace));
    }

    private void SetOptimizationStatus(string text, bool isError = false)
    {
        if (OptimizationStatusText is null) return;
        OptimizationStatusText.Text = text;
        OptimizationStatusText.Foreground = isError
            ? (Brush)FindResource("DangerBrush")
            : (Brush)FindResource("TextMutedBrush");
    }

    private static JsonElement? AsObject(JsonElement? data) =>
        data is not null && data.Value.ValueKind == JsonValueKind.Object ? data : null;

    private static int ReadInt(JsonElement? data, string name)
    {
        var root = AsObject(data);
        if (root is null || !root.Value.TryGetProperty(name, out var node)) return 0;
        return node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out var value) ? value : 0;
    }

    private static double? ReadDouble(JsonElement? data, string name)
    {
        var root = AsObject(data);
        if (root is null || !root.Value.TryGetProperty(name, out var node)) return null;
        if (node.ValueKind != JsonValueKind.Number) return null;
        return node.TryGetDouble(out var value) ? value : null;
    }

    private static string? ReadString(JsonElement? data, string name)
    {
        var root = AsObject(data);
        if (root is null || !root.Value.TryGetProperty(name, out var node)) return null;
        return node.ValueKind == JsonValueKind.String ? node.GetString() : null;
    }

    // ---------- 已有优化记录提示 ----------

    /// <summary>
    /// 当前数据集如果已经有匹配的优化记录，就把最优参数提示出来（需要用户点按钮才回填）。
    /// 数据集、目标列、特征或插件版本任一变化，隔离键就不同，旧记录不会命中。
    /// </summary>
    private void RefreshOptimizationRecordHint()
    {
        if (!OptimizationUiReady()) return;
        // 面板没打开且手里没有结果时不必读磁盘指纹，避免每次刷新按钮都做一次 IO。
        if (OptimizationPanel.Visibility != Visibility.Visible && _lastOptimizationRecord is null) return;

        var plugin = _selectedPlugin;
        if (plugin is null || !plugin.SupportsOptimization
            || string.IsNullOrWhiteSpace(_selectedInputPath) || string.IsNullOrWhiteSpace(_selectedTarget))
        {
            if (_optimizationHintKey is not null && _lastOptimizationRecord is null)
            {
                _optimizationHintKey = null;
            }
            return;
        }

        var fingerprint = InputFingerprint.Compute(_selectedInputPath);
        var features = CurrentSelectedFeatures();
        if (features.Count == 0) return;

        var key = HyperparameterOptimizationService.BuildIsolationKey(plugin, fingerprint, _selectedTarget, features);
        if (string.Equals(key, _optimizationHintKey, StringComparison.Ordinal)) return;
        _optimizationHintKey = key;

        var existing = _optimization.TryLoadRecord(_projects.CurrentProject, plugin, key);
        _lastOptimizationRecord = existing;
        if (existing is null)
        {
            ApplyBestParametersButton.Visibility = Visibility.Collapsed;
            CloseOptimizationResultButton.Visibility = Visibility.Collapsed;
            if (OptimizationStatusText is not null && !_isRunning) OptimizationStatusText.Text = "";
            return;
        }

        SetOptimizationStatus("当前数据集已有优化记录：" + HyperparameterOptimizationService.DescribeBest(existing));
        ApplyBestParametersButton.Visibility = Visibility.Visible;
        CloseOptimizationResultButton.Visibility = Visibility.Visible;
    }

    // ---------- 供插件自定义界面调用 ----------

    /// <summary>
    /// 把插件的 optimization 声明翻译成插件界面能直接用的描述。
    /// 自定义界面的插件不走基座的优化面板，但仍复用同一份声明与同一套搜索空间推导。
    /// </summary>
    private PluginOptimizationInfo BuildPluginOptimizationInfo(PluginEntry plugin)
    {
        var config = plugin.Manifest.Optimization;
        var domains = _optimization.DescribeDomains(plugin.Manifest, out var skipped);
        var enabled = plugin.IsValid && config is { Enabled: true } && domains.Count > 0;

        return new PluginOptimizationInfo
        {
            Enabled = enabled,
            Methods = config is { Methods.Count: > 0 } ? config.Methods : new List<string> { "random" },
            Metrics = config is { SupportedMetrics.Count: > 0 }
                ? config.SupportedMetrics
                : new List<string> { config?.DefaultMetric ?? "rmse" },
            Validations = config is { SupportedValidation.Count: > 0 }
                ? config.SupportedValidation
                : new List<string> { config?.DefaultValidation ?? "holdout" },
            DefaultMethod = config is { Methods.Count: > 0 } ? config.Methods[0] : "random",
            DefaultMetric = string.IsNullOrWhiteSpace(config?.DefaultMetric) ? "rmse" : config!.DefaultMetric,
            DefaultValidation = string.IsNullOrWhiteSpace(config?.DefaultValidation) ? "holdout" : config!.DefaultValidation,
            DefaultTrials = config is { DefaultTrials: > 0 } ? config.DefaultTrials : 20,
            Scope = HyperparameterOptimizationService.DescribeScope(domains, skipped)
        };
    }

    /// <summary>
    /// 生成一次参数优化请求。试验清单由基座按 plugin.json 采样，插件界面只提交选择项，
    /// 这样「试验怎么取」只有一套实现，和基座优化面板完全一致。
    /// </summary>
    private PluginOptimizationPlan BuildPluginOptimizationPlan(
        PluginEntry plugin, string method, string metric, string validation, int trialCount, int seed)
    {
        var domains = _optimization.DescribeDomains(plugin.Manifest, out var skipped);
        var scope = HyperparameterOptimizationService.DescribeScope(domains, skipped);
        if (!plugin.IsValid || plugin.Manifest.Optimization is not { Enabled: true })
        {
            return new PluginOptimizationPlan { Scope = scope, Error = "该算法未声明参数优化能力。" };
        }
        if (domains.Count == 0)
        {
            return new PluginOptimizationPlan { Scope = scope, Error = "当前插件没有可搜索的参数。" };
        }
        if (trialCount <= 0)
        {
            return new PluginOptimizationPlan { Scope = scope, Error = "试验次数必须大于 0。" };
        }

        try
        {
            var spec = _optimization.BuildRequest(
                plugin.Manifest, method, metric, validation, trialCount, seed);
            return new PluginOptimizationPlan { Request = spec.ToJson(), Scope = scope };
        }
        catch (Exception ex)
        {
            return new PluginOptimizationPlan { Scope = scope, Error = ex.Message };
        }
    }
}
