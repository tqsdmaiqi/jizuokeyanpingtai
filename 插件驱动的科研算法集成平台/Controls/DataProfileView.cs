using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Controls;

/// <summary>
/// 平台级「数据体检」面板：字段类型、缺失、常量列、问题清单与数据预览。
///
/// 与算法无关——任何插件在建模前都先看这一块，结论来自 Python/analyze_data.py，
/// 保证界面判断与 pandas 的判定完全一致。真实建模逻辑不在这里改，只做展示。
/// </summary>
public sealed class DataProfileView : Border
{
    private readonly TextBlock _title;
    private readonly TextBlock _info;
    private readonly TextBlock _issues;
    private readonly StackPanel _fieldPanel = new();
    private readonly StackPanel _previewPanel = new();
    private readonly Expander _previewExpander;

    public DataProfileView()
    {
        Padding = new Thickness(14);
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        Background = Resource<Brush>("SoftBrush") ?? Brushes.Transparent;
        BorderBrush = Resource<Brush>("LineBrush") ?? Brushes.LightGray;
        Visibility = Visibility.Collapsed;

        _title = new TextBlock
        {
            Text = "数据体检",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Resource<Brush>("TextPrimaryBrush") ?? Brushes.Black
        };
        _info = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Style = Resource<Style>("MutedTextStyle")
        };
        _issues = new TextBlock
        {
            Margin = new Thickness(0, 8, 0, 0),
            FontSize = 11,
            Foreground = Resource<Brush>("WarningBrush") ?? Brushes.DarkGoldenrod,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };

        var header = new StackPanel();
        header.Children.Add(_title);
        header.Children.Add(_info);

        _previewExpander = new Expander
        {
            Margin = new Thickness(0, 12, 0, 0),
            Header = new TextBlock
            {
                Text = "数据预览（前几行）",
                FontSize = 12,
                Foreground = Resource<Brush>("TextMutedBrush") ?? Brushes.Gray
            },
            Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _previewPanel
            },
            IsExpanded = false
        };

        var root = new StackPanel();
        root.Children.Add(new Expander { Header = "数据基本信息", IsExpanded = true, Content = header });
        var quality = new StackPanel();
        quality.Children.Add(_issues);
        quality.Children.Add(new TextBlock
        {
            Margin = new Thickness(0, 12, 0, 6),
            Style = Resource<Style>("MutedTextStyle"),
            Text = "字段清单（类型判定与 Python 侧一致）"
        });
        quality.Children.Add(new ScrollViewer
        {
            MaxHeight = 190,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _fieldPanel
        });
        root.Children.Add(new Expander { Header = "数据质量检查", IsExpanded = true, Content = quality });
        root.Children.Add(_previewExpander);
        Child = root;
    }

    /// <summary>渲染一份体检报告；传 null 则整块隐藏。</summary>
    public void Render(DataAnalysisReport? report)
    {
        _fieldPanel.Children.Clear();
        _previewPanel.Children.Clear();
        _issues.Visibility = Visibility.Collapsed;
        _previewExpander.Visibility = Visibility.Collapsed;

        if (report is null)
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        _info.Text = $"{report.RowCount} 行 × {report.ColumnCount} 列 · "
            + (report.ReadyForModeling ? "可直接建模" : "存在需要处理的问题");

        if (report.Issues.Count > 0)
        {
            _issues.Text = string.Join("；", report.Issues);
            _issues.Foreground = Resource<Brush>("WarningBrush") ?? Brushes.DarkGoldenrod;
            _issues.Visibility = Visibility.Visible;
        }

        foreach (var field in report.Fields.OrderBy(x => x.Kind).ThenBy(x => x.Name, StringComparer.Ordinal))
            _fieldPanel.Children.Add(BuildFieldRow(field));

        if (report.Preview.Count > 0 && report.PreviewColumns.Count > 0)
        {
            BuildPreview(report);
            _previewExpander.Visibility = Visibility.Visible;
        }

        Visibility = Visibility.Visible;
    }

    /// <summary>清空并隐藏。</summary>
    public void Reset() => Render(null);

    private FrameworkElement BuildFieldRow(DataFieldInfo field)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var name = new TextBlock
        {
            Text = field.Name,
            FontSize = 12,
            Foreground = Resource<Brush>("TextPrimaryBrush") ?? Brushes.Black,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = $"{field.Name}（{field.Dtype}）"
        };
        Grid.SetColumn(name, 0);
        grid.Children.Add(name);

        // 用颜色区分是否为可用数值列，不再额外占一行说明。
        var kind = new Border
        {
            Padding = new Thickness(6, 1, 6, 1),
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Background = KindBrush(field.Kind),
            Child = new TextBlock
            {
                Text = field.KindLabel,
                FontSize = 10,
                Foreground = Brushes.White
            }
        };
        Grid.SetColumn(kind, 1);
        grid.Children.Add(kind);

        var summary = new TextBlock
        {
            Text = field.Summary,
            FontSize = 12,
            Foreground = Resource<Brush>("TextMutedBrush") ?? Brushes.Gray,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = BuildTooltip(field)
        };
        Grid.SetColumn(summary, 2);
        grid.Children.Add(summary);

        return grid;
    }

    private static string BuildTooltip(DataFieldInfo field)
    {
        var lines = new List<string>
        {
            $"字段：{field.Name}（{field.Dtype}）",
            $"判定：{field.KindLabel}",
            $"缺失：{field.Missing} / {field.Total}（{field.MissingRatio:P0}）",
            $"取值种类：{field.Distinct}"
        };
        if (field.IsNumeric && field.Min is not null)
        {
            lines.Add($"范围：{Fmt(field.Min)} ~ {Fmt(field.Max)}");
            lines.Add($"均值：{Fmt(field.Mean)}　中位数：{Fmt(field.Median)}　标准差：{Fmt(field.Std)}");
        }
        if (field.TopValues.Count > 0)
        {
            lines.Add("出现最多的取值：");
            foreach (var pair in field.TopValues.Take(6))
                lines.Add($"  · {pair.Key}　{pair.Value} 次");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private void BuildPreview(DataAnalysisReport report)
    {
        var columns = report.PreviewColumns;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foreach (var _ in columns)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var c = 0; c < columns.Count; c++)
        {
            var header = new TextBlock
            {
                Text = columns[c],
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = Resource<Brush>("TextMutedBrush") ?? Brushes.Gray,
                Margin = new Thickness(0, 0, 10, 6),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = columns[c]
            };
            Grid.SetRow(header, 0);
            Grid.SetColumn(header, c + 1);
            grid.Children.Add(header);
        }

        for (var r = 0; r < report.Preview.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var index = new TextBlock
            {
                Text = (r + 1).ToString(CultureInfo.InvariantCulture),
                FontSize = 11,
                Foreground = Resource<Brush>("TextMutedBrush") ?? Brushes.Gray,
                Margin = new Thickness(0, 0, 10, 3)
            };
            Grid.SetRow(index, r + 1);
            Grid.SetColumn(index, 0);
            grid.Children.Add(index);

            var row = report.Preview[r];
            for (var c = 0; c < columns.Count; c++)
            {
                row.TryGetValue(columns[c], out var text);
                var cell = new TextBlock
                {
                    Text = string.IsNullOrEmpty(text) ? "—" : text,
                    FontSize = 11,
                    Foreground = Resource<Brush>("TextPrimaryBrush") ?? Brushes.Black,
                    Margin = new Thickness(0, 0, 10, 3),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = text
                };
                Grid.SetRow(cell, r + 1);
                Grid.SetColumn(cell, c + 1);
                grid.Children.Add(cell);
            }
        }

        _previewPanel.Children.Add(grid);
    }

    private Brush KindBrush(DataFieldKind kind) => kind switch
    {
        DataFieldKind.Numeric => Resource<Brush>("PrimaryBrush") ?? Brushes.SteelBlue,
        DataFieldKind.Categorical => Resource<Brush>("TextMutedBrush") ?? Brushes.Gray,
        DataFieldKind.Constant => Resource<Brush>("SuccessBrush") ?? Brushes.SeaGreen,
        DataFieldKind.Missing => Resource<Brush>("DangerBrush") ?? Brushes.IndianRed,
        _ => Resource<Brush>("WarningBrush") ?? Brushes.DarkGoldenrod
    };

    private static string Fmt(double? value) =>
        value is null ? "—" : value.Value.ToString("0.####", CultureInfo.InvariantCulture);

    private T? Resource<T>(string key) where T : class => TryFindResource(key) as T;
}
