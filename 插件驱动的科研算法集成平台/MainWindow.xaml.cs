using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using 插件驱动的科研算法集成平台.Infrastructure;
using 插件驱动的科研算法集成平台.Models;
using 插件驱动的科研算法集成平台.Sdk;
using 插件驱动的科研算法集成平台.Services;

namespace 插件驱动的科研算法集成平台;

public partial class MainWindow : Window
{
    private readonly EnvironmentService _environments = new();
    private readonly PluginManagerService _plugins;
    private readonly CapabilityRegistryService _capabilities = new();
    private readonly ProjectService _projects = new();
    private readonly ParameterStateService _parameterState = new();
    private readonly TableInspectionService _tableInspector = new();
    private readonly CorrelationService _correlation = new();
    private readonly DataAnalysisService _dataAnalysis = new();
    private readonly ParameterRendererService _parameterRenderer = new();
    private readonly PythonRunnerService _pythonRunner = new();
    private readonly RunManagerService _runs = new();
    private readonly ResultExportService _exports = new();
    private readonly VisualizationTemplateRegistry _visualizations = new();
    private readonly FileCleanupService _fileCleanup = new();
    private readonly ObservableCollection<string> _logs = new();
    private readonly ObservableCollection<RunSummary> _history = new();
    /// <summary>当前展示结果里可被导出的条目（多格式导出用）。</summary>
    private readonly List<ExportItem> _exportItems = new();
    private List<ExportFormat> _exportFormats = new();
    private bool _suppressExportEvents;

    private PluginEntry? _selectedPlugin;
    private ParameterForm? _parameterForm;
    private TableInfo? _tableInfo;
    private string? _selectedInputPath;
    private string? _selectedTarget;
    /// <summary>参与相关性分析的属性（第一步选的候选，可以比建模特征多）。</summary>
    private HashSet<string> _analysisFeatures = new();
    /// <summary>真正进入建模的特征（第二步从相关性结果里挑出来的）。</summary>
    private HashSet<string> _selectedFeatures = new();
    private JsonObject? _correlationResult;
    /// <summary>平台级数据体检报告（字段类型/缺失/常量/相关性）。</summary>
    private DataAnalysisReport? _dataReport;
    private int _dataReportVersion;
    private readonly Dictionary<string, TextBox> _fileInputBoxes = new();

    private TextBox? _dataPathBox;
    private TextBlock? _dataErrorText;
    private ComboBox? _targetCombo;
    private bool _suppressTargetChange;
    private bool _suppressFeatureEvents;
    private bool _isAnalyzingCorrelation;
    private int _analysisVersion;

    private PythonRunHandle? _activeHandle;
    private RunContext? _currentRun;
    private RunContext? _lastResultContext;
    /// <summary>最近一次运行结果（供插件页面读取）。</summary>
    private PluginRunOutcome? _pluginOutcome;
    private bool _isRunning;
    private bool _cancelRequested;
    private bool _closing;
    /// <summary>运行闸门：0 = 空闲，1 = 已有任务占用。用原子交换防止连点启动重复任务。</summary>
    private int _runGate;
    private int _inspectVersion;
    private bool _suppressPluginSelection;
    private bool _suppressProjectEvent;
    private bool _suppressHistorySelection;
    private bool _suppressCategoryEvent;
    /// <summary>左侧导航当前选中的功能分组 id；"全部" 表示不筛选。</summary>
    private string _activeGroupId = "全部";
    /// <summary>左侧导航的领域分组缓存，同一分组复用同一实例，折叠状态不丢。</summary>
    private readonly Dictionary<string, PluginNavGroup> _navGroups = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>插件页面导航栈（算法库 → 插件页面 → 内部子页面）。</summary>
    private readonly PluginNavigationService _navigation = new();
    /// <summary>当前展示自定义界面的插件 id；非空表示内容区在显示插件自带的页面。</summary>
    private string? _hostPluginId;
    private PluginPageContext? _pluginContext;

    public MainWindow()
    {
        InitializeComponent();
        _plugins = new PluginManagerService(_environments, _capabilities);
        LogList.ItemsSource = _logs;
        RunHistoryList.ItemsSource = _history;
        // 导航页面统一渲染到基座内容区，插件不得自行创建窗口。
        _navigation.SetRenderer(RenderNavigationEntry);
        RestoreLayout();
    }

    /// <summary>
    /// 导航渲染回调：有页面就把内容区切到插件宿主，没有就回到原有工作区。
    /// 这是基座唯一知道“有插件页面存在”的地方，不按算法 id 做任何 if/else 分派。
    /// </summary>
    private void RenderNavigationEntry(PluginNavigationEntry? entry)
    {
        if (entry is null)
        {
            PluginHostPanel.Visibility = Visibility.Collapsed;
            WorkspaceScroll.Visibility = Visibility.Visible;
            PluginHostContent.Content = null;
            PluginHostTitle.Text = "";
            UpdateRunButtons();
            return;
        }

        WorkspaceScroll.Visibility = Visibility.Collapsed;
        PluginHostPanel.Visibility = Visibility.Visible;
        PluginHostTitle.Text = entry.Title;
        PluginHostContent.Content = entry.View;
        // 已经在插件首页时，返回按钮没有意义，只留“返回算法库”。
        PluginHostBackButton.Visibility = _navigation.CanGoBack ? Visibility.Visible : Visibility.Collapsed;
        // 插件页面自带运行/取消按钮，基座底部的那两个隐藏，避免两个入口同时可用。
        RunAlgorithmButton.Visibility = Visibility.Collapsed;
        CancelRunButton.Visibility = Visibility.Collapsed;
        ViewResultButton.Visibility = Visibility.Collapsed;
    }

    /// <summary>返回上一级；已在插件首页时回到算法库主页。</summary>
    private void PluginHostBack_Click(object sender, RoutedEventArgs e)
    {
        if (_navigation.CanGoBack && _navigation.Pop()) return;
        ReturnToAlgorithmLibrary();
    }

    /// <summary>“返回算法库”按钮。</summary>
    private void PluginHostHome_Click(object sender, RoutedEventArgs e) => ReturnToAlgorithmLibrary();

    /// <summary>收起插件页面，回到算法库主页。</summary>
    private void ReturnToAlgorithmLibrary()
    {
        _navigation.Reset();
        _pluginContext = null;
        _hostPluginId = null;
        _suppressPluginSelection = true;
        PluginList.SelectedItem = null;
        _suppressPluginSelection = false;
        ShowWelcome();
    }

    /// <summary>
    /// 给插件页面创建一个上下文。上下文只是把基座已有能力（运行管线 / 文件选择 / 导航 / 日志）
    /// 转给插件，不新建任何 Python 进程、不新建窗口。
    /// </summary>
    private PluginPageContext CreatePluginContext(PluginEntry plugin)
    {
        var bridge = new PluginHostBridge
        {
            Plugin = plugin,
            Templates = _plugins.InputTemplates.All,
            IsRunningFunc = () => _isRunning,
            LastOutcomeFunc = () => _pluginOutcome,
            ExecuteFunc = (invocation, ct) => ExecutePluginInvocationAsync(plugin, invocation, ct),
            CancelFunc = CancelActiveRunAsync,
            NavigateAction = (title, view) =>
                _navigation.Push(new PluginNavigationEntry { Title = title, View = view }),
            GoBackAction = () =>
            {
                if (!_navigation.CanGoBack || !_navigation.Pop()) ReturnToAlgorithmLibrary();
            },
            GoHomeAction = ReturnToAlgorithmLibrary,
            PickFileFunc = PickFileForPlugin,
            PickFolderFunc = PickFolderForPlugin,
            // 参数优化能力同样由基座按 plugin.json 推导，插件界面只负责展示与提交。
            OptimizationInfoFunc = () => BuildPluginOptimizationInfo(plugin),
            BuildOptimizationPlanFunc = (method, metric, validation, trials, seed) =>
                BuildPluginOptimizationPlan(plugin, method, metric, validation, trials, seed)
        };
        return new PluginPageContext(bridge);
    }

    /// <summary>插件页面上的运行按钮最终走到这里，转交基座统一的运行管线。</summary>
    private async Task<PluginRunOutcome> ExecutePluginInvocationAsync(
        PluginEntry plugin, PluginInvocation invocation, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _runGate, 1, 0) != 0)
            return new PluginRunOutcome { Status = "error", Summary = "已有任务在运行。", Error = "已有任务在运行。" };

        try
        {
            var inputs = BuildInputsFromInvocation(invocation);
            // 插件界面可以声明本次是常规运行还是参数优化；
            // 优化请求在不传时保持 null，基座就不会往 request.json 写 optimization 段。
            var outcome = await RunPipelineAsync(
                plugin, inputs, invocation.Parameters, invocation.RunMode, invocation.Optimization);
            _pluginOutcome = outcome;
            return outcome;
        }
        finally
        {
            Interlocked.Exchange(ref _runGate, 0);
        }
    }

    /// <summary>插件页面传入的调用 → 基座标准的 inputs 结构。</summary>
    private static JsonObject BuildInputsFromInvocation(PluginInvocation invocation)
    {
        var inputs = new JsonObject();
        foreach (var (key, value) in invocation.Inputs)
        {
            if (string.IsNullOrWhiteSpace(value.Path)) continue;
            var node = new JsonObject
            {
                ["path"] = value.Path,
                ["format"] = value.Format ?? Path.GetExtension(value.Path)
            };
            if (!string.IsNullOrWhiteSpace(value.Template)) node["template"] = value.Template;
            if (!string.IsNullOrWhiteSpace(value.Target) || value.Features.Count > 0)
            {
                var features = new JsonArray();
                foreach (var feature in value.Features) features.Add(feature);
                var fields = new JsonObject { ["features"] = features };
                if (!string.IsNullOrWhiteSpace(value.Target)) fields["target"] = value.Target;
                node["fields"] = fields;
            }
            inputs[key] = node;
        }
        return inputs;
    }

    /// <summary>插件页面请求取消：复用已有取消逻辑，不另建进程管理。</summary>
    private async Task CancelActiveRunAsync()
    {
        var handle = _activeHandle;
        if (handle is null) return;
        _cancelRequested = true;
        SetRunStatus("正在取消…", "WarningBrush");
        await handle.CancelAsync();
    }

    private string? PickFileForPlugin(string title, IReadOnlyList<string>? extensions)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = BuildFilter(extensions) };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private string? PickFolderForPlugin(string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            PopulateCorrelationMethods();
            AddLog($"资源根目录：{AppPaths.Root}");
            _environments.Reload();
            _capabilities.Reload();
            if (_capabilities.LastError is not null) AddLog(_capabilities.LastError);
            foreach (var warning in _capabilities.Warnings) AddLog(warning);
            _plugins.Refresh();
            if (!string.IsNullOrWhiteSpace(_environments.LastError)) AddLog(_environments.LastError);
            foreach (var warning in _plugins.Warnings) AddLog(warning);

            _suppressProjectEvent = true;
            ProjectCombo.ItemsSource = _projects.RefreshProjects();
            ProjectCombo.SelectedItem = _projects.CurrentProject;
            _suppressProjectEvent = false;

            PopulateGroupFilters();
            RefreshPluginList();
            RefreshHistory();

            var first = _plugins.Plugins.FirstOrDefault(x => x.CanRun) ?? _plugins.Plugins.FirstOrDefault();
            if (first is not null)
            {
                SelectNavItem(first.Id, first);
            }
            else
            {
                ShowWelcome();
            }

            AddLog($"发现 {_plugins.Plugins.Count} 个插件，当前项目：{_projects.CurrentProject}。");
            await UpdateEnvironmentTextAsync();
            if (Environment.GetCommandLineArgs().Contains("--show-latest-result")) ShowLatestResult_Click(this, new RoutedEventArgs());
        }
        catch (Exception ex)
        {
            AddLog($"启动初始化失败：{ex.Message}");
            MessageBox.Show(this, ex.Message, "初始化失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        SaveLayout();
        _closing = true;
        SaveCurrentState();
        if (_activeHandle is not null)
        {
            _activeHandle.KillNow();
            _activeHandle.Dispose();
            _activeHandle = null;
        }

        // 兜底：清理本程序启动过、但仍未退出的 Python 进程（只认自己登记的 PID + 启动时间）。
        var leftovers = PythonProcessRegistry.Count;
        if (leftovers > 0)
        {
            var killed = PythonProcessRegistry.KillAllOwned(AddLog);
            AddLog($"退出清理：在册 {leftovers} 个 Python 进程，已终止 {killed} 个。");
        }
    }

    private void ProjectCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressProjectEvent || _isRunning) return;
        if (ProjectCombo.SelectedItem is not string projectName) return;
        if (string.Equals(projectName, _projects.CurrentProject, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            SaveCurrentState();
            _projects.SetCurrent(projectName);
            _currentRun = null;
            _lastResultContext = null;
            ClearResult();
            RunProgress.Value = 0;
            SetRunStatus("就绪");
            RefreshHistory();
            AddLog($"切换到项目：{_projects.CurrentProject}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "切换项目失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            _suppressProjectEvent = true;
            ProjectCombo.SelectedItem = _projects.CurrentProject;
            _suppressProjectEvent = false;
        }
    }

    private void NewProject_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        var dialog = new Window
        {
            Title = "新建项目",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Owner = this,
            Background = Brushes.White,
            ShowInTaskbar = false
        };

        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock
        {
            Text = "新建科研项目",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush")
        });
        panel.Children.Add(new TextBlock
        {
            Text = "项目会创建在 Projects 目录下，并拥有独立的 Runs 历史。",
            Style = (Style)FindResource("MutedTextStyle"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 14)
        });
        var nameBox = new TextBox
        {
            Style = (Style)FindResource("RoundedTextBoxStyle"),
            Height = 34,
            Text = $"项目_{DateTime.Now:yyyyMMdd_HHmm}"
        };
        panel.Children.Add(nameBox);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        var cancelButton = new Button
        {
            Content = "取消",
            Style = (Style)FindResource("SecondaryButtonStyle"),
            IsCancel = true
        };
        var createButton = new Button
        {
            Content = "创建",
            Style = (Style)FindResource("PrimaryButtonStyle"),
            IsDefault = true,
            Margin = new Thickness(8, 0, 0, 0)
        };
        cancelButton.Click += (_, _) => dialog.DialogResult = false;
        createButton.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text))
            {
                MessageBox.Show(dialog, "请输入项目名称。", "新建项目", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            dialog.DialogResult = true;
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(createButton);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) =>
        {
            nameBox.Focus();
            nameBox.SelectAll();
        };

        if (dialog.ShowDialog() != true) return;
        try
        {
            var name = _projects.CreateProject(nameBox.Text);
            _suppressProjectEvent = true;
            ProjectCombo.ItemsSource = _projects.RefreshProjects();
            ProjectCombo.SelectedItem = name;
            _suppressProjectEvent = false;
            _currentRun = null;
            _lastResultContext = null;
            ClearResult();
            RefreshHistory();
            AddLog($"创建项目：{name}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "新建项目失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ImportPlugin_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        var dialog = new OpenFolderDialog
        {
            Title = "选择插件文件夹（应包含 plugin.json 与 algorithm.py）",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            SaveCurrentState();
            var imported = _plugins.Import(dialog.FolderName);
            _activeGroupId = "全部";
            PopulateGroupFilters();
            RefreshPluginList(imported.Id);
            var entry = _plugins.Plugins.FirstOrDefault(x => string.Equals(x.Id, imported.Id, StringComparison.OrdinalIgnoreCase));
            if (entry is not null) SelectNavItem(entry.Id, entry);
            AddLog($"导入插件：{imported.Name}（{imported.Id}）");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "导入插件失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RefreshPlugins_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        RefreshCatalog();
        AddLog("已刷新插件目录。");
    }

    private void RefreshCatalog()
    {
        var previousId = _selectedPlugin?.Id;
        SaveCurrentState();
        _environments.Reload();
        _capabilities.Reload();
        if (_capabilities.LastError is not null) AddLog(_capabilities.LastError);
        foreach (var warning in _capabilities.Warnings) AddLog(warning);
        _plugins.Refresh();
        if (!string.IsNullOrWhiteSpace(_environments.LastError)) AddLog(_environments.LastError);
        foreach (var warning in _plugins.Warnings) AddLog(warning);

        PopulateGroupFilters();
        RefreshPluginList(previousId);
        var entry = previousId is null
            ? _plugins.Plugins.FirstOrDefault(x => x.CanRun) ?? _plugins.Plugins.FirstOrDefault()
            : _plugins.Plugins.FirstOrDefault(x => string.Equals(x.Id, previousId, StringComparison.OrdinalIgnoreCase));

        if (entry is null)
        {
            _selectedPlugin = null;
            ShowWelcome();
            return;
        }

        SelectNavItem(entry.Id, entry);
    }

    private void PluginSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshPluginList(_selectedPlugin?.Id);
    }

    private void GroupChip_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressCategoryEvent || sender is not RadioButton radio) return;
        _activeGroupId = radio.Tag?.ToString() ?? "全部";
        RefreshPluginList(_selectedPlugin?.Id);
    }

    private void PluginList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPluginSelection || _isRunning) return;
        if (PluginList.SelectedItem is not PluginNavItem item) return;
        SelectPlugin(item.Plugin);
    }

    /// <summary>把左侧列表的选中项设成指定插件（suppress 防止递归触发 SelectPlugin）。</summary>
    private void SelectNavItem(string pluginId, PluginEntry entry)
    {
        _suppressPluginSelection = true;
        var target = (PluginList.ItemsSource as System.ComponentModel.ICollectionView)?
            .Cast<PluginNavItem>()
            .FirstOrDefault(x => string.Equals(x.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            var items = PluginList.ItemsSource?.Cast<object>().OfType<PluginNavItem>().ToList();
            target = items?.FirstOrDefault(x => string.Equals(x.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        }
        PluginList.SelectedItem = (object?)target ?? entry;
        _suppressPluginSelection = false;
        SelectPlugin(entry);
    }

    private async void CancelRun_Click(object sender, RoutedEventArgs e)
    {
        var handle = _activeHandle;
        if (handle is null) return;
        _cancelRequested = true;
        CancelRunButton.IsEnabled = false;
        SetRunStatus("正在取消…", "WarningBrush");
        await handle.CancelAsync();
    }

    private void ViewResult_Click(object sender, RoutedEventArgs e) => ResultSection.BringIntoView();

    /// <summary>
    /// 顶层任务筛选：全部 + capabilities.json 中登记的任务分组。
    /// 当前没有任何插件的分组保留 chip 但置灰，让人知道平台规划了该方向，又不会点出空列表。
    /// </summary>
    private void PopulateGroupFilters()
    {
        var occupied = CollectOccupiedGroupIds();

        var groups = new List<(string Id, string Label, bool Enabled)> { ("全部", "全部", true) };
        foreach (var group in _capabilities.Groups.OrderBy(x => x.Order))
            groups.Add((
                group.Id,
                string.IsNullOrWhiteSpace(group.Name) ? group.Id : group.Name,
                occupied.Contains(group.Id)));

        // 当前选中的分组如果没有算法了（例如插件被删），回落到「全部」。
        if (!groups.Any(x => x.Id == _activeGroupId && x.Enabled)) _activeGroupId = "全部";

        _suppressCategoryEvent = true;
        GroupFilterPanel.Children.Clear();
        foreach (var (id, label, enabled) in groups)
        {
            var radio = new RadioButton
            {
                Content = label,
                Tag = id,
                GroupName = "CapabilityGroup",
                Style = (Style)FindResource("FilterChipStyle"),
                IsEnabled = enabled,
                IsChecked = string.Equals(id, _activeGroupId, StringComparison.Ordinal),
                ToolTip = enabled ? null : "该方向暂无可用算法"
            };
            radio.Checked += GroupChip_Checked;
            GroupFilterPanel.Children.Add(radio);
        }
        _suppressCategoryEvent = false;
    }

    /// <summary>统计当前真正挂了算法的任务分组 id，供筛选 chip 判断是否可用。</summary>
    private HashSet<string> CollectOccupiedGroupIds()
    {
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nodes = _capabilities.BuildNodes(_plugins.Plugins);
        foreach (var node in nodes)
        {
            if (node.Algorithms.Count > 0) occupied.Add(node.GroupId);
        }
        return occupied;
    }

    /// <summary>
    /// 刷新左侧导航：插件按「任务分组」挂到同一个可折叠分组下，组内再按具体任务排序。
    /// 分组对象缓存在 _navGroups 里，所以搜索时应、拖拽刷新时折叠状态不会被重置。
    /// </summary>
    private void RefreshPluginList(string? keepSelectedId = null)
    {
        var search = PluginSearchBox.Text.Trim();
        var nodes = _capabilities.BuildNodes(_plugins.Plugins);

        // 每次刷新先把计数归零，避免搜索后旧数字残留。
        foreach (var cached in _navGroups.Values) cached.Count = 0;

        var items = new List<PluginNavItem>();
        // 先按「任务分组顺序 → 具体任务顺序」排好，分组头与组内条目都会按这个顺序出现。
        foreach (var node in nodes
                     .OrderBy(x => x.Group.Order)
                     .ThenBy(x => x.Definition.Order)
                     .ThenBy(x => x.Name, StringComparer.Ordinal))
        {
            if (_activeGroupId != "全部" && !string.Equals(node.GroupId, _activeGroupId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (node.Algorithms.Count == 0) continue;

            var group = GetOrCreateNavGroup(node);
            // 搜索时自动展开有命中的分组，否则用户看不到结果。
            if (search.Length > 0) group.IsExpanded = true;
            var firstOfCapability = true;
            foreach (var plugin in node.Algorithms)
            {
                if (search.Length > 0
                    && !plugin.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                    && !plugin.Id.Contains(search, StringComparison.OrdinalIgnoreCase)
                    && !plugin.Method.Contains(search, StringComparison.OrdinalIgnoreCase)
                    && !node.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                    && !node.GroupName.Contains(search, StringComparison.OrdinalIgnoreCase)
                    && !plugin.Description.Contains(search, StringComparison.OrdinalIgnoreCase))
                    continue;

                items.Add(new PluginNavItem
                {
                    Plugin = plugin,
                    Group = group,
                    CapabilityHeader = node.CountLabel,
                    ShowCapabilityHeader = firstOfCapability,
                    CapabilityId = node.Id
                });
                firstOfCapability = false;
                group.Count++;
            }
        }

        var view = new ListCollectionView(items);
        // 按分组对象本身分组（而不是标题字符串），分组头才能绑定到 IsExpanded 做折叠。
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(PluginNavItem.Group)));

        // 只统计真正有算法的任务，避免「12 个任务 · 11 个算法」这种虚高口径。
        var occupiedTasks = nodes.Count(x => x.Algorithms.Count > 0);
        _suppressPluginSelection = true;
        PluginList.ItemsSource = view;
        PluginCountText.Text = occupiedTasks == 0
            ? "0 个任务"
            : $"{occupiedTasks} 个任务 · {_plugins.Plugins.Count} 个算法";
        if (keepSelectedId is not null)
            PluginList.SelectedItem = items.FirstOrDefault(x => string.Equals(x.Id, keepSelectedId, StringComparison.OrdinalIgnoreCase));
        _suppressPluginSelection = false;
    }

    /// <summary>取出或新建领域分组对象，保证同一分组始终是同一个实例（折叠状态得以保持）。</summary>
    private PluginNavGroup GetOrCreateNavGroup(CapabilityNode node)
    {
        if (_navGroups.TryGetValue(node.GroupId, out var cached))
        {
            cached.Count = 0;
            return cached;
        }

        var group = new PluginNavGroup { Id = node.GroupId, Name = node.GroupName, Order = node.Group.Order };
        _navGroups[node.GroupId] = group;
        return group;
    }

    /// <summary>分组头点击：展开 / 收起该组类别。</summary>
    private void NavGroupHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        var target = element.DataContext switch
        {
            PluginNavGroup group => group,
            CollectionViewGroup viewGroup => viewGroup.Name as PluginNavGroup,
            _ => null
        };
        if (target is null) return;
        target.IsExpanded = !target.IsExpanded;
    }

    /// <summary>全部展开 / 全部收起（分组头右侧的小按钮）。</summary>
    private void NavGroupExpandAll_Click(object sender, RoutedEventArgs e)
    {
        var expand = sender is FrameworkElement element
            && string.Equals(element.Tag as string, "expand", StringComparison.Ordinal);
        foreach (var group in _navGroups.Values) group.IsExpanded = expand;
    }

    private void SelectPlugin(PluginEntry entry)
    {
        _resultGeneration++;
        ViewResultButton.Visibility = Visibility.Collapsed;
        if (_selectedPlugin is not null && !string.Equals(_selectedPlugin.Id, entry.Id, StringComparison.OrdinalIgnoreCase))
            SaveCurrentState();

        // 切到另一个插件时，旧插件页面的导航栈必须失效，不能把上一个插件的子页面留着。
        if (!string.Equals(_hostPluginId, entry.Id, StringComparison.OrdinalIgnoreCase))
        {
            _navigation.Reset();
            _pluginContext = null;
            _hostPluginId = null;
        }

        _inspectVersion++;
        _selectedPlugin = entry;
        _parameterForm = null;
        _tableInfo = null;
        _selectedInputPath = null;
        _selectedTarget = null;
        _analysisFeatures = new HashSet<string>();
        _selectedFeatures = new HashSet<string>();
        _correlationResult = null;
        _fileInputBoxes.Clear();

        WelcomePanel.Visibility = Visibility.Collapsed;
        AlgorithmWorkspace.Visibility = Visibility.Visible;
        AlgorithmTitle.Text = entry.Name;
        AlgorithmInfoText.Text = $"{entry.Description}\n分类：{entry.Category} · 方法：{entry.Method} · 版本：{entry.Version}\n输入："
            + string.Join("；", entry.Manifest.Inputs.Select(x => x.Label));
        AlgorithmBadge.Text = $"{entry.Category} · v{entry.Version} · {entry.Manifest.Runtime.EnvironmentId}";
        DataInfoText.Text = "";
        DataInputHost.Children.Clear();
        ParameterHost.Children.Clear();
        ResultSection.Visibility = Visibility.Collapsed;
        RunProgress.Value = 0;
        ResetWorkflowPanels();

        // 优化面板与参数表单同源：换插件就必须重建搜索空间，不能沿用上一个插件的参数。
        RefreshOptimizationPanel();

        if (!entry.IsValid)
        {
            SetRunStatus("插件无效", "DangerBrush");
            AddText(DataInputHost, $"插件校验失败：{entry.Error}", "DangerBrush", 13, true);
            AddText(ParameterHost, "修复 plugin.json 或 algorithm.py 后点击顶部“刷新插件”。", "TextMutedBrush", 12);
            DataInputHost.IsEnabled = false;
            ParameterHost.IsEnabled = false;
            UpdateRunButtons();
            RefreshHistory();
            _ = UpdateEnvironmentTextAsync();
            return;
        }

        // 插件自定义界面（ui.mode = custom）：界面完全由插件类库提供，基座只提供数据与运行能力。
        // 这里不针对任何具体插件做分支，只看 plugin.json 的声明。
        if (entry.Manifest.Ui.IsCustom)
        {
            _hostPluginId = entry.Id;
            _pluginContext = CreatePluginContext(entry);
            var view = PluginPageLoader.CreatePage(entry, _pluginContext);
            _navigation.Push(new PluginNavigationEntry { Title = entry.Name, View = view });
            SetRunStatus("就绪（插件自定义界面）");
            RefreshHistory();
            _ = UpdateEnvironmentTextAsync();
            return;
        }

        var algorithmKey = entry.AlgorithmId;
        var state = _parameterState.Get(algorithmKey);
        // 算法级隔离：切到从未配置过的算法时，参数回落到该算法 manifest 里的默认值；
        // 数据集（路径 / 目标列 / 特征）是跨算法共享的，不清空。
        if (!_parameterState.HasParameters(algorithmKey)) state.Parameters = new JsonObject();
        BuildDataInput(entry, state);
        BuildParameterForm(entry, state.Parameters);
        SetRunStatus("就绪");
        RefreshHistory();
        UpdateRunButtons();
        _ = UpdateEnvironmentTextAsync();
    }

    private void BuildDataInput(PluginEntry plugin, AlgorithmState state)
    {
        DataInputHost.Children.Clear();
        _dataPathBox = null;
        _dataErrorText = null;
        _targetCombo = null;
        _analysisFeatures = new HashSet<string>();
        _selectedFeatures = new HashSet<string>();
        _correlationResult = null;
        ResetWorkflowPanels();
        _fileInputBoxes.Clear();

        var tableInputs = plugin.Manifest.Inputs.Where(x => string.Equals(x.Type, "table", StringComparison.OrdinalIgnoreCase)).ToList();
        if (tableInputs.Count > 1)
        {
            AddText(DataInputHost, "当前基座一次只支持一个 table 输入；请把多个数据源拆分到不同插件。", "DangerBrush", 12, true);
            return;
        }

        var tableInput = tableInputs.FirstOrDefault();
        if (tableInput is not null)
        {
            var title = new TextBlock
            {
                Text = tableInput.Label,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            };
            DataInputHost.Children.Add(title);

            var fileRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _dataPathBox = new TextBox
            {
                IsReadOnly = true,
                Height = 34,
                Style = (Style)FindResource("RoundedTextBoxStyle")
            };
            var browseButton = new Button
            {
                Content = "选择文件…",
                Style = (Style)FindResource("SecondaryButtonStyle"),
                Margin = new Thickness(8, 0, 0, 0),
                Padding = new Thickness(14, 6, 14, 6)
            };
            browseButton.Click += async (_, _) =>
            {
                var dialog = new OpenFileDialog
                {
                    Title = $"选择{tableInput.Label}",
                    Filter = BuildFilter(tableInput.Formats)
                };
                if (dialog.ShowDialog(this) == true)
                    await LoadTableAsync(dialog.FileName, null, null);
            };
            Grid.SetColumn(browseButton, 1);
            fileRow.Children.Add(_dataPathBox);
            fileRow.Children.Add(browseButton);
            DataInputHost.Children.Add(fileRow);

            _dataErrorText = new TextBlock
            {
                Foreground = (Brush)FindResource("DangerBrush"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
                Visibility = Visibility.Collapsed
            };
            DataInputHost.Children.Add(_dataErrorText);

            var targetRow = new Grid { Margin = new Thickness(0, 14, 0, 0), MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left };
            targetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            targetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var targetLabel = new TextBlock
            {
                Text = "目标列（标签）",
                FontSize = 13,
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            _targetCombo = new ComboBox
            {
                Width = 280,
                Height = 34,
                Style = (Style)FindResource("RoundedComboBoxStyle"),
                HorizontalAlignment = HorizontalAlignment.Left,
                IsEnabled = false
            };
            _targetCombo.SelectionChanged += TargetCombo_SelectionChanged;
            Grid.SetColumn(_targetCombo, 1);
            targetRow.Children.Add(targetLabel);
            targetRow.Children.Add(_targetCombo);
            DataInputHost.Children.Add(targetRow);

            if (!string.IsNullOrWhiteSpace(state.InputPath))
            {
                _selectedInputPath = state.InputPath;
                _dataPathBox.Text = state.InputPath;
                _dataPathBox.ToolTip = state.InputPath;
                _analysisFeatures = new HashSet<string>(state.AnalysisFeatures, StringComparer.Ordinal);
                if (File.Exists(state.InputPath))
                {
                    _ = LoadTableAsync(state.InputPath, state.Target, state.Features);
                }
                else
                {
                    ShowDataError("上次使用的数据文件不存在，请重新选择。");
                }
            }
        }
        else
        {
            AddText(DataInputHost, "该插件没有声明表格输入。", "TextMutedBrush", 12);
        }

        foreach (var input in plugin.Manifest.Inputs.Where(x => !string.Equals(x.Type, "table", StringComparison.OrdinalIgnoreCase)))
        {
            BuildFileInput(input);
        }
    }

    private void BuildFileInput(PluginInput input)
    {
        var title = new TextBlock
        {
            Text = input.Label + (input.Required ? "" : "（可选）"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            Margin = new Thickness(0, 14, 0, 0)
        };
        DataInputHost.Children.Add(title);

        var row = new Grid { Margin = new Thickness(0, 4, 0, 0), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var box = new TextBox { IsReadOnly = true, Height = 34, Style = (Style)FindResource("RoundedTextBoxStyle") };
        var browse = new Button
        {
            Content = "选择文件…",
            Style = (Style)FindResource("SecondaryButtonStyle"),
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(14, 6, 14, 6)
        };
        browse.Click += (_, _) =>
        {
            var dialog = new OpenFileDialog { Title = $"选择{input.Label}", Filter = BuildFilter(input.Formats) };
            if (dialog.ShowDialog(this) == true)
            {
                box.Text = dialog.FileName;
                box.ToolTip = dialog.FileName;
            }
        };
        Grid.SetColumn(browse, 1);
        row.Children.Add(box);
        row.Children.Add(browse);
        DataInputHost.Children.Add(row);
        _fileInputBoxes[input.Name] = box;
    }

    private void BuildParameterForm(PluginEntry plugin, JsonObject? parameters)
    {
        // 传入当前数据表的列名，供 column / multicolumn 参数生成候选项。
        _parameterForm = _parameterRenderer.Build(plugin.Manifest, parameters, _tableInfo?.Columns);
        ParameterHost.Children.Clear();
        ParameterHost.Children.Add(_parameterForm.Root);
    }

    private async Task LoadTableAsync(string path, string? desiredTarget, IReadOnlyList<string>? desiredFeatures)
    {
        var plugin = _selectedPlugin;
        if (plugin is null) return;
        var version = ++_inspectVersion;
        _selectedInputPath = path;
        if (_dataPathBox is not null)
        {
            _dataPathBox.Text = path;
            _dataPathBox.ToolTip = path;
        }
        DataInfoText.Text = "读取中…";
        ShowDataError(null);
        SetRunStatus("正在读取数据…");
        UpdateRunButtons();

        try
        {
            var environment = _environments.Get(plugin.Manifest.Runtime.EnvironmentId);
            var info = await _tableInspector.InspectAsync(path, environment?.Python ?? "");
            if (version != _inspectVersion || _selectedPlugin is null
                || !string.Equals(_selectedPlugin.Id, plugin.Id, StringComparison.OrdinalIgnoreCase)) return;

            _tableInfo = info;
            ApplyTableInfo(info, desiredTarget, desiredFeatures);
            // 数据表换了，column / multicolumn 参数的候选列要同步刷新。
            _parameterForm?.UpdateColumns(info.Columns);
            DataInfoText.Text = $"{info.Format} · {info.RowCount} 行 × {info.Columns.Count} 列";
            SetRunStatus("数据已载入");
            AddLog($"读取数据：{Path.GetFileName(path)}，{info.RowCount} 行 × {info.Columns.Count} 列。");
            _ = RefreshDataProfileAsync(path, _selectedTarget, environment?.Python ?? "");
        }
        catch (Exception ex)
        {
            if (version != _inspectVersion) return;
            _tableInfo = null;
            _parameterForm?.UpdateColumns(Array.Empty<string>());
            DataInfoText.Text = "读取失败";
            ShowDataError($"读取数据失败：{ex.Message}");
            if (_targetCombo is not null) _targetCombo.ItemsSource = null;
            ResetWorkflowPanels();
            SetRunStatus("数据读取失败", "DangerBrush");
            AddLog($"读取数据失败：{ex.Message}");
        }
        finally
        {
            UpdateRunButtons();
        }
    }

    private void ApplyTableInfo(TableInfo info, string? desiredTarget, IReadOnlyList<string>? desiredFeatures)
    {
        if (_targetCombo is null) return;
        _targetCombo.ItemsSource = info.Columns;
        var target = desiredTarget is not null && info.Columns.Contains(desiredTarget)
            ? desiredTarget
            : info.Columns[^1];

        _suppressTargetChange = true;
        _targetCombo.SelectedItem = target;
        _suppressTargetChange = false;
        _selectedTarget = target;
        _targetCombo.IsEnabled = true;

        // 第一步：参与相关性分析的属性。默认全选（除目标列），优先复用上次保存的候选集。
        IEnumerable<string>? analysisSeed = _analysisFeatures.Count > 0 ? _analysisFeatures : null;
        RebuildCheckboxList(AnalysisFeaturePanel, info.Columns, analysisSeed, target,
            defaultAll: analysisSeed is null, AnalysisCheck_Changed);
        _analysisFeatures = new HashSet<string>(ReadChecked(AnalysisFeaturePanel), StringComparer.Ordinal);

        // 第二步：建模特征。默认与参与分析的属性一致，用户看完相关性后再手动筛。
        IEnumerable<string>? modelSeed = desiredFeatures is not null && desiredFeatures.Count > 0
            ? desiredFeatures
            : analysisSeed;
        RebuildCheckboxList(FeaturePanel, info.Columns, modelSeed, target,
            defaultAll: modelSeed is null, FeatureCheck_Changed);
        _selectedFeatures = new HashSet<string>(ReadChecked(FeaturePanel), StringComparer.Ordinal);

        CorrelationStepCard.Visibility = Visibility.Visible;
        ModelFeatureCard.Visibility = Visibility.Visible;
        CorrelationStepView.Reset();
        _correlationResult = null;
        CorrelationStepHint.Text = "未分析";
        CorrelationStepStatus.Text = "";
        UpdateFeatureSummary();
        UpdatePreprocessWarning();
        UpdateRunButtons();
    }

    private void TargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTargetChange || _tableInfo is null || _targetCombo is null) return;
        var target = _targetCombo.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(target)) return;
        var previousAnalysis = _analysisFeatures.Count > 0
            ? _analysisFeatures
            : new HashSet<string>(ReadChecked(AnalysisFeaturePanel), StringComparer.Ordinal);
        var previousModel = _selectedFeatures.Count > 0
            ? _selectedFeatures
            : new HashSet<string>(ReadChecked(FeaturePanel), StringComparer.Ordinal);
        _selectedTarget = target;
        RebuildCheckboxList(AnalysisFeaturePanel, _tableInfo.Columns, previousAnalysis, target,
            defaultAll: false, AnalysisCheck_Changed);
        RebuildCheckboxList(FeaturePanel, _tableInfo.Columns, previousModel, target,
            defaultAll: false, FeatureCheck_Changed);
        _analysisFeatures = new HashSet<string>(ReadChecked(AnalysisFeaturePanel), StringComparer.Ordinal);
        _selectedFeatures = new HashSet<string>(ReadChecked(FeaturePanel), StringComparer.Ordinal);
        // 目标列变了，旧的相关性结果不再成立。
        _analysisVersion++;
        _isAnalyzingCorrelation = false;
        _correlationResult = null;
        CorrelationStepView.Reset();
        CorrelationStepHint.Text = "目标列已变更，请重新分析";
        CorrelationStepStatus.Text = "";
        UpdateFeatureSummary();
        UpdateRunButtons();
    }

    /// <summary>重建一个属性勾选面板；available 会自动排除目标列。</summary>
    private void RebuildCheckboxList(
        WrapPanel? panel,
        IReadOnlyList<string> columns,
        IEnumerable<string>? desired,
        string target,
        bool defaultAll,
        RoutedEventHandler handler)
    {
        if (panel is null) return;
        var previousSuppress = _suppressFeatureEvents;
        _suppressFeatureEvents = true;
        panel.Children.Clear();

        var available = columns.Where(x => !string.Equals(x, target, StringComparison.Ordinal)).ToList();
        var selected = defaultAll
            ? new HashSet<string>(available, StringComparer.Ordinal)
            : new HashSet<string>((desired ?? Array.Empty<string>()).Where(available.Contains), StringComparer.Ordinal);

        foreach (var column in available)
        {
            var check = new CheckBox
            {
                Content = column,
                IsChecked = selected.Contains(column),
                FontSize = 12,
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                Margin = new Thickness(0, 4, 16, 4)
            };
            check.Checked += handler;
            check.Unchecked += handler;
            panel.Children.Add(check);
        }

        if (available.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "没有可用的属性列。",
                Style = (Style)FindResource("MutedTextStyle"),
                Margin = new Thickness(4)
            });
        }

        _suppressFeatureEvents = previousSuppress;
    }

    private static List<string> ReadChecked(WrapPanel? panel)
    {
        if (panel is null) return new List<string>();
        return panel.Children.OfType<CheckBox>()
            .Where(x => x.IsChecked == true)
            .Select(x => x.Content?.ToString() ?? "")
            .Where(x => x.Length > 0)
            .ToList();
    }

    private static void SetAllChecked(WrapPanel? panel, bool value)
    {
        if (panel is null) return;
        foreach (var check in panel.Children.OfType<CheckBox>()) check.IsChecked = value;
    }

    private void AnalysisCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressFeatureEvents) return;
        _analysisFeatures = new HashSet<string>(ReadChecked(AnalysisFeaturePanel), StringComparer.Ordinal);
        // 分析属性变了，旧结果与进行中的分析都作废。
        _analysisVersion++;
        _isAnalyzingCorrelation = false;
        _correlationResult = null;
        CorrelationStepView.Reset();
        CorrelationStepHint.Text = "属性已变更，请重新分析";
        CorrelationStepStatus.Text = "";
        UpdateRunButtons();
    }

    private void FeatureCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressFeatureEvents) return;
        _selectedFeatures = new HashSet<string>(ReadChecked(FeaturePanel), StringComparer.Ordinal);
        UpdateFeatureSummary();
        UpdateRunButtons();
    }

    private void AnalysisSelectAll_Click(object sender, RoutedEventArgs e) => SetAllChecked(AnalysisFeaturePanel, true);

    private void AnalysisClearAll_Click(object sender, RoutedEventArgs e) => SetAllChecked(AnalysisFeaturePanel, false);

    private void FeatureSelectAll_Click(object sender, RoutedEventArgs e) => SetAllChecked(FeaturePanel, true);

    private void FeatureClearAll_Click(object sender, RoutedEventArgs e) => SetAllChecked(FeaturePanel, false);

    private List<string> CurrentSelectedFeatures()
    {
        if (FeaturePanel is null) return _selectedFeatures.ToList();
        return ReadChecked(FeaturePanel);
    }

    private void UpdateFeatureSummary()
    {
        if (FeatureSummaryText is null) return;
        var available = FeaturePanel?.Children.OfType<CheckBox>().Count() ?? 0;
        FeatureSummaryText.Text = available == 0
            ? "选择数据文件后，这里会列出可参与建模的字段。"
            : $"已选择 {_selectedFeatures.Count} / {available} 个特征。";
    }

    /// <summary>
    /// 平台级数据体检：调用 Python/analyze_data.py 拿到与 pandas 一致的字段类型/缺失/常数列结论。
    /// 这是所有算法共享的前置步骤，与具体插件无关。
    /// </summary>
    private async Task RefreshDataProfileAsync(string path, string? target, string pythonPath)
    {
        var version = ++_dataReportVersion;
        if (!File.Exists(path) || string.IsNullOrWhiteSpace(pythonPath) || !File.Exists(pythonPath))
        {
            _dataReport = null;
            DataProfileView.Reset();
            return;
        }

        var cached = _dataAnalysis.Cached(path, target);
        if (cached is not null)
        {
            _dataReport = cached;
            DataProfileView.Render(cached);
            UpdatePreprocessWarning();
            return;
        }

        try
        {
            var report = await _dataAnalysis.AnalyzeAsync(path, target, null, pythonPath);
            if (version != _dataReportVersion) return;
            _dataReport = report;
            DataProfileView.Render(report);
            if (report.Issues.Count > 0) AddLog($"数据体检：{string.Join("；", report.Issues)}");
            UpdatePreprocessWarning();
        }
        catch (Exception ex)
        {
            if (version != _dataReportVersion) return;
            _dataReport = null;
            DataProfileView.Reset();
            AddLog($"数据体检失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 检查已选特征是否满足当前插件 preprocessing 声明的类型要求；
    /// 只给提示，不擅自改数据（不修改原算法数学逻辑）。
    /// </summary>
    private void UpdatePreprocessWarning()
    {
        if (PreprocessWarnText is null) return;
        var plugin = _selectedPlugin;
        var report = _dataReport;
        var messages = new List<string>();

        if (plugin is not null && report is not null)
        {
            var preprocessing = plugin.Manifest.Preprocessing;
            if (preprocessing.NumericOnly)
            {
                var bad = _selectedFeatures
                    .Where(x => report.Field(x) is { IsUsable: false })
                    .ToList();
                if (bad.Count > 0)
                    messages.Add($"以下特征不是纯数值列，当前算法声明 numericOnly：{string.Join("、", bad)}");
            }

            if (string.Equals(preprocessing.TargetKind, "numeric", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(_selectedTarget)
                && report.Field(_selectedTarget!) is { IsNumeric: false } targetField)
            {
                messages.Add($"目标列「{_selectedTarget}」被判定为{targetField.KindLabel}，该算法需要数值型目标列。");
            }

            if (preprocessing.NeedsFeatures && _selectedFeatures.Count == 0)
                messages.Add("当前算法需要特征列，请至少勾选一个特征。");
        }

        PreprocessWarnText.Text = string.Join("；", messages);
        PreprocessWarnText.Visibility = messages.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>按相关性结果回填建模特征：只勾选 |r| ≥ 0.2 的属性。</summary>
    private void BackfillFeatures_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPlugin is null) return;
        var block = ResolveCorrelationBlock();
        if (block is null || block.TargetCorrelations.Count == 0)
        {
            CorrelationStepStatus.Text = "还没有可用的相关性结果，请先分析相关性。";
            CorrelationStepStatus.Foreground = (Brush)FindResource("DangerBrush");
            return;
        }

        var keep = new HashSet<string>(
            block.TargetCorrelations.Where(x => x.Abs >= 0.2).Select(x => x.Column),
            StringComparer.Ordinal);
        if (keep.Count == 0)
        {
            CorrelationStepStatus.Text = "没有 |r| ≥ 0.2 的属性，请放宽相关性方法或手动选择。";
            CorrelationStepStatus.Foreground = (Brush)FindResource("WarningBrush");
            return;
        }

        _suppressFeatureEvents = true;
        foreach (var check in FeaturePanel.Children.OfType<CheckBox>())
            check.IsChecked = keep.Contains(check.Content?.ToString() ?? "");
        _suppressFeatureEvents = false;

        _selectedFeatures = new HashSet<string>(ReadChecked(FeaturePanel), StringComparer.Ordinal);
        UpdateFeatureSummary();
        UpdatePreprocessWarning();
        UpdateRunButtons();
        CorrelationStepStatus.Text = $"已回填 {_selectedFeatures.Count} 个强响应特征。";
        CorrelationStepStatus.Foreground = (Brush)FindResource("SuccessBrush");
        AddLog($"按相关性回填特征：{string.Join("、", _selectedFeatures)}");
    }

    /// <summary>
    /// 取当前生效的相关性结果块：
    /// 优先用体检服务里按目标列缓存的最新报告，其次回落到手工分析得到的 JSON 结果。
    /// </summary>
    private CorrelationBlock? ResolveCorrelationBlock()
    {
        if (_dataReport is not null && !string.IsNullOrWhiteSpace(_selectedTarget))
        {
            var block = _dataReport.Correlation(ResolveCorrelationMethod());
            if (block is not null && block.TargetCorrelations.Count > 0) return block;
        }

        // 手工分析走的是 CorrelationService（JSON），这里转成同一类型，避免两套渲染逻辑。
        if (_correlationResult is null) return null;
        return ConvertCorrelationJson(_correlationResult);
    }

    private static CorrelationBlock? ConvertCorrelationJson(JsonObject correlation)
    {
        if (correlation["target_correlations"] is not JsonArray rows || rows.Count == 0) return null;
        var columns = new List<string>();
        if (correlation["columns"] is JsonArray columnArray)
        {
            foreach (var item in columnArray)
            {
                var text = item?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(text)) columns.Add(text!);
            }
        }

        var pairs = new List<TargetCorrelation>();
        foreach (var row in rows)
        {
            if (row is not JsonObject obj) continue;
            var column = obj["column"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(column)) continue;
            double value;
            try { value = obj["value"]?.GetValue<double>() ?? 0; }
            catch { continue; }
            var strength = obj["strength"]?.GetValue<string>() ?? "";
            pairs.Add(new TargetCorrelation { Column = column!, Value = value, Strength = strength });
        }
        if (pairs.Count == 0) return null;

        return new CorrelationBlock
        {
            Method = correlation["method"]?.GetValue<string>() ?? "pearson",
            Columns = columns,
            TargetCorrelations = pairs.OrderByDescending(x => x.Abs).ToList()
        };
    }

    /// <summary>清空两个工作面板，回到“未选数据”状态。</summary>
    private void ResetWorkflowPanels()
    {
        // 作废进行中的分析任务，避免旧结果回填到新数据上。
        _analysisVersion++;
        _dataReportVersion++;
        _isAnalyzingCorrelation = false;
        _analysisFeatures = new HashSet<string>();
        _selectedFeatures = new HashSet<string>();
        _correlationResult = null;
        _dataReport = null;
        DataProfileView.Reset();
        if (PreprocessWarnText is not null) PreprocessWarnText.Visibility = Visibility.Collapsed;
        CorrelationStepCard.Visibility = Visibility.Collapsed;
        ModelFeatureCard.Visibility = Visibility.Collapsed;
        CorrelationStepHint.Text = "";
        CorrelationStepStatus.Text = "";
        CorrelationStepView.Reset();
        if (AnalysisFeaturePanel is not null) AnalysisFeaturePanel.Children.Clear();
        if (FeaturePanel is not null) FeaturePanel.Children.Clear();
        if (FeatureSummaryText is not null) FeatureSummaryText.Text = "";
    }

    /// <summary>第二步：跑相关性分析，结果直接渲染在分析步骤卡片里。</summary>
    private async void AnalyzeCorrelation_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || _isAnalyzingCorrelation) return;
        var plugin = _selectedPlugin;
        if (plugin is null || string.IsNullOrWhiteSpace(_selectedInputPath) || !File.Exists(_selectedInputPath))
        {
            CorrelationStepStatus.Text = "请先选择数据文件。";
            CorrelationStepStatus.Foreground = (Brush)FindResource("DangerBrush");
            return;
        }
        if (string.IsNullOrWhiteSpace(_selectedTarget))
        {
            CorrelationStepStatus.Text = "请先选择目标列。";
            CorrelationStepStatus.Foreground = (Brush)FindResource("DangerBrush");
            return;
        }

        var features = ReadChecked(AnalysisFeaturePanel);
        if (features.Count < 2)
        {
            CorrelationStepStatus.Text = "参与分析的属性至少需要 2 个。";
            CorrelationStepStatus.Foreground = (Brush)FindResource("DangerBrush");
            return;
        }

        var environment = _environments.Get(plugin.Manifest.Runtime.EnvironmentId);
        if (environment is null || !File.Exists(environment.Python))
        {
            CorrelationStepStatus.Text = "运行环境不可用，无法分析。";
            CorrelationStepStatus.Foreground = (Brush)FindResource("DangerBrush");
            return;
        }

        var method = ResolveCorrelationMethod();
        _isAnalyzingCorrelation = true;
        var version = ++_analysisVersion;
        CorrelationStepStatus.Text = "分析中…";
        CorrelationStepStatus.Foreground = (Brush)FindResource("TextMutedBrush");
        CorrelationStepHint.Text = "分析中…";
        UpdateRunButtons();

        try
        {
            var result = await _correlation.AnalyzeAsync(
                _selectedInputPath, _selectedTarget!, features, method, environment.Python, CancellationToken.None);
            // 期间如果换了插件/换数据，这次结果就作废。
            if (version != _analysisVersion) return;
            _correlationResult = result;
            _analysisFeatures = new HashSet<string>(features, StringComparer.Ordinal);
            CorrelationStepView.Render(result);
            var sample = ReadCorrelationSampleCount(result);
            CorrelationStepHint.Text = sample is null
                ? $"已完成 · {features.Count} 个属性"
                : $"已完成 · {sample:0} 行样本 · {features.Count} 个属性";
            CorrelationStepStatus.Text = "分析完成，可挑出强响应属性填进“3 建模特征”。";
            CorrelationStepStatus.Foreground = (Brush)FindResource("SuccessBrush");
            AddLog($"相关性分析完成：{features.Count} 个属性，方法 {method}。");
        }
        catch (Exception ex)
        {
            if (version != _analysisVersion) return;
            _correlationResult = null;
            CorrelationStepView.Reset();
            CorrelationStepHint.Text = "分析失败";
            CorrelationStepStatus.Text = $"分析失败：{ex.Message}";
            CorrelationStepStatus.Foreground = (Brush)FindResource("DangerBrush");
            AddLog($"相关性分析失败：{ex.Message}");
        }
        finally
        {
            if (version == _analysisVersion)
            {
                _isAnalyzingCorrelation = false;
                UpdateRunButtons();
            }
        }
    }

    private string ResolveCorrelationMethod()
    {
        if (CorrelationMethodCombo?.SelectedItem is ComboBoxItem item && item.Tag is string tag) return tag;
        return CorrelationMethodCombo?.SelectedItem as string ?? "pearson";
    }

    private static double? ReadCorrelationSampleCount(JsonObject correlation)
    {
        if (correlation["sample_count"] is JsonValue value && value.TryGetValue<double>(out var number)) return number;
        return null;
    }

    private void ShowDataError(string? message)
    {
        if (_dataErrorText is null) return;
        _dataErrorText.Text = message ?? "";
        _dataErrorText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string BuildFilter(IReadOnlyList<string>? formats)
    {
        var allowed = (formats is null || formats.Count == 0)
            ? new[] { ".csv", ".xlsx", ".xls" }
            : formats.ToArray();
        var pattern = string.Join(";", allowed.Select(x => "*" + x));
        return $"数据表|{pattern}|所有文件|*.*";
    }

    private async void RunAlgorithm_Click(object sender, RoutedEventArgs e)
    {
        // 原子闸门：界面的 _isRunning 检查不是原子的，连点两下会启动两个 Python 进程。
        // 这里用 Interlocked 抢占，拿不到就直接忽略本次点击。
        if (Interlocked.CompareExchange(ref _runGate, 1, 0) != 0)
        {
            LogLine("已有任务在运行，忽略本次运行请求。");
            return;
        }

        try
        {
            await RunAlgorithmCoreAsync();
        }
        finally
        {
            Interlocked.Exchange(ref _runGate, 0);
        }
    }

    private async Task RunAlgorithmCoreAsync()
    {
        if (_isRunning || _selectedPlugin is null) return;
        var plugin = _selectedPlugin;
        var error = ValidateBeforeRun(plugin);
        if (error is not null)
        {
            SetRunStatus("无法运行", "DangerBrush");
            AddLog($"无法运行：{error}");
            return;
        }

        JsonObject inputs;
        JsonObject parameters;
        try
        {
            _selectedFeatures = new HashSet<string>(CurrentSelectedFeatures(), StringComparer.Ordinal);
            inputs = BuildInputs(plugin);
            parameters = _parameterForm!.Collect();
        }
        catch (Exception ex)
        {
            SetRunStatus("输入不完整", "DangerBrush");
            AddLog($"输入不完整：{ex.Message}");
            return;
        }

        await RunPipelineAsync(plugin, inputs, parameters);
    }

    /// <summary>
    /// 统一运行管线：校验环境 → 建运行目录 → 写 request.json → 交给已有的 Python Runner → 收结果 → 渲染。
    /// 基座自动生成的界面与插件自带的界面都走这一条路径，插件界面不得另外创建 Python 进程或 Runner。
    /// </summary>
    private async Task<PluginRunOutcome> RunPipelineAsync(
        PluginEntry plugin,
        JsonObject inputs,
        JsonObject parameters,
        string runMode = RunContext.ModeNormal,
        JsonObject? optimization = null)
    {
        var environment = _environments.Get(plugin.Manifest.Runtime.EnvironmentId);
        if (environment is null || !File.Exists(environment.Python))
        {
            var reason = $"运行环境不可用：{plugin.Manifest.Runtime.EnvironmentId}";
            SetRunStatus("运行环境不可用", "DangerBrush");
            AddLog(reason);
            return new PluginRunOutcome { Status = "error", Summary = reason, Error = reason };
        }

        var context = _runs.CreateRun(
            plugin,
            _projects.CurrentProject,
            environment.Id,
            environment.Python,
            await ResolvePythonVersionAsync(environment),
            runMode);
        _currentRun = context;
        _lastResultContext = context;
        var request = new JsonObject
        {
            ["protocolVersion"] = "2.0",
            ["runId"] = context.RunId,
            ["capabilityId"] = context.CapabilityId,
            ["algorithmId"] = context.AlgorithmId,
            ["pluginId"] = plugin.Id,
            ["pluginName"] = plugin.Name,
            ["pluginVersion"] = plugin.Version,
            ["runMode"] = context.RunMode,
            ["entryPoint"] = plugin.Manifest.EntryPoint,
            ["environment"] = new JsonObject
            {
                ["id"] = environment.Id,
                ["python"] = environment.Python,
                ["version"] = context.PythonVersion
            },
            ["inputs"] = inputs,
            ["parameters"] = parameters,
            // 预处理声明由 plugin.json 决定，实际使用的策略由插件回填 result.json。
            ["preprocessing"] = new JsonObject
            {
                ["needsTarget"] = plugin.Manifest.Preprocessing.NeedsTarget,
                ["needsFeatures"] = plugin.Manifest.Preprocessing.NeedsFeatures,
                ["targetKind"] = plugin.Manifest.Preprocessing.TargetKind,
                ["missingPolicy"] = plugin.Manifest.Preprocessing.MissingPolicy,
                ["numericOnly"] = plugin.Manifest.Preprocessing.NumericOnly
            },
            ["outputDir"] = context.ArtifactsDirectory,
            ["resultPath"] = context.ResultPath,
            ["startedAt"] = DateTime.Now.ToString("o")
        };
        request["spatialVisualization"] = System.Text.Json.JsonSerializer.SerializeToNode(plugin.Manifest.SpatialVisualization);
        // 参数优化请求：试验清单由基座生成，试验执行由同一个 Python Runner 顺序完成。
        if (optimization is not null) request["optimization"] = optimization.DeepClone();
        _runs.SaveRunRequest(context, request, parameters);

        _cancelRequested = false;
        _isRunning = true;
        context.Status = "running";
        ClearResult();
        RunProgress.Value = 0;
        SetRunStatus("运行中", "PrimaryBrush");
        LogLine($"开始运行：{plugin.Name}（{context.RunId}，项目 {_projects.CurrentProject}）");
        LogLine($"请求文件：{context.RequestPath}");
        DataInputHost.IsEnabled = false;
        ParameterHost.IsEnabled = false;
        PluginList.IsEnabled = false;
        ProjectCombo.IsEnabled = false;
        RunAlgorithmButton.IsEnabled = false;
        UpdateRunButtons();
        SaveCurrentState();

        PluginRunResult? result = null;
        try
        {
            _activeHandle = _pythonRunner.Start(plugin, environment, context.RequestPath, evt => OnPythonEvent(evt, context));
            var exitCode = await _activeHandle.Completion;
            if (_closing)
                return new PluginRunOutcome { Status = "cancelled", Summary = "窗口已关闭，运行中止。", RunId = context.RunId, RunDirectory = context.Directory };

            result = _runs.LoadResult(context);
            if (result is null)
            {
                var fallbackSummary = _cancelRequested ? "用户已取消运行。" : $"运行结束但未生成 result.json（退出码 {exitCode}）。";
                _runs.WriteFallbackResult(context, _cancelRequested ? "cancelled" : "error", fallbackSummary);
                result = _runs.LoadResult(context);
                if (result is null)
                {
                    result = new PluginRunResult
                    {
                        Status = "error",
                        Summary = fallbackSummary
                    };
                }
            }

            RenderResult(result, context);
            context.Status = result.Status;
            context.CompletedAt = DateTime.Now;
            if (result.Status == "cancelled")
                context.CancelledReason = _cancelRequested ? "用户点击取消" : "运行进程未正常退出";
            // 把身份、时间、输入、参数、预处理并入 result.json，保证本次运行可审计。
            _runs.FinalizeResult(context, result.Status);
            switch (result.Status)
            {
                case "success":
                    RunProgress.Value = 100;
                    SetRunStatus("运行成功", "SuccessBrush");
                    LogLine($"运行成功：{result.Summary}");
                    break;
                case "cancelled":
                    SetRunStatus("已取消", "WarningBrush");
                    LogLine("运行已取消。");
                    break;
                default:
                    SetRunStatus("运行失败", "DangerBrush");
                    LogLine($"运行失败：{result.Summary}");
                    break;
            }
        }
        catch (Exception ex)
        {
            context.Status = "error";
            context.CompletedAt = DateTime.Now;
            _runs.WriteFallbackResult(context, "error", ex.Message);
            _runs.FinalizeResult(context, "error", ex.Message);
            result = _runs.LoadResult(context);
            if (result is null)
            {
                result = new PluginRunResult { Status = "error", Summary = ex.Message };
            }
            RenderResult(result, context);
            SetRunStatus("运行失败", "DangerBrush");
            AddLog($"运行异常：{ex.Message}");
            LogLine($"运行异常：{ex}");
        }
        finally
        {
            _isRunning = false;
            // Dispose 会关闭 stdin、必要时终止整棵进程树，并等到进程真正退出后才释放句柄。
            var handle = _activeHandle;
            _activeHandle = null;
            handle?.Dispose();

            // 只清理本次运行目录里遗留的中转文件（*.tmp），不碰 result.json / artifacts 里的正式产物。
            TempFilePolicy.CleanScratch(context.Directory, AddLog);

            PluginList.IsEnabled = true;
            ProjectCombo.IsEnabled = true;
            DataInputHost.IsEnabled = _selectedPlugin?.CanRun == true;
            ParameterHost.IsEnabled = _selectedPlugin?.CanRun == true;
            UpdateRunButtons();
            RefreshHistory();
            SaveCurrentState();
            LogLine("本次运行结束。");
        }

        return new PluginRunOutcome
        {
            Status = result?.Status ?? "error",
            Summary = result?.Summary ?? "",
            RunId = context.RunId,
            RunDirectory = context.Directory,
            Result = result
        };
    }

    private string? ValidateBeforeRun(PluginEntry plugin)
    {
        if (!plugin.IsValid) return $"插件无效：{plugin.Error}";
        var tableInputs = plugin.Manifest.Inputs.Where(x => string.Equals(x.Type, "table", StringComparison.OrdinalIgnoreCase)).ToList();
        if (tableInputs.Count > 1) return "当前基座一次只支持一个 table 输入。";
        var table = tableInputs.FirstOrDefault();

        if (table is not null)
        {
            if (string.IsNullOrWhiteSpace(_selectedInputPath)) return "请选择数据文件。";
            if (!File.Exists(_selectedInputPath)) return "数据文件不存在。";
            if (_tableInfo is null) return "数据表尚未读取完成，请稍候。";
            if (string.IsNullOrWhiteSpace(_selectedTarget)
                || !_tableInfo.Columns.Contains(_selectedTarget)) return "请选择有效的目标列。";
            _selectedFeatures = new HashSet<string>(CurrentSelectedFeatures(), StringComparer.Ordinal);
            if (_selectedFeatures.Count == 0) return "请至少选择一个特征列。";
        }

        foreach (var input in plugin.Manifest.Inputs.Where(x => !string.Equals(x.Type, "table", StringComparison.OrdinalIgnoreCase)))
        {
            var path = _fileInputBoxes.TryGetValue(input.Name, out var box) ? box.Text.Trim() : "";
            if (path.Length == 0)
            {
                if (input.Required) return $"{input.Label}：请选择文件。";
                continue;
            }
            if (!File.Exists(path)) return $"{input.Label}：文件不存在。";
        }

        if (_parameterForm is null) return "参数页尚未生成。";
        var errors = _parameterForm.Validate();
        if (errors.Count > 0) return string.Join("；", errors);
        return null;
    }

    private JsonObject BuildInputs(PluginEntry plugin)
    {
        var inputs = new JsonObject();
        var table = plugin.Manifest.Inputs.FirstOrDefault(x => string.Equals(x.Type, "table", StringComparison.OrdinalIgnoreCase));
        if (table is not null)
        {
            if (string.IsNullOrWhiteSpace(_selectedInputPath)) throw new InvalidOperationException("缺少数据文件。");
            if (string.IsNullOrWhiteSpace(_selectedTarget)) throw new InvalidOperationException("缺少目标列。");
            var features = new JsonArray();
            foreach (var feature in _selectedFeatures) features.Add(feature);
            inputs[table.Name] = new JsonObject
            {
                ["path"] = _selectedInputPath,
                ["format"] = Path.GetExtension(_selectedInputPath),
                ["fields"] = new JsonObject
                {
                    ["target"] = _selectedTarget,
                    ["features"] = features
                }
            };
        }

        foreach (var input in plugin.Manifest.Inputs.Where(x => !string.Equals(x.Type, "table", StringComparison.OrdinalIgnoreCase)))
        {
            var path = _fileInputBoxes.TryGetValue(input.Name, out var box) ? box.Text.Trim() : "";
            if (path.Length == 0) continue;
            inputs[input.Name] = new JsonObject
            {
                ["path"] = path,
                ["format"] = Path.GetExtension(path)
            };
        }
        return inputs;
    }

    private void OnPythonEvent(PythonEvent evt, RunContext context)
    {
        if (_closing) return;
        try
        {
            Dispatcher.BeginInvoke(new Action(() => HandlePythonEvent(evt, context)));
        }
        catch
        {
            // 窗口正在关闭。
        }
    }

    private void HandlePythonEvent(PythonEvent evt, RunContext context)
    {
        // 只接受属于当前任务的事件，旧任务（已取消/已重跑）的残留输出直接丢弃。
        if (_currentRun is null || !string.Equals(_currentRun.RunId, context.RunId, StringComparison.Ordinal)) return;
        if (!string.IsNullOrWhiteSpace(evt.RunId) &&
            !string.Equals(evt.RunId, context.RunId, StringComparison.Ordinal)) return;

        switch (evt.Type)
        {
            case "log":
                if (!string.IsNullOrWhiteSpace(evt.Message))
                {
                    LogLine(evt.Message!);
                    _pluginContext?.RaiseLog(evt.Message!);
                }
                break;
            case "stderr":
                if (!string.IsNullOrWhiteSpace(evt.Message)) LogLine($"[stderr] {evt.Message}");
                break;
            case "progress":
                if (evt.Percent is not null)
                {
                    RunProgress.Value = evt.Percent.Value;
                    _pluginContext?.RaiseProgress(evt.Percent.Value, evt.Message);
                }
                if (!string.IsNullOrWhiteSpace(evt.Message))
                {
                    SetRunStatus(evt.Message!, "PrimaryBrush");
                    _runs.AppendLog(context, $"进度 {evt.Percent}% · {evt.Message}");
                }
                break;
            case "error":
                if (!string.IsNullOrWhiteSpace(evt.Message)) LogLine($"错误：{evt.Message}");
                SetRunStatus("运行失败", "DangerBrush");
                break;
            case "cancelled":
                if (!string.IsNullOrWhiteSpace(evt.Message)) LogLine(evt.Message!);
                SetRunStatus("已取消", "WarningBrush");
                break;
            case "trial_started":
            case "trial_completed":
            case "best_updated":
            case "optimization_completed":
                // 优化事件与常规运行共用同一条 JSONL 通道，格式保持兼容。
                HandleOptimizationEvent(evt, context);
                break;
        }
    }

    private void RenderResult(PluginRunResult result, RunContext context)
    {
        _lastResultContext = context;
        ResultSection.Visibility = Visibility.Visible;
        ViewResultButton.Visibility = Visibility.Visible;
        ResultSummaryText.Text = string.IsNullOrWhiteSpace(result.Summary) ? "（没有摘要）" : result.Summary;
        EvaluationText.Text = "评价状态：未自动判定；执行成功仅表示流程完成，请结合指标与数据判断效果。";
        var alerts = new List<string>();
        foreach (var metric in result.Metrics)
        {
            if (!double.TryParse(metric.Value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) continue;
            var key = metric.Key.ToLowerInvariant().Replace("²", "2");
            if (!double.IsFinite(value) || (key.Contains("r2") && (value < 0 || value > 1))
                || ((key.Contains("rmse") || key.Contains("mse") || key.Contains("mae")) && value < 0))
                alerts.Add($"{metric.Key}={value:G4}");
        }
        if (alerts.Count > 0) EvaluationText.Text = "评价提示：发现异常或较差指标（" + string.Join("；", alerts) + "），请检查数据、划分和模型适用性。";
        ResultSummaryText.Text = $"执行状态：{result.Status} · Run ID：{context.RunId}\n" + ResultSummaryText.Text;
        MetricsPanel.Children.Clear();
        if (result.Metrics.Count == 0)
        {
            MetricsPanel.Children.Add(new TextBlock
            {
                Text = "本次运行没有指标。",
                Style = (Style)FindResource("MutedTextStyle"),
                Margin = new Thickness(0, 0, 0, 8)
            });
        }
        else
        {
            foreach (var pair in result.Metrics)
            {
                MetricsPanel.Children.Add(BuildMetricCard(pair.Key, pair.Value));
            }
        }

        ArtifactsPanel.Children.Clear();
        if (result.Artifacts.Count == 0)
        {
            ArtifactsPanel.Children.Add(new TextBlock
            {
                Text = "本次运行没有登记结果文件。",
                Style = (Style)FindResource("MutedTextStyle")
            });
        }
        else
        {
            foreach (var artifact in result.Artifacts)
            {
                var button = new Button
                {
                    Content = $"{artifact.Name}  ·  {artifact.Kind}",
                    Style = (Style)FindResource("GhostButtonStyle"),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Tag = artifact.Path,
                    ToolTip = artifact.Path,
                    IsEnabled = File.Exists(artifact.Path)
                };
                button.Click += OpenArtifact_Click;
                ArtifactsPanel.Children.Add(button);
            }
        }

        ExportRunButton.IsEnabled = true;
        OpenRunFolderButton.IsEnabled = true;

        // 多格式导出：按本次真实结果重建可导出条目。
        RefreshExportItems(result, context);

        // 统一结果清单：不假设算法一定有 R²/RMSE，按 type 走通用渲染。
        RenderResultTabs(result, context);

        // 运行时插件自己也可以输出相关性；与前置分析步骤共用同一个展示控件。
        CorrelationResultView.Render(result.Correlation);
    }

    private FrameworkElement BuildResultItem(ResultItem item)
    {
        switch (item.Type)
        {
            case "metric":
                return new StackPanel
                {
                    Margin = new Thickness(0, 0, 0, 8),
                    Children =
                    {
                        BuildMetricCard(item.Title, item.Value)
                    }
                };
            case "log":
            case "logtext":
                return BuildSectionCard(item.Title, new TextBlock
                {
                    Text = item.Value?.ToString() ?? item.Description ?? "",
                    FontSize = 12,
                    FontFamily = new FontFamily("Consolas"),
                    Foreground = (Brush)FindResource("TextPrimaryBrush"),
                    TextWrapping = TextWrapping.Wrap
                });
            case "table":
                return BuildSectionCard(item.Title, BuildResultTable(item));
            case "image":
            case "plot":
                return BuildSectionCard(item.Title, BuildResultImage(item));
            case "model":
            case "file":
            default:
                return BuildSectionCard(item.Title, BuildResultFileLink(item));
        }
    }

    private FrameworkElement BuildSectionCard(string title, FrameworkElement content)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(title) ? "结果" : title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            Margin = new Thickness(0, 0, 0, 6)
        });
        stack.Children.Add(content);
        return new Border
        {
            Background = (Brush)FindResource("SoftBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 12, 0, 0),
            Child = stack
        };
    }

    private FrameworkElement BuildResultTable(ResultItem item)
    {
        var grid = new Grid();
        var columnCount = Math.Max(item.Columns.Count, item.Rows.Count == 0 ? 0 : item.Rows.Max(x => x.Count));
        if (columnCount == 0)
        {
            return new TextBlock
            {
                Text = "该表格没有数据。",
                Style = (Style)FindResource("MutedTextStyle")
            };
        }
        for (var i = 0; i < columnCount; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        void AddRow(IReadOnlyList<string> cells, bool header)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var row = grid.RowDefinitions.Count - 1;
            for (var i = 0; i < columnCount; i++)
            {
                var text = new TextBlock
                {
                    Text = i < cells.Count ? cells[i] : "",
                    FontSize = 11,
                    Margin = new Thickness(0, 3, 18, 3),
                    Foreground = (Brush)FindResource(header ? "TextPrimaryBrush" : "TextMutedBrush"),
                    FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal
                };
                Grid.SetRow(text, row);
                Grid.SetColumn(text, i);
                grid.Children.Add(text);
            }
        }

        if (item.Columns.Count > 0) AddRow(item.Columns, true);
        foreach (var row in item.Rows) AddRow(row, false);
        return new ScrollViewer
        {
            MaxHeight = 260,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = grid
        };
    }

    private FrameworkElement BuildResultImage(ResultItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path))
        {
            return new TextBlock
            {
                Text = $"图片文件不存在：{item.Path}",
                Style = (Style)FindResource("MutedTextStyle"),
                TextWrapping = TextWrapping.Wrap
            };
        }
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(item.Path, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return new Image
            {
                Source = bitmap,
                MaxHeight = 360,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Left
            };
        }
        catch
        {
            // 不是位图（例如 svg/html），退化为文件链接。
            return BuildResultFileLink(item);
        }
    }

    private FrameworkElement BuildResultFileLink(ResultItem item)
    {
        var stack = new StackPanel();
        if (!string.IsNullOrWhiteSpace(item.Description))
        {
            stack.Children.Add(new TextBlock
            {
                Text = item.Description,
                Style = (Style)FindResource("MutedTextStyle"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6)
            });
        }
        var path = item.Path ?? "";
        var button = new Button
        {
            Content = File.Exists(path)
                ? $"{Path.GetFileName(path)}  ·  {(string.IsNullOrWhiteSpace(item.Kind) ? item.TypeLabel : item.Kind)}"
                : $"{Path.GetFileName(path)}（文件不存在）",
            Style = (Style)FindResource("GhostButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Tag = path,
            ToolTip = path,
            IsEnabled = File.Exists(path)
        };
        button.Click += OpenArtifact_Click;
        stack.Children.Add(button);
        return stack;
    }

    private void PopulateCorrelationMethods()
    {
        if (CorrelationMethodCombo is null) return;
        CorrelationMethodCombo.Items.Clear();
        foreach (var (tag, label) in new[]
                 {
                     ("pearson", "Pearson（线性）"),
                     ("spearman", "Spearman（秩）"),
                     ("kendall", "Kendall（秩）")
                 })
        {
            CorrelationMethodCombo.Items.Add(new ComboBoxItem { Content = label, Tag = tag });
        }
        CorrelationMethodCombo.SelectedIndex = 0;
    }


    private FrameworkElement BuildMetricCard(string name, JsonNode? value)
    {
        var border = new Border
        {
            Background = (Brush)FindResource("SoftBrush"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 8, 8),
            MinWidth = 130
        };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 11,
            Foreground = (Brush)FindResource("TextMutedBrush")
        });
        stack.Children.Add(new TextBlock
        {
            Text = FormatMetricValue(value),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            Margin = new Thickness(0, 4, 0, 0)
        });
        border.Child = stack;
        return border;
    }

    private static string FormatMetricValue(JsonNode? node)
    {
        if (node is null) return "-";
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text)) return text;
            if (value.TryGetValue<bool>(out var flag)) return flag ? "是" : "否";
            if (value.TryGetValue<double>(out var number)) return number.ToString("0.######", CultureInfo.InvariantCulture);
        }
        return node.ToJsonString();
    }

    private void OpenArtifact_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path }) return;
        if (File.Exists(path))
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return;
        }
        MessageBox.Show(this, $"结果文件不存在：{path}", "打开文件", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void ExportRun_Click(object sender, RoutedEventArgs e)
    {
        if (_lastResultContext is null)
        {
            MessageBox.Show(this, "还没有可导出的运行。", "导出运行", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new SaveFileDialog
        {
            Title = "导出本次运行",
            Filter = "ZIP 压缩包|*.zip",
            FileName = $"{_projects.CurrentProject}_{_lastResultContext.RunId}.zip",
            InitialDirectory = _lastResultContext.Directory
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            _runs.ExportRun(_lastResultContext, dialog.FileName);
            AddLog($"已导出运行 ZIP：{dialog.FileName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenRunFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_lastResultContext is null) return;
        OpenPathInExplorer(_lastResultContext.Directory);
    }

    private void OpenCurrentRunsFolder_Click(object sender, RoutedEventArgs e)
    {
        OpenPathInExplorer(_projects.CurrentRunsDirectory);
    }

    private void OpenConfigFolder_Click(object sender, RoutedEventArgs e)
    {
        OpenPathInExplorer(AppPaths.Config);
    }

    private void OpenPluginFolder_Click(object sender, RoutedEventArgs e)
    {
        OpenPathInExplorer(_selectedPlugin?.Directory ?? AppPaths.Plugins);
    }

    private void FocusAlgorithmSearch_Click(object sender, RoutedEventArgs e)
    {
        if (_sidebarCollapsed) { _sidebarCollapsed = false; ApplyLayout(); SaveLayout(); }
        PluginSearchBox.Focus();
        PluginSearchBox.SelectAll();
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        _logs.Clear();
    }

    private void ToggleLogDrawer_Click(object sender, RoutedEventArgs e)
    {
        LogDrawer.Visibility = LogDrawer.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (LogDrawer.Visibility == Visibility.Visible && _logs.Count > 0)
            LogList.ScrollIntoView(_logs[^1]);
    }

    private async void EnvironmentCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        _environments.Reload();
        _capabilities.Reload();
        _plugins.Refresh();
        PopulateGroupFilters();
        RefreshPluginList(_selectedPlugin?.Id);
        var entry = _selectedPlugin is null
            ? null
            : _plugins.Plugins.FirstOrDefault(x => string.Equals(x.Id, _selectedPlugin.Id, StringComparison.OrdinalIgnoreCase));
        if (entry is not null) SelectNavItem(entry.Id, entry);
        await UpdateEnvironmentTextAsync();
        await ShowEnvironmentInfoAsync();
    }

    /// <summary>
    /// 轻量级「文件清理」入口：打开清理窗口（磁盘占用 / 预计释放空间 / 清理结果 / 运行结果勾选删除）。
    /// 具体删除范围由 FileCleanupService 按路径归属校验，不靠文件名猜。
    /// </summary>
    private void CleanTemp_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning)
        {
            AddLog("运行中不允许清理，请等待本次运行结束或先取消。");
            return;
        }

        CleanTempButton.IsEnabled = false;
        try
        {
            var window = new FileCleanupWindow(_fileCleanup, AddLog) { Owner = this };
            window.ShowDialog();

            // 清理后内存缓存可能已失效，重置界面上的体检结论，避免继续显示过期结果。
            _dataAnalysis.Clear();
            _correlationResult = null;
            RefreshDataStateAfterCleanup();
        }
        catch (Exception ex)
        {
            AddLog($"打开文件清理失败：{ex.Message}");
            MessageBox.Show(this, ex.Message, "文件清理", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            CleanTempButton.IsEnabled = true;
            RefreshHistory();
        }
    }

    /// <summary>
    /// 清理后重置当前数据的体检展示。
    /// 只重置界面状态并重新计算一次体检（不重新读表、不动磁盘文件）。
    /// </summary>
    private void RefreshDataStateAfterCleanup()
    {
        DataProfileView.Reset();
        UpdatePreprocessWarning();
        _dataReport = null;
        _dataReportVersion++;

        var path = _selectedInputPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        var plugin = _selectedPlugin;
        if (plugin is null) return;
        var environment = _environments.Get(plugin.Manifest.Runtime.EnvironmentId);
        // 缓存已清空，这里会真正重跑一次数据体检，保证界面结论与磁盘一致。
        _ = RefreshDataProfileAsync(path, _selectedTarget, environment?.Python ?? "");
    }

    private async void ShowEnvironmentInfo_Click(object sender, RoutedEventArgs e)
    {
        await ShowEnvironmentInfoAsync();
    }

    private async Task ShowEnvironmentInfoAsync()
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(_environments.LastError))
            builder.AppendLine($"配置问题：{_environments.LastError}").AppendLine();
        if (_environments.Environments.Count == 0)
        {
            builder.AppendLine("尚未配置任何 Python 环境，请检查 Config/python-environments.json。");
        }
        else
        {
            foreach (var environment in _environments.Environments)
            {
                var exists = File.Exists(environment.Python);
                var version = exists ? await _environments.GetVersionAsync(environment.Id) : null;
                builder.AppendLine($"{environment.Name}（{environment.Id}）");
                builder.AppendLine($"  {environment.Python}");
                builder.AppendLine($"  {(exists ? version ?? "无法获取版本" : "解释器不存在")}");
                builder.AppendLine();
            }
        }
        var text = builder.ToString().Trim();
        AddLog("环境检查：" + text.Replace(Environment.NewLine, " | "));
        MessageBox.Show(this, text, "运行环境", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task UpdateEnvironmentTextAsync()
    {
        var plugin = _selectedPlugin;
        if (plugin is null)
        {
            EnvironmentText.Text = "当前环境：未选择算法";
            return;
        }
        var environment = _environments.Get(plugin.Manifest.Runtime.EnvironmentId);
        if (environment is null)
        {
            EnvironmentText.Text = $"当前环境：未配置（{plugin.Manifest.Runtime.EnvironmentId}）";
            return;
        }
        var version = await _environments.GetVersionAsync(environment.Id);
        if (_selectedPlugin is null || !string.Equals(_selectedPlugin.Id, plugin.Id, StringComparison.OrdinalIgnoreCase)) return;
        EnvironmentText.Text = version is null
            ? $"当前环境：{environment.Name} · 解释器不可用"
            : $"当前环境：{environment.Name} · {version}";
    }

    /// <summary>
    /// 记录本次运行实际使用的 Python 版本；探测失败不影响运行，只留空。
    /// </summary>
    private async Task<string> ResolvePythonVersionAsync(PythonEnvironment environment)
    {
        try
        {
            var version = await _environments.GetVersionAsync(environment.Id);
            return version ?? "";
        }
        catch
        {
            return "";
        }
    }

    private void RefreshHistory()
    {
        IReadOnlyList<RunSummary> runs;
        try
        {
            runs = _runs.ListRuns(_projects.CurrentProject);
        }
        catch (Exception ex)
        {
            _history.Clear();
            HistoryHintText.Text = $"读取历史失败：{ex.Message}";
            return;
        }

        _suppressHistorySelection = true;
        RunHistoryList.SelectedItem = null;
        _history.Clear();
        foreach (var run in runs) _history.Add(run);
        _suppressHistorySelection = false;
        UpdateHistoryButtons(null);
        HistoryHintText.Text = runs.Count == 0
            ? $"{_projects.CurrentProject}：暂无历史运行。"
            : $"{_projects.CurrentProject}：{runs.Count} 次运行（已归档 {runs.Count(x => x.Archived)} 次）。";
    }

    private void RunHistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressHistorySelection || _isRunning) return;
        if (RunHistoryList.SelectedItem is not RunSummary summary) return;
        UpdateHistoryButtons(summary);
        var context = ContextFromDirectory(summary.Directory);
        _lastResultContext = context;
        var result = _runs.LoadResult(context);
        if (result is null)
        {
            ClearResult();
            ResultSection.Visibility = Visibility.Visible;
            ResultSummaryText.Text = "该运行目录没有 result.json，可能运行被中断。";
            MetricsPanel.Children.Clear();
            ResultsPanel.Children.Clear();
            ArtifactsPanel.Children.Clear();
            CorrelationResultView.Reset();
            ExportRunButton.IsEnabled = false;
            OpenRunFolderButton.IsEnabled = true;
            ResetExportPanel();
            SetRunStatus($"历史运行：{summary.StatusDisplay}", "WarningBrush");
            return;
        }

        RenderResult(result, context);
        RunProgress.Value = result.Status == "success" ? 100 : 0;
        SetRunStatus($"历史运行：{summary.StatusDisplay}",
            result.Status == "success" ? "SuccessBrush" : result.Status == "cancelled" ? "WarningBrush" : "DangerBrush");
    }

    /// <summary>历史运行被选中后，刷新“载入参数 / 重新运行 / 归档”三个按钮的可用状态。</summary>
    private void UpdateHistoryButtons(RunSummary? summary)
    {
        var hasParameters = summary is not null && File.Exists(Path.Combine(summary.Directory, "parameters.json"));
        if (ReuseHistoryParametersButton is not null) ReuseHistoryParametersButton.IsEnabled = hasParameters && !_isRunning;
        if (RerunHistoryButton is not null) RerunHistoryButton.IsEnabled = hasParameters && !_isRunning;
        if (ToggleArchiveRunButton is not null)
        {
            ToggleArchiveRunButton.IsEnabled = summary is not null && !_isRunning;
            ToggleArchiveRunButton.Content = summary?.Archived == true ? "取消归档标记" : "归档标记";
        }
    }

    /// <summary>
    /// 把历史运行的参数载入当前插件的参数表单。只在参数快照存在且当前插件匹配时生效，
    /// 不会自动写回 plugin.json，也不会覆盖 Config/parameter-state.json 之外的东西。
    /// </summary>
    private void ReuseHistoryParameters_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        if (RunHistoryList.SelectedItem is not RunSummary summary) return;
        if (_selectedPlugin is null)
        {
            AddLog("载入参数失败：请先在左侧选择对应算法插件。");
            SetRunStatus("未选择算法", "WarningBrush");
            return;
        }
        if (!string.Equals(summary.PluginId, _selectedPlugin.Id, StringComparison.OrdinalIgnoreCase))
        {
            AddLog($"载入参数失败：该运行属于插件 {summary.PluginId}，当前选择的是 {_selectedPlugin.Id}。");
            SetRunStatus("插件不匹配", "WarningBrush");
            return;
        }

        var parametersPath = Path.Combine(summary.Directory, "parameters.json");
        if (!File.Exists(parametersPath))
        {
            AddLog("载入参数失败：该运行没有 parameters.json。");
            return;
        }

        try
        {
            var saved = JsonNode.Parse(File.ReadAllText(parametersPath)) as JsonObject ?? new JsonObject();
            // 只把快照填进表单，不写回 Config/parameter-state.json，避免自动覆盖算法默认参数。
            BuildParameterForm(_selectedPlugin, saved);
            SetRunStatus($"已载入 {summary.RunId} 的参数", "PrimaryBrush");
            LogLine($"已从 {summary.RunId} 载入参数（{saved.Count} 项），请确认后手动运行。");
        }
        catch (Exception ex)
        {
            AddLog($"载入参数失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 用历史运行的参数重新运行：载入参数后触发一次常规运行。
    /// 必须由用户点击确认，不做任何“自动重跑”。
    /// </summary>
    private void RerunHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        if (RunHistoryList.SelectedItem is not RunSummary summary) return;
        if (_selectedPlugin is null || !string.Equals(summary.PluginId, _selectedPlugin.Id, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "请先在左侧选择该运行对应的算法插件，再执行重新运行。", "重新运行",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (string.IsNullOrWhiteSpace(_selectedInputPath) || !File.Exists(_selectedInputPath))
        {
            MessageBox.Show(this, "当前没有可用的输入数据文件，请先在数据输入区选择数据。", "重新运行",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ReuseHistoryParameters_Click(sender, e);
        if (_parameterForm is null) return;
        var invalid = _parameterForm.Validate();
        if (invalid.Count > 0)
        {
            MessageBox.Show(this, "参数校验未通过：" + string.Join("；", invalid), "重新运行",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var confirm = MessageBox.Show(this,
            $"将使用 {summary.RunId} 的参数，在当前选定的数据上重新运行一次。\n原始运行记录会完整保留，不会被覆盖。\n\n继续吗？",
            "重新运行", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK) return;
        RunAlgorithm_Click(sender, e);
    }

    /// <summary>归档只是打标记文件，绝不移动或删除结果目录（正式运行结果必须长期保留）。</summary>
    private void ToggleArchiveRun_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        if (RunHistoryList.SelectedItem is not RunSummary summary) return;
        var archive = !summary.Archived;
        if (!_runs.SetArchived(summary.Directory, archive))
        {
            AddLog("归档标记写入失败。");
            return;
        }
        LogLine(archive
            ? $"已为 {summary.RunId} 打上归档标记（结果文件保持原样）。"
            : $"已取消 {summary.RunId} 的归档标记。");
        RefreshHistory();
    }

    private static RunContext ContextFromDirectory(string directory)
    {
        var runId = Path.GetFileName(directory);
        var context = new RunContext
        {
            RunId = runId,
            Directory = directory,
            ArtifactsDirectory = Path.Combine(directory, "artifacts"),
            RequestPath = Path.Combine(directory, "request.json"),
            ParametersPath = Path.Combine(directory, "parameters.json"),
            ResultPath = Path.Combine(directory, "result.json"),
            LogPath = Path.Combine(directory, "run.log")
        };

        // 历史运行也要恢复完整身份，导出与重看时和实时运行一致。
        try
        {
            if (File.Exists(context.RequestPath))
            {
                var root = JsonNode.Parse(File.ReadAllText(context.RequestPath)) as JsonObject;
                if (root is not null)
                {
                    context.CapabilityId = root["capabilityId"]?.GetValue<string>() ?? "";
                    context.AlgorithmId = root["algorithmId"]?.GetValue<string>() ?? "";
                    context.PluginId = root["pluginId"]?.GetValue<string>() ?? "";
                    context.PluginName = root["pluginName"]?.GetValue<string>() ?? "";
                    context.PluginVersion = root["pluginVersion"]?.GetValue<string>() ?? "";
                }
            }
        }
        catch
        {
            // 请求文件损坏时保留目录推断值。
        }
        return context;
    }

    private void UpdateRunButtons()
    {
        // 插件自带页面显示时，运行入口在插件页面里，基座底部三个按钮一律隐藏。
        if (PluginHostPanel.Visibility == Visibility.Visible)
        {
            RunAlgorithmButton.Visibility = Visibility.Collapsed;
            CancelRunButton.Visibility = Visibility.Collapsed;
            ViewResultButton.Visibility = Visibility.Collapsed;
            RefreshOptimizationButtonState(customUiVisible: true);
            if (_isRunning) UpdateHistoryButtons(null);
            return;
        }

        var plugin = _selectedPlugin;
        var table = plugin?.Manifest.Inputs.FirstOrDefault(x => string.Equals(x.Type, "table", StringComparison.OrdinalIgnoreCase));
        var dataReady = table is null || _tableInfo is not null;
        RunAlgorithmButton.Visibility = _isRunning ? Visibility.Collapsed : Visibility.Visible;
        CancelRunButton.Visibility = _isRunning ? Visibility.Visible : Visibility.Collapsed;
        CancelRunButton.IsEnabled = _isRunning && !_cancelRequested;
        ViewResultButton.Visibility = !_isRunning && ResultSection.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        RunAlgorithmButton.IsEnabled = !_isRunning && plugin?.CanRun == true && dataReady;

        // 相关性分析按钮：数据就绪 + 有目标列 + 至少 2 个属性。
        var analysisCount = AnalysisFeaturePanel?.Children.OfType<CheckBox>().Count(x => x.IsChecked == true) ?? 0;
        if (AnalyzeCorrelationButton is not null)
        {
            AnalyzeCorrelationButton.IsEnabled = !_isRunning
                && !_isAnalyzingCorrelation
                && dataReady
                && !string.IsNullOrWhiteSpace(_selectedInputPath)
                && !string.IsNullOrWhiteSpace(_selectedTarget)
                && analysisCount >= 2;
        }

        // 回填按钮：只要手里有一份带目标列相关性的结果就可用。
        if (BackfillFeaturesButton is not null)
            BackfillFeaturesButton.IsEnabled = !_isRunning && ResolveCorrelationBlock() is not null;

        // 参数优化入口与运行按钮同源：只有声明了 optimization 的插件才出现，运行中禁用。
        RefreshOptimizationButtonState(customUiVisible: false);

        // 运行中禁用历史操作按钮，保证同一时刻只有一个 Python 活动进程。
        if (_isRunning) UpdateHistoryButtons(null);
    }

    private void ClearResult()
    {
        _resultGeneration++;
        ViewResultButton.Visibility = Visibility.Collapsed;
        ResultSection.Visibility = Visibility.Collapsed;
        ResultSummaryText.Text = "";
        EvaluationText.Text = "";
        MetricsPanel.Children.Clear();
        ResultsPanel.Children.Clear();
        ArtifactsPanel.Children.Clear();
        CorrelationResultView.Reset();
        ExportRunButton.IsEnabled = false;
        OpenRunFolderButton.IsEnabled = false;
        ResetExportPanel();
        // 释放上一次结果占用的内存引用：DataTable、图表控件、图片缓存、日志文本。
        ReleaseResultReferences();
    }

    /// <summary>
    /// 释放结果区对数据表、图表和图片的引用。
    /// 说明：这里不做 GC.Collect()，只把引用断开，让后续自然回收。
    /// </summary>
    private void ReleaseResultReferences()
    {
        try
        {
            for (var i = ResultTabs.Items.Count - 1; i >= 0; i--)
            {
                if (ResultTabs.Items[i] is not TabItem tab) continue;
                if (!string.Equals(tab.Tag as string, "dynamic", StringComparison.Ordinal)) continue;
                // 先断开 DataGrid 到 DataTable 的绑定，再摘除标签页，避免 DataTable 被视图长期持有。
                DetachDataGridSources(tab);
                tab.Content = null;
                ResultTabs.Items.RemoveAt(i);
            }
        }
        catch
        {
            // 释放引用失败不影响界面状态，忽略。
        }
    }

    private static void DetachDataGridSources(DependencyObject root)
    {
        switch (root)
        {
            case DataGrid grid:
                grid.ItemsSource = null;
                break;
            case TabControl tabs:
                foreach (var item in tabs.Items)
                {
                    if (item is DependencyObject child) DetachDataGridSources(child);
                }
                return;
            case ContentControl content when content.Content is DependencyObject inner:
                DetachDataGridSources(inner);
                break;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++) DetachDataGridSources(VisualTreeHelper.GetChild(root, i));
    }

    private void SetRunStatus(string text, string colorKey = "TextMutedBrush")
    {
        RunStatusText.Text = text;
        RunStatusText.Foreground = (Brush)FindResource(colorKey);
    }

    private void SaveCurrentState()
    {
        if (_selectedPlugin is null || _parameterForm is null || !_selectedPlugin.IsValid) return;
        var errors = _parameterForm.Validate();
        if (errors.Count > 0) return;
        var state = new AlgorithmState
        {
            InputPath = _selectedInputPath,
            Target = _selectedTarget,
            AnalysisFeatures = ReadChecked(AnalysisFeaturePanel),
            Features = CurrentSelectedFeatures(),
            Parameters = _parameterForm.Collect()
        };
        // 参数按算法键落盘（多个插件共用一个 algorithmId 时参数共享）；数据集进共享区。
        _parameterState.Save(_selectedPlugin.AlgorithmId, state);
    }

    private void AddText(Panel panel, string text, string colorKey, double fontSize, bool wrap = false)
    {
        panel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            Foreground = (Brush)FindResource(colorKey),
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Margin = new Thickness(0, 4, 0, 4)
        });
    }

    private void ShowWelcome()
    {
        _inspectVersion++;
        _selectedPlugin = null;
        _parameterForm = null;
        _tableInfo = null;
        _selectedInputPath = null;
        _selectedTarget = null;
        _analysisFeatures = new HashSet<string>();
        _selectedFeatures = new HashSet<string>();
        ResetWorkflowPanels();
        WelcomePanel.Visibility = Visibility.Visible;
        AlgorithmWorkspace.Visibility = Visibility.Collapsed;
        EnvironmentText.Text = "当前环境：未选择算法";
        WelcomeHintText.Text = _plugins.Plugins.Count == 0
            ? "未发现插件，请把插件文件夹放入 Plugins 后刷新。"
            : !_plugins.Plugins.Any(x => x.CanRun)
                ? $"发现 {_plugins.Plugins.Count} 个插件，但目前没有可运行的插件；请在左侧查看错误原因并刷新。"
                : "从左侧算法库选择一个算法开始。";
        UpdateRunButtons();
    }

    private void AddLog(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {message}";
        _logs.Add(line);
        while (_logs.Count > 4000) _logs.RemoveAt(0);
        if (_logs.Count > 0) LogList.ScrollIntoView(_logs[^1]);
    }

    private void LogLine(string message)
    {
        AddLog(message);
        if (_currentRun is not null) _runs.AppendLog(_currentRun, message);
    }

    private void OpenPathInExplorer(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            }
            else if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            else
            {
                MessageBox.Show(this, $"路径不存在：{path}", "打开目录", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "打开目录失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
