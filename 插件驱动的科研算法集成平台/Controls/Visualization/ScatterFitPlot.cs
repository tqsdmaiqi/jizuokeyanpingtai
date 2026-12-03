using System.Data;
using System.Windows;
using System.Windows.Media;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Controls.Visualization;

/// <summary>
/// builtin.scatter-fit：实测—预测散点 + 1:1 理想线（可选最小二乘趋势线）。
///
/// 用于回归类算法的拟合诊断：点贴在对角线上说明拟合好；
/// 系统性偏离对角线说明存在偏置。趋势线只做一次一元线性回归，不涉及模型本身。
/// </summary>
public sealed class ScatterFitPlot : PlotBase
{
    private readonly DataTable _table;
    private readonly int _xIndex, _yIndex;
    private readonly bool _showFit, _showIdentity;
    private readonly List<(double X, double Y)> _points = [];

    public ScatterFitPlot(DataTable table, int xIndex, int yIndex, bool showFit, bool showIdentity)
    {
        _table = table; _xIndex = xIndex; _yIndex = yIndex;
        _showFit = showFit; _showIdentity = showIdentity;
        XLabel = table.Columns[xIndex].ColumnName;
        YLabel = table.Columns[yIndex].ColumnName;
        foreach (DataRow row in table.Rows)
        {
            var x = VisualizationRenderContext.Number(row, xIndex);
            var y = VisualizationRenderContext.Number(row, yIndex);
            if (x.HasValue && y.HasValue) _points.Add((x.Value, y.Value));
        }
    }

    public override bool HasData => _points.Count > 0;

    protected override PlotBounds? GetBounds()
    {
        if (_points.Count == 0) return null;
        var min = Math.Min(_points.Min(p => p.X), _points.Min(p => p.Y));
        var max = Math.Max(_points.Max(p => p.X), _points.Max(p => p.Y));
        return new PlotBounds(min, max, min, max).Expand();
    }

    protected override void DrawSeries(DrawingContext dc, Func<double, double, Point> map, Rect plot, PlotTheme theme)
    {
        var b = Bounds;
        if (_showIdentity) theme.Dashed(map(b.MinX, b.MinX), map(b.MaxX, b.MaxX), Brushes.Gray);

        foreach (var point in _points) theme.Dot(map(point.X, point.Y), Brushes.RoyalBlue);

        if (!_showFit || _points.Count < 3) return;
        var meanX = _points.Average(p => p.X);
        var meanY = _points.Average(p => p.Y);
        var sxx = _points.Sum(p => (p.X - meanX) * (p.X - meanX));
        if (sxx <= 0) return;
        var slope = _points.Sum(p => (p.X - meanX) * (p.Y - meanY)) / sxx;
        var intercept = meanY - slope * meanX;
        theme.Polyline(
            [map(b.MinX, slope * b.MinX + intercept), map(b.MaxX, slope * b.MaxX + intercept)],
            Brushes.OrangeRed, 1.6);
        theme.Text($"拟合线 y = {slope:0.###}x {(intercept >= 0 ? "+" : "-")} {Math.Abs(intercept):0.###}",
            plot.X + 8, plot.Y + 8, Brushes.OrangeRed, 10.5);
    }

    protected override PlotBase CloneCore() => new ScatterFitPlot(_table, _xIndex, _yIndex, _showFit, _showIdentity)
    {
        Title = Title,
        Note = Note,
        Background = Brushes.White
    };
}
