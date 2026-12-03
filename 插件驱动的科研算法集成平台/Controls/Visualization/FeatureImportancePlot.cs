using System.Data;
using System.Windows;
using System.Windows.Media;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Controls.Visualization;

/// <summary>
/// builtin.feature-importance：特征重要性横向条形图（按重要性降序）。
///
/// 为什么单独做一个模板而不复用 builtin.bar：
/// 重要性天然带“排序 + 占比”语义，横排降序能让读者一眼看出主导变量；
/// 同时把占比百分比写在条末，避免读者自己去和总值相除。
/// </summary>
public sealed class FeatureImportancePlot : PlotBase
{
    private readonly DataTable _table;
    private readonly int _labelIndex, _valueIndex;
    private readonly List<(string Label, double Value)> _items = [];

    public FeatureImportancePlot(DataTable table, int labelIndex, int valueIndex, int top)
    {
        _table = table; _labelIndex = labelIndex; _valueIndex = valueIndex;
        XLabel = table.Columns[valueIndex].ColumnName;
        foreach (DataRow row in table.Rows)
        {
            var value = VisualizationRenderContext.Number(row, valueIndex);
            if (!value.HasValue) continue;
            _items.Add((row[labelIndex]?.ToString() ?? "", value.Value));
        }
        // 降序 + 截断：只保留前 top 个，其余合并成“其他”，避免长尾压扁主体。
        _items.Sort((a, b) => b.Value.CompareTo(a.Value));
        if (top > 0 && _items.Count > top) _items = _items.Take(top).ToList();
        YLabel = $"前 {_items.Count} 个特征";
    }

    public override bool HasData => _items.Count > 0;

    protected override bool ShowNumericTicks => false;

    protected override PlotBounds? GetBounds()
    {
        if (_items.Count == 0) return null;
        var max = _items.Max(i => Math.Abs(i.Value));
        if (max <= 0) max = 1;
        return new PlotBounds(0, max * 1.12, -0.5, _items.Count - 0.5);
    }

    protected override void DrawSeries(DrawingContext dc, Func<double, double, Point> map, Rect plot, PlotTheme theme)
    {
        var total = _items.Sum(i => Math.Abs(i.Value));
        var slot = plot.Height / _items.Count;
        var barHeight = Math.Max(3, slot * 0.7);
        for (var i = 0; i < _items.Count; i++)
        {
            var (label, value) = _items[i];
            var centerY = plot.Y + slot * (i + 0.5);
            var start = map(0, 0).X;
            var end = map(Math.Abs(value), 0).X;
            // 用冷色渐变区分主次：越靠前越深。
            var strength = 1.0 - (double)i / Math.Max(1, _items.Count);
            var brush = new SolidColorBrush(Color.FromRgb(
                (byte)(70 + 90 * strength), (byte)(120 + 60 * strength), (byte)(190 + 40 * strength)));
            brush.Freeze();
            theme.Bar(new Rect(start, centerY - barHeight / 2, Math.Max(1, end - start), barHeight), brush);
            theme.Text(label, Math.Max(2, plot.X - 70), centerY - 7, Brushes.DimGray, 10.5);
            var share = total > 0 ? Math.Abs(value) / total : 0;
            theme.Text($"{value:G4}（{share:P1}）", end + 4, centerY - 7, Brushes.SlateGray, 10);
        }
    }

    protected override PlotBase CloneCore() => new FeatureImportancePlot(_table, _labelIndex, _valueIndex, _items.Count)
    {
        Title = Title,
        Note = Note,
        Background = Brushes.White
    };
}
