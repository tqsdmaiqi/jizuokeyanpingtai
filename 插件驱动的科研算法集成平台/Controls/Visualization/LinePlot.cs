using System.Data;
using System.Windows;
using System.Windows.Media;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Controls.Visualization;

/// <summary>
/// builtin.line：按 X 升序连线的趋势图。
///
/// 与 NumericResultPlot 的区别：这里 X 是真实数据列（如埋深、时间、序号列），
/// 不是“文件记录序号”，因此必须先按 X 排序再连线，否则折线会来回穿插。
/// </summary>
public sealed class LinePlot : PlotBase
{
    private readonly DataTable _table;
    private readonly int _xIndex, _yIndex;
    private readonly List<(double X, double Y)> _points = [];

    public LinePlot(DataTable table, int xIndex, int yIndex)
    {
        _table = table; _xIndex = xIndex; _yIndex = yIndex;
        XLabel = table.Columns[xIndex].ColumnName;
        YLabel = table.Columns[yIndex].ColumnName;
        foreach (DataRow row in table.Rows)
        {
            var x = VisualizationRenderContext.Number(row, xIndex);
            var y = VisualizationRenderContext.Number(row, yIndex);
            if (x.HasValue && y.HasValue) _points.Add((x.Value, y.Value));
        }
        // 必须按 X 排序：X 是真实数据列，文件里的记录顺序不一定单调。
        _points.Sort((a, b) => a.X.CompareTo(b.X));
    }

    public override bool HasData => _points.Count > 0;

    protected override PlotBounds? GetBounds()
    {
        if (_points.Count == 0) return null;
        return new PlotBounds(
            _points.Min(p => p.X), _points.Max(p => p.X),
            _points.Min(p => p.Y), _points.Max(p => p.Y)).Expand();
    }

    protected override void DrawSeries(DrawingContext dc, Func<double, double, Point> map, Rect plot, PlotTheme theme)
    {
        theme.Polyline(_points.Select(p => map(p.X, p.Y)).ToList(), Brushes.RoyalBlue, 1.6);
        if (_points.Count <= 400)
            foreach (var point in _points) theme.Dot(map(point.X, point.Y), Brushes.RoyalBlue, 2);
    }

    protected override PlotBase CloneCore() => new LinePlot(_table, _xIndex, _yIndex)
    {
        Title = Title,
        Note = Note,
        Background = Brushes.White
    };
}
