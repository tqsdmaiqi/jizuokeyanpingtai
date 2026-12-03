using System.Data;
using System.Windows;
using System.Windows.Media;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Controls.Visualization;

/// <summary>
/// builtin.spatial-map：XY 平面散点 / 值域着色图。
///
/// 与已有的「空间可视化」Tab 互补：
/// - 那一处是平台自动嗅探所有 CSV 里是否存在 x/y 列，属于“兜底发现”；
/// - 这里是插件通过 result.json 明确声明的图件，带标题、带映射，可导出 PNG。
/// 两处共用同一份 XY 语义（等比例坐标、不推断经纬度），不引入新的坐标假设。
/// </summary>
public sealed class SpatialMapPlot : PlotBase
{
    private readonly DataTable _table;
    private readonly int _xIndex, _yIndex, _valueIndex, _categoryIndex;
    private readonly List<(double X, double Y, double? Value, string Category)> _points = [];
    private readonly Dictionary<string, Brush> _colors = new(StringComparer.Ordinal);
    private double _min, _max;

    public SpatialMapPlot(DataTable table, int xIndex, int yIndex, int valueIndex, int categoryIndex)
    {
        _table = table; _xIndex = xIndex; _yIndex = yIndex;
        _valueIndex = valueIndex; _categoryIndex = categoryIndex;
        XLabel = table.Columns[xIndex].ColumnName;
        YLabel = table.Columns[yIndex].ColumnName;

        var labels = new List<string>();
        foreach (DataRow row in table.Rows)
        {
            var x = VisualizationRenderContext.Number(row, xIndex);
            var y = VisualizationRenderContext.Number(row, yIndex);
            if (!x.HasValue || !y.HasValue) continue;
            var value = VisualizationRenderContext.Number(row, valueIndex);
            var category = categoryIndex >= 0 ? row[categoryIndex]?.ToString() ?? "" : "";
            if (categoryIndex >= 0 && !labels.Contains(category)) labels.Add(category);
            _points.Add((x.Value, y.Value, value, category));
        }
        var values = _points.Where(p => p.Value.HasValue).Select(p => p.Value!.Value).ToList();
        _min = values.Count == 0 ? 0 : values.Min();
        _max = values.Count == 0 ? 0 : values.Max();

        // 类目配色固定种子，保证同一份数据每次运行颜色一致，便于对比历史图。
        labels.Sort(StringComparer.Ordinal);
        for (var i = 0; i < labels.Count; i++)
            _colors[labels[i]] = new SolidColorBrush(Color.FromRgb(
                (byte)((55 + i * 71) % 200), (byte)((85 + i * 113) % 190), (byte)((110 + i * 47) % 170)));
    }

    public override bool HasData => _points.Count > 0;

    protected override PlotBounds? GetBounds()
    {
        if (_points.Count == 0) return null;
        var minX = _points.Min(p => p.X); var maxX = _points.Max(p => p.X);
        var minY = _points.Min(p => p.Y); var maxY = _points.Max(p => p.Y);
        // 等比例：XY 共用一个跨度，避免坐标被拉伸成假象形态。
        var span = Math.Max(maxX - minX, maxY - minY);
        if (span <= 0) span = 1;
        var cx = (minX + maxX) / 2; var cy = (minY + maxY) / 2;
        return new PlotBounds(cx - span / 2, cx + span / 2, cy - span / 2, cy + span / 2).Expand(0.05);
    }

    protected override void DrawSeries(DrawingContext dc, Func<double, double, Point> map, Rect plot, PlotTheme theme)
    {
        foreach (var point in _points)
        {
            Brush color;
            if (_categoryIndex >= 0)
            {
                color = _colors.TryGetValue(point.Category, out var found) ? found : Brushes.Gray;
            }
            else if (_valueIndex >= 0 && point.Value.HasValue)
            {
                var t = _max == _min ? 0.5 : (point.Value.Value - _min) / (_max - _min);
                color = new SolidColorBrush(Color.FromRgb((byte)(40 + 210 * t), 70, (byte)(250 - 210 * t)));
            }
            else color = Brushes.RoyalBlue;
            theme.Dot(map(point.X, point.Y), color, 3);
        }

        var legendY = plot.Y + 8;
        if (_categoryIndex >= 0)
        {
            foreach (var pair in _colors)
            {
                dc.DrawRectangle(pair.Value, null, new Rect(plot.X + 8, legendY, 10, 10));
                theme.Text(pair.Key, plot.X + 22, legendY - 1, Brushes.DimGray, 10);
                legendY += 15;
                if (legendY > plot.Y + plot.Height - 20) break;
            }
        }
        else if (_valueIndex >= 0 && _points.Any(p => p.Value.HasValue))
        {
            theme.Text($"值域 {_min:G4} → {_max:G4}（蓝 → 红）", plot.X + 8, legendY, Brushes.DimGray, 10);
        }
    }

    protected override PlotBase CloneCore() => new SpatialMapPlot(_table, _xIndex, _yIndex, _valueIndex, _categoryIndex)
    {
        Title = Title,
        Note = Note,
        Background = Brushes.White
    };
}
