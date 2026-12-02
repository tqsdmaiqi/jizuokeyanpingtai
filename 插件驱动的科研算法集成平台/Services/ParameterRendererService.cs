using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Services;

public sealed class ParameterField
{
    public required PluginParameter Definition { get; init; }
    public required FrameworkElement Editor { get; init; }
    public required Func<JsonNode?> GetValue { get; init; }
    public required Func<string?> Validate { get; init; }
    /// <summary>column / multicolumn 用：数据表变化后刷新候选列，其它类型为 null。</summary>
    public Action<IReadOnlyList<string>>? ApplyColumns { get; init; }
}

public sealed class ParameterForm
{
    public required FrameworkElement Root { get; init; }
    public required IReadOnlyList<ParameterField> Fields { get; init; }

    /// <summary>数据表载入或切换后，把最新的列名推给 column / multicolumn 编辑器。</summary>
    public void UpdateColumns(IReadOnlyList<string> columns)
    {
        foreach (var field in Fields) field.ApplyColumns?.Invoke(columns);
    }

    public JsonObject Collect()
    {
        var result = new JsonObject();
        foreach (var field in Fields)
        {
            result[field.Definition.Name] = field.GetValue();
        }
        return result;
    }

    public List<string> Validate()
    {
        var errors = new List<string>();
        foreach (var field in Fields)
        {
            var error = field.Validate();
            if (!string.IsNullOrWhiteSpace(error)) errors.Add(error);
        }
        return errors;
    }
}

public sealed class ParameterRendererService
{
    private static readonly Brush TextBrush = new SolidColorBrush(Color.FromRgb(0x1F, 0x29, 0x37));
    private static readonly Brush MutedBrush = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
    private static readonly Brush PrimaryBrush = new SolidColorBrush(Color.FromRgb(0x08, 0x66, 0xEA));

    /// <param name="columns">
    /// 当前数据表的列名，供 column / multicolumn 参数生成候选值。
    /// 载入数据表之前可以传 null，之后用 <see cref="ParameterForm.UpdateColumns"/> 刷新。
    /// </param>
    public ParameterForm Build(PluginManifest manifest, JsonObject? savedParameters, IReadOnlyList<string>? columns = null)
    {
        var fields = new List<ParameterField>();
        var root = new StackPanel();

        if (manifest.Parameters.Count == 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = "该插件没有需要配置的参数。",
                Foreground = MutedBrush,
                FontSize = 13,
                Margin = new Thickness(0, 4, 0, 8)
            });
            return new ParameterForm { Root = root, Fields = fields };
        }

        var groups = manifest.Parameters
            .GroupBy(x => string.IsNullOrWhiteSpace(x.Group) ? "参数" : x.Group)
            .ToList();

        foreach (var group in groups)
        {
            var header = new Grid { Margin = new Thickness(0, fields.Count == 0 ? 0 : 14, 0, 8) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(new Rectangle
            {
                Width = 3,
                Height = 14,
                Fill = PrimaryBrush,
                RadiusX = 1.5,
                RadiusY = 1.5,
                VerticalAlignment = VerticalAlignment.Center
            });
            var title = new TextBlock
            {
                Text = group.Key,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextBrush,
                Margin = new Thickness(8, 0, 0, 0)
            };
            Grid.SetColumn(title, 1);
            header.Children.Add(title);
            root.Children.Add(header);

            var layout = new Grid();
            root.Children.Add(layout);
            var groupEditors = new List<FrameworkElement>();
            void Arrange(double width)
            {
                var columns = width >= 650 ? 2 : 1;
                layout.ColumnDefinitions.Clear();
                layout.RowDefinitions.Clear();
                for (var i = 0; i < columns; i++) layout.ColumnDefinitions.Add(new ColumnDefinition());
                for (var i = 0; i < (groupEditors.Count + columns - 1) / columns; i++) layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (var i = 0; i < groupEditors.Count; i++)
                {
                    Grid.SetColumn(groupEditors[i], i % columns);
                    Grid.SetRow(groupEditors[i], i / columns);
                }
            }
            layout.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
            foreach (var parameter in group)
            {
                var saved = savedParameters?[parameter.Name];
                fields.Add(BuildField(parameter, saved, columns));
                groupEditors.Add(fields[^1].Editor);
                layout.Children.Add(fields[^1].Editor);
            }
            Arrange(0);
        }

        return new ParameterForm { Root = root, Fields = fields };
    }

    private static ParameterField BuildField(PluginParameter parameter, JsonNode? saved, IReadOnlyList<string>? columns)
    {
        var container = new Grid { Margin = new Thickness(0, 0, 16, 12) };
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var label = new TextBlock
        {
            Text = parameter.Label + (string.IsNullOrWhiteSpace(parameter.Unit) ? "" : $"（{parameter.Unit}）"),
            FontSize = 13,
            Foreground = TextBrush,
            VerticalAlignment = VerticalAlignment.Top,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 12, 0)
        };
        if (!string.IsNullOrWhiteSpace(parameter.Description))
            label.ToolTip = parameter.Description;
        container.Children.Add(label);

        var editorHost = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
        Grid.SetColumn(editorHost, 1);

        FrameworkElement editor;
        Func<JsonNode?> getter;
        Func<string?> validator;

        switch (parameter.Type.ToLowerInvariant())
        {
            case "integer":
                {
                    var box = MakeTextBox(saved, parameter.Default);
                    editor = box;
                    getter = () => ParseIntegerNode(box.Text, parameter);
                    validator = () => ValidateNumberText(box.Text, parameter, integer: true);
                    break;
                }
            case "number":
                {
                    var box = MakeTextBox(saved, parameter.Default);
                    editor = box;
                    getter = () => ParseNumberNode(box.Text, parameter);
                    validator = () => ValidateNumberText(box.Text, parameter, integer: false);
                    break;
                }
            case "boolean":
                {
                    var check = new CheckBox
                    {
                        Content = "启用",
                        IsChecked = ReadBool(saved, parameter.Default, false),
                        FontSize = 13,
                        Foreground = TextBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 3, 0, 0)
                    };
                    editor = check;
                    getter = () => JsonValue.Create(check.IsChecked == true);
                    validator = () => null;
                    break;
                }
            case "enum":
                {
                    var combo = new ComboBox
                    {
                        MinWidth = 100,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        FontSize = 13,
                        ItemsSource = parameter.Options,
                        SelectedItem = ReadString(saved, parameter.Default)
                    };
                    editor = combo;
                    getter = () => combo.SelectedItem is string selected ? JsonValue.Create(selected) : null;
                    validator = () => combo.SelectedItem is string ? null : $"{parameter.Label}：请选择一个选项。";
                    break;
                }
            case "file":
                {
                    var panel = new Grid { MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Left };
                    panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var box = MakeTextBox(saved, parameter.Default);
                    box.MinWidth = 100;
                    var browse = new Button
                    {
                        Content = "浏览…",
                        Padding = new Thickness(12, 5, 12, 5),
                        Margin = new Thickness(8, 0, 0, 0),
                        FontSize = 12
                    };
                    browse.Click += (_, _) =>
                    {
                        var dialog = new OpenFileDialog { Title = $"选择{parameter.Label}", Filter = "所有文件|*.*" };
                        if (dialog.ShowDialog(Window.GetWindow(box)) == true) box.Text = dialog.FileName;
                    };
                    Grid.SetColumn(browse, 1);
                    panel.Children.Add(box);
                    panel.Children.Add(browse);
                    editor = panel;
                    getter = () =>
                    {
                        var path = box.Text.Trim();
                        return path.Length == 0 ? null : JsonValue.Create(path);
                    };
                    validator = () =>
                    {
                        var path = box.Text.Trim();
                        if (path.Length == 0)
                            return parameter.Required ? $"{parameter.Label}：请选择文件。" : null;
                        return File.Exists(path) ? null : $"{parameter.Label}：文件不存在。";
                    };
                    break;
                }
            case "directory":
                {
                    var panel = new Grid { MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Left };
                    panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var box = MakeTextBox(saved, parameter.Default);
                    var browse = new Button
                    {
                        Content = "选择…",
                        Padding = new Thickness(12, 5, 12, 5),
                        Margin = new Thickness(8, 0, 0, 0),
                        FontSize = 12
                    };
                    browse.Click += (_, _) =>
                    {
                        var dialog = new OpenFolderDialog { Title = $"选择{parameter.Label}" };
                        if (Directory.Exists(box.Text.Trim())) dialog.InitialDirectory = box.Text.Trim();
                        if (dialog.ShowDialog(Window.GetWindow(box)) == true) box.Text = dialog.FolderName;
                    };
                    Grid.SetColumn(browse, 1);
                    panel.Children.Add(box);
                    panel.Children.Add(browse);
                    editor = panel;
                    getter = () =>
                    {
                        var path = box.Text.Trim();
                        return path.Length == 0 ? null : JsonValue.Create(path);
                    };
                    validator = () =>
                    {
                        var path = box.Text.Trim();
                        if (path.Length == 0)
                            return parameter.Required ? $"{parameter.Label}：请选择目录。" : null;
                        return Directory.Exists(path) ? null : $"{parameter.Label}：目录不存在。";
                    };
                    break;
                }
            case "column":
                {
                    // 列名来自当前数据表；载入数据表之前候选为空，用提示文字占位。
                    var host = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 360 };
                    var hint = new TextBlock
                    {
                        Text = "载入数据表后可选",
                        FontSize = 12,
                        Foreground = MutedBrush,
                        Margin = new Thickness(0, 0, 0, 4)
                    };
                    var combo = new ComboBox { MinWidth = 160, MaxWidth = 360, FontSize = 13 };
                    host.Children.Add(hint);
                    host.Children.Add(combo);
                    var desired = ReadString(saved, parameter.Default);

                    void ApplyColumns(IReadOnlyList<string> available)
                    {
                        var keep = combo.SelectedItem as string ?? desired;
                        combo.ItemsSource = available;
                        if (available.Count == 0)
                        {
                            combo.SelectedItem = null;
                            hint.Text = "载入数据表后可选";
                            hint.Visibility = Visibility.Visible;
                            return;
                        }
                        if (!string.IsNullOrWhiteSpace(keep) && available.Contains(keep))
                        {
                            // 保存的列仍在当前表里，保持用户上次的选择。
                            combo.SelectedItem = keep;
                            hint.Text = "";
                            hint.Visibility = Visibility.Collapsed;
                            return;
                        }
                        // 换了数据文件，上次选的列已不存在，回到第一列并说明原因。
                        combo.SelectedIndex = 0;
                        hint.Text = string.IsNullOrWhiteSpace(keep)
                            ? ""
                            : $"原选列「{keep}」不在当前数据表中，已改选第一列。";
                        hint.Visibility = hint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                    }

                    ApplyColumns(columns ?? Array.Empty<string>());
                    editor = host;
                    getter = () => combo.SelectedItem is string selected && selected.Length > 0
                        ? JsonValue.Create(selected)
                        : null;
                    validator = () =>
                    {
                        if (combo.SelectedItem is string selected && selected.Length > 0) return null;
                        return parameter.Required ? $"{parameter.Label}：请选择一个列。" : null;
                    };
                    editorHost.Children.Add(editor);
                    container.Children.Add(editorHost);
                    return new ParameterField
                    {
                        Definition = parameter,
                        Editor = container,
                        GetValue = getter,
                        Validate = validator,
                        ApplyColumns = ApplyColumns
                    };
                }
            case "multicolumn":
                {
                    var host = new StackPanel { MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Left };
                    var hint = new TextBlock
                    {
                        Text = "载入数据表后可选",
                        FontSize = 12,
                        Foreground = MutedBrush,
                        Margin = new Thickness(0, 0, 0, 4)
                    };
                    var list = new WrapPanel { Margin = new Thickness(0, 2, 0, 2) };
                    var scroller = new ScrollViewer
                    {
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        MaxHeight = 150,
                        Content = list
                    };
                    var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
                    var selectAll = new Button { Content = "全选", Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
                    var selectNone = new Button
                    {
                        Content = "全不选",
                        Padding = new Thickness(10, 3, 10, 3),
                        FontSize = 12,
                        Margin = new Thickness(6, 0, 0, 0)
                    };
                    tools.Children.Add(selectAll);
                    tools.Children.Add(selectNone);
                    host.Children.Add(hint);
                    host.Children.Add(scroller);
                    host.Children.Add(tools);
                    var desired = new HashSet<string>(ReadStringList(saved, parameter.Default), StringComparer.Ordinal);

                    List<string> Current()
                    {
                        return list.Children.OfType<CheckBox>()
                            .Where(x => x.IsChecked == true)
                            .Select(x => x.Content?.ToString() ?? "")
                            .Where(x => x.Length > 0)
                            .ToList();
                    }

                    void ApplyColumns(IReadOnlyList<string> available)
                    {
                        var keep = new HashSet<string>(Current().Concat(desired), StringComparer.Ordinal);
                        list.Children.Clear();
                        foreach (var name in available)
                        {
                            list.Children.Add(new CheckBox
                            {
                                Content = name,
                                IsChecked = keep.Contains(name),
                                FontSize = 12,
                                Foreground = TextBrush,
                                Margin = new Thickness(0, 3, 14, 3)
                            });
                        }
                        selectAll.IsEnabled = available.Count > 0;
                        selectNone.IsEnabled = available.Count > 0;
                        hint.Text = available.Count == 0 ? "载入数据表后可选" : $"已选 {Current().Count} / {available.Count} 列";
                        list.IsEnabled = available.Count > 0;
                    }

                    selectAll.Click += (_, _) =>
                    {
                        foreach (var check in list.Children.OfType<CheckBox>()) check.IsChecked = true;
                        hint.Text = $"已选 {Current().Count} / {list.Children.Count} 列";
                    };
                    selectNone.Click += (_, _) =>
                    {
                        foreach (var check in list.Children.OfType<CheckBox>()) check.IsChecked = false;
                        hint.Text = $"已选 0 / {list.Children.Count} 列";
                    };

                    ApplyColumns(columns ?? Array.Empty<string>());
                    editor = host;
                    getter = () =>
                    {
                        var array = new JsonArray();
                        foreach (var name in Current()) array.Add(name);
                        return array;
                    };
                    validator = () =>
                    {
                        if (Current().Count > 0) return null;
                        return parameter.Required ? $"{parameter.Label}：至少选择一列。" : null;
                    };
                    editorHost.Children.Add(editor);
                    container.Children.Add(editorHost);
                    return new ParameterField
                    {
                        Definition = parameter,
                        Editor = container,
                        GetValue = getter,
                        Validate = validator,
                        ApplyColumns = ApplyColumns
                    };
                }
            default:
                {
                    var box = MakeTextBox(saved, parameter.Default);
                    editor = box;
                    getter = () =>
                    {
                        var text = box.Text.Trim();
                        if (text.Length == 0 && !parameter.Required) return null;
                        return JsonValue.Create(text);
                    };
                    validator = () =>
                    {
                        var text = box.Text.Trim();
                        if (text.Length == 0 && parameter.Required) return $"{parameter.Label}：不能为空。";
                        return null;
                    };
                    break;
                }
        }

        editorHost.Children.Add(editor);
        container.Children.Add(editorHost);

        return new ParameterField
        {
            Definition = parameter,
            Editor = container,
            GetValue = getter,
            Validate = validator
        };
    }

    private static TextBox MakeTextBox(JsonNode? saved, JsonNode? fallback)
    {
        var node = saved ?? fallback;
        var text = node switch
        {
            null => "",
            JsonValue value when value.TryGetValue<string>(out var s) => s,
            JsonValue value when value.TryGetValue<double>(out var d) => d.ToString("0.######", CultureInfo.InvariantCulture),
            JsonValue value when value.TryGetValue<long>(out var l) => l.ToString(CultureInfo.InvariantCulture),
            JsonValue value when value.TryGetValue<int>(out var i) => i.ToString(CultureInfo.InvariantCulture),
            _ => node.ToJsonString()
        };
        return new TextBox
        {
            Text = text,
            MinWidth = 100,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 13,
            Padding = new Thickness(8, 5, 8, 5)
        };
    }

    private static bool ReadBool(JsonNode? saved, JsonNode? fallback, bool defaultValue)
    {
        var node = saved ?? fallback;
        try { return node?.GetValue<bool>() ?? defaultValue; }
        catch { return defaultValue; }
    }

    private static string? ReadString(JsonNode? saved, JsonNode? fallback)
    {
        var node = saved ?? fallback;
        try { return node?.GetValue<string>(); }
        catch { return node?.ToJsonString(); }
    }

    /// <summary>multicolumn 用：默认值/历史值可能是字符串数组，也可能是逗号分隔的字符串。</summary>
    private static List<string> ReadStringList(JsonNode? saved, JsonNode? fallback)
    {
        var node = saved ?? fallback;
        if (node is JsonArray array)
        {
            return array
                .Select(item =>
                {
                    try { return item?.GetValue<string>() ?? ""; }
                    catch { return item?.ToJsonString() ?? ""; }
                })
                .Where(x => x.Length > 0)
                .ToList();
        }
        var text = ReadString(saved, fallback);
        if (string.IsNullOrWhiteSpace(text)) return new List<string>();
        return text.Split(new[] { ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    private static JsonNode? ParseIntegerNode(string text, PluginParameter parameter)
    {
        if (!long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return null;
        return JsonValue.Create(value);
    }

    private static JsonNode? ParseNumberNode(string text, PluginParameter parameter)
    {
        if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return null;
        return JsonValue.Create(value);
    }

    private static string? ValidateNumberText(string text, PluginParameter parameter, bool integer)
    {
        text = text.Trim();
        if (text.Length == 0) return $"{parameter.Label}：不能为空。";
        bool ok;
        double value;
        if (integer)
        {
            ok = long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue);
            value = ok ? longValue : 0;
        }
        else
        {
            ok = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }
        if (!ok) return $"{parameter.Label}：请输入有效的{(integer ? "整数" : "数值")}。";
        if (parameter.Min is not null && value < parameter.Min) return $"{parameter.Label}：不能小于 {parameter.Min}。";
        if (parameter.Max is not null && value > parameter.Max) return $"{parameter.Label}：不能大于 {parameter.Max}。";
        return null;
    }
}
