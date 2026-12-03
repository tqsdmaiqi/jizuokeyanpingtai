using System.Data;
using System.Windows;
using System.Windows.Media;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Controls.Visualization;

/// <summary>
/// builtin.bar：类目—数值对比柱状图。
///
/// 两处关键取舍：
/// - 类目超过 12 个时自动转成横向条形，否则标签会互相压叠；
/// - 数值正负决定柱体从基线向上还是向下长，不做取绝对值处理，
///   避免把负相关/负误差画成正的。
/// </summary>
public sealed class BarPlot : PlotBase
{
    private readonly DataTable _table;
    private readonly int _labelIndex, _valueIndex;
    private readonly List<(string Label, double Value)> _items = [];

    public BarPlot(DataTable table, int labelIndex, int valueIndex)
    {
        _table = table; _labelIndex = labelIndex; _valueIndex = valueIndex;
        XLabel = table.Columns[labelIndex].ColumnName;
        YLabel = table.Columns[valueIndex].ColumnName;
        foreach (DataRow row in table.Rows)
        {
            var value = VisualizationRenderContext.Number(row, valueIndex);
            if (!value.HasValue) continue;
            _items.Add((row[labelIndex]?.ToString() ?? "", value.Value));
        }
    }

    public override bool HasData => _items.Count > 0;

    /// <summary>类目轴自己画标签，不画数值刻度。</summary>
    protected override bool ShowNumericTicks => false;

    private bool Horizontal => _items.Count > 12;

    protected override PlotBounds? GetBounds()
    {
        if (_items.Count == 0) return null;
        var min = Math.Min(0, _items.Min(i => i.Value));
        var max = Math.Max(0, _items.Max(i => i.Value));
        if (min == max) { min -= 1; max += 1; }
        // 类目用序号当 X（或横向时用 Y），范围留半个槽位。
        return new PlotBounds(-0.5, _items.Count - 0.5, min, max);
    }

    protected override void DrawSeries(DrawingContext dc, Func<double, double, Point> map, Rect plot, PlotTheme theme)
    {
        var b = Bounds;
        var zero = map(b.MinX, 0).Y;
        if (zero < plot.Y) zero = plot.Y;
        if (zero > plot.Y + plot.Height) zero = plot.Y + plot.Height;

        if (Horizontal)
        {
            var slot = plot.Height / _items.Count;
            var barHeight = Math.Max(2, slot * 0.72);
            for (var i = 0; i < _items.Count; i++)
            {
                var (label, value) = _items[i];
                var centerY = plot.Y + slot * (i + 0.5);
                var endX = map(value, 0).X;
                var startX = map(0, 0).X;
                theme.Bar(new Rect(Math.Min(startX, endX), centerY - barHeight / 2, Math.Abs(endX - startX), barHeight),
                    value >= 0 ? Brushes.SteelBlue : Brushes.IndianRed);
                theme.Text(label, Math.Max(2, plot.X - 66), centerY - 7, Brushes.DimGray, 10);
            }
        }
        else
        {
            var slot = plot.Width / _items.Count;
            var barWidth = Math.Max(2, slot * 0.66);
            for (var i = 0; i < _items.Count; i++)
            {
                var (label, value) = _items[i];
                var centerX = plot.X + slot * (i + 0.5);
                var endY = map(0, value).Y;
                theme.Bar(new Rect(centerX - barWidth / 2, Math.Min(zero, endY), barWidth, Math.Abs(endY - zero)),
                    value >= 0 ? Brushes.SteelBlue : Brushes.IndianRed);
                theme.Text(Shorten(label), centerX - 14, plot.Y + plot.Height + 24, Brushes.DimGray, 10);
                if (_items.Count <= 12) theme.Text(value.ToString("G4"), centerX - 14, Math.Min(zero, endY) - 16, Brushes.SlateGray, 10);
            }
        }
    }

    private static string Shorten(string text) => text.Length <= 8 ? text : text[..7] + "…";

    protected override PlotBase CloneCore() => new BarPlot(_table, _labelIndex, _valueIndex)
    {
        Title = Title,
        Note = Note,
        Background = Brushes.White
    };
}
