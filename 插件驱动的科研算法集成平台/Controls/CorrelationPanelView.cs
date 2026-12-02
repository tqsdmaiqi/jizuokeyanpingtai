using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace 插件驱动的科研算法集成平台.Controls;

/// <summary>
/// 相关性分析结果展示控件。同一份渲染逻辑用在两个位置：
/// 1) 选特征前的「相关性分析」步骤；
/// 2) 运行结束后的结果区。
/// 数据来源是 Python/correlation_analysis.py 产出的结构化摘要。
/// </summary>
public sealed class CorrelationPanelView : Border
{
    private readonly TextBlock _title;
    private readonly TextBlock _info;
    private readonly TextBlock _warnings;
    private readonly TextBlock _targetHeader;
    private readonly StackPanel _targetPanel = new();
    private readonly StackPanel _topPairPanel = new();
    private readonly StackPanel _matrixPanel = new();
    private string _titleText = "相关性分析结果";

    public CorrelationPanelView()
    {
        Padding = new Thickness(16);
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        Background = Resource<Brush>("SoftBrush") ?? Brushes.Transparent;
        BorderBrush = Resource<Brush>("LineBrush") ?? Brushes.LightGray;
        Visibility = Visibility.Collapsed;

        _title = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Resource<Brush>("TextPrimaryBrush") ?? Brushes.Black
        };
        _info = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Style = Resource<Style>("MutedTextStyle")
        };
        _warnings = new TextBlock
        {
            Margin = new Thickness(0, 8, 0, 0),
            FontSize = 11,
            Foreground = Resource<Brush>("WarningBrush") ?? Brushes.DarkGoldenrod,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        _targetHeader = new TextBlock
        {
            Margin = new Thickness(0, 14, 0, 8),
            Style = Resource<Style>("MutedTextStyle"),
            Text = "各字段与目标列的相关性"
        };

        var header = new Grid();
        header.Children.Add(_title);
        header.Children.Add(_info);

        var root = new StackPanel();
        root.Children.Add(header);
        root.Children.Add(new Border { Background = Resource<Brush>("PrimaryLightBrush"), Padding = new Thickness(10), CornerRadius = new CornerRadius(6), Child = _warnings });
        root.Children.Add(_targetHeader);
        root.Children.Add(_targetPanel);
        root.Children.Add(new TextBlock
        {
            Margin = new Thickness(0, 14, 0, 8),
            Style = Resource<Style>("MutedTextStyle"),
            Text = "最强字段对"
        });
        root.Children.Add(_topPairPanel);
        root.Children.Add(new TextBlock
        {
            Margin = new Thickness(0, 14, 0, 8),
            Style = Resource<Style>("MutedTextStyle"),
            Text = "相关系数矩阵"
        });
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _matrixPanel
        };
        root.Children.Add(new Expander { Header = "展开 / 折叠相关性矩阵", IsExpanded = false, Content = scroll });
        Child = root;
    }

    /// <summary>面板标题，可在 XAML 里覆盖。</summary>
    public string Title
    {
        get => _titleText;
        set
        {
            _titleText = string.IsNullOrWhiteSpace(value) ? "相关性分析结果" : value;
            _title.Text = _titleText;
        }
    }

    /// <summary>渲染一次相关性分析摘要；传 null 则整块隐藏。</summary>
    public void Render(JsonObject? correlation)
    {
        _targetPanel.Children.Clear();
        _topPairPanel.Children.Clear();
        _matrixPanel.Children.Clear();
        _warnings.Visibility = Visibility.Collapsed;
        _title.Text = _titleText;

        if (correlation is null)
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        var methodLabel = ReadText(correlation["method_label"]);
        if (string.IsNullOrWhiteSpace(methodLabel)) methodLabel = "Pearson";
        var sampleCount = ReadNumber(correlation["sample_count"]);
        var columns = ReadStringList(correlation["columns"]);
        _info.Text = sampleCount is null
            ? $"{methodLabel} · {columns.Count} 个字段"
            : $"{methodLabel} · {sampleCount:0} 行样本 · {columns.Count} 个字段";

        var warnings = ReadStringList(correlation["warnings"]);
        if (warnings.Count > 0)
        {
            _warnings.Text = string.Join("；", warnings);
            _warnings.Visibility = Visibility.Visible;
        }

        var target = ReadText(correlation["target"]);
        _targetHeader.Text = string.IsNullOrWhiteSpace(target)
            ? "各字段之间的相关性（未指定目标列）"
            : $"各字段与目标列的相关性（{target}）";

        var targetRows = ReadPairs(correlation["target_correlations"], "column");
        if (targetRows.Count > 0)
        {
            foreach (var row in targetRows)
                _targetPanel.Children.Add(BuildRow(row.Name, row.Value));
        }
        else
        {
            _targetPanel.Children.Add(Muted("没有可用的目标列相关性。"));
        }

        var topPairs = ReadPairs(correlation["top_pairs"], "a", "b");
        if (topPairs.Count > 0)
        {
            foreach (var pair in topPairs)
                _topPairPanel.Children.Add(BuildRow(pair.Name, pair.Value));
        }
        else
        {
            _topPairPanel.Children.Add(Muted("没有可用的字段对。"));
        }
        if (topPairs.Any(x => x.Value is double v && Math.Abs(v) >= 0.8))
        {
            _warnings.Text += "\n高相关提示：存在 |r| ≥ 0.8 的特征对，可能包含冗余信息；请自行判断，平台不会自动删除特征。";
            _warnings.Visibility = Visibility.Visible;
        }
        BuildMatrix(correlation, columns);
        Visibility = Visibility.Visible;
    }

    /// <summary>清空并隐藏。</summary>
    public void Reset() => Render(null);

    private FrameworkElement BuildRow(string label, double? value)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });

        var name = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = Resource<Brush>("TextPrimaryBrush") ?? Brushes.Black,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = label
        };
        Grid.SetColumn(name, 0);
        grid.Children.Add(name);

        // 用星号列宽占比表示 |r|，正负相关用颜色区分，不依赖控件实际宽度。
        var ratio = value is null ? 0.0 : Math.Min(1.0, Math.Abs(value.Value));
        var trackGrid = new Grid();
        trackGrid.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(ratio, GridUnitType.Star)
        });
        trackGrid.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(Math.Max(0.0001, 1 - ratio), GridUnitType.Star)
        });
        var colorKey = value is null ? "LineBrush" : value.Value >= 0 ? "PrimaryBrush" : "DangerBrush";
        var fill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = Resource<Brush>(colorKey) ?? Brushes.Gray
        };
        Grid.SetColumn(fill, 0);
        trackGrid.Children.Add(fill);
        var track = new Border
        {
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Background = Resource<Brush>("LineBrush") ?? Brushes.Gainsboro,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Child = trackGrid
        };
        Grid.SetColumn(track, 1);
        grid.Children.Add(track);

        var valueText = new TextBlock
        {
            Text = value is null ? "—" : value.Value.ToString("0.000", CultureInfo.InvariantCulture),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Resource<Brush>("TextMutedBrush") ?? Brushes.Gray
        };
        Grid.SetColumn(valueText, 2);
        grid.Children.Add(valueText);

        return grid;
    }

    private void BuildMatrix(JsonObject correlation, List<string> columns)
    {
        if (correlation["matrix"] is not JsonObject matrix || columns.Count == 0) return;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        foreach (var _ in columns)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });

        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var i = 0; i < columns.Count; i++)
        {
            var header = new TextBlock
            {
                Text = columns[i],
                FontSize = 11,
                Foreground = Resource<Brush>("TextMutedBrush") ?? Brushes.Gray,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(2, 0, 2, 6),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = columns[i]
            };
            Grid.SetRow(header, 0);
            Grid.SetColumn(header, i + 1);
            grid.Children.Add(header);
        }

        for (var r = 0; r < columns.Count; r++)
        {
            var rowName = columns[r];
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var rowLabel = new TextBlock
            {
                Text = rowName,
                FontSize = 11,
                Foreground = Resource<Brush>("TextPrimaryBrush") ?? Brushes.Black,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 8, 4),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = rowName
            };
            Grid.SetRow(rowLabel, r + 1);
            Grid.SetColumn(rowLabel, 0);
            grid.Children.Add(rowLabel);

            var rowNode = matrix[rowName] as JsonObject;
            for (var c = 0; c < columns.Count; c++)
            {
                var isDiagonal = c == r;
                var node = isDiagonal ? null : rowNode?[columns[c]];
                // 对角线是“字段与自己”，恒等于 1，不是相关关系，用占位符避免误读。
                var cell = new TextBlock
                {
                    Text = isDiagonal ? "—" : FormatCell(node),
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(2, 0, 2, 4),
                    Foreground = isDiagonal
                        ? Resource<Brush>("LineBrush") ?? Brushes.Gainsboro
                        : CellBrush(node)
                };
                Grid.SetRow(cell, r + 1);
                Grid.SetColumn(cell, c + 1);
                grid.Children.Add(cell);
            }
        }

        _matrixPanel.Children.Add(grid);
    }

    private TextBlock Muted(string text) => new()
    {
        Text = text,
        Style = Resource<Style>("MutedTextStyle")
    };

    private static string FormatCell(JsonNode? node)
    {
        var number = ReadNumber(node);
        return number is null ? "—" : number.Value.ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static Brush CellBrush(JsonNode? node)
    {
        var number = ReadNumber(node);
        if (number is null) return Resource<Brush>("TextMutedBrush") ?? Brushes.Gray;
        var abs = Math.Abs(number.Value);
        if (abs >= 0.8)
            return Resource<Brush>(number.Value >= 0 ? "PrimaryBrush" : "DangerBrush") ?? Brushes.SteelBlue;
        if (abs >= 0.5) return Resource<Brush>("TextPrimaryBrush") ?? Brushes.Black;
        return Resource<Brush>("TextMutedBrush") ?? Brushes.Gray;
    }

    private static T? Resource<T>(string key) where T : class
        => Application.Current?.TryFindResource(key) as T;

    private static string ReadText(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return "";
    }

    private static double? ReadNumber(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<double>(out var number)) return number;
        return null;
    }

    private static List<string> ReadStringList(JsonNode? node)
    {
        var items = new List<string>();
        if (node is not JsonArray array) return items;
        foreach (var item in array)
        {
            var text = ReadText(item);
            if (!string.IsNullOrWhiteSpace(text)) items.Add(text);
        }
        return items;
    }

    private static List<(string Name, double? Value)> ReadPairs(
        JsonNode? node, string firstName, string? secondName = null)
    {
        var items = new List<(string, double?)>();
        if (node is not JsonArray array) return items;
        foreach (var item in array.OfType<JsonObject>())
        {
            var name = ReadText(item[firstName]);
            if (secondName is not null)
            {
                var second = ReadText(item[secondName]);
                // 字段与自身不构成相关关系，直接丢弃。
                if (string.Equals(name, second, StringComparison.Ordinal)) continue;
                if (!string.IsNullOrWhiteSpace(second)) name = $"{name} ~ {second}";
            }
            if (string.IsNullOrWhiteSpace(name)) continue;
            items.Add((name, ReadNumber(item["value"])));
        }
        return items;
    }
}
