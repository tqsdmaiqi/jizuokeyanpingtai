using System.Data;
using System.Windows;
using System.Windows.Media;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Controls.Visualization;

/// <summary>
/// builtin.residual：残差诊断图。
///
/// X 可以给“预测值”或“实测值”，Y 由模板自己算成残差 = 实测 − 预测，
/// 因此插件只需提供 observed / predicted 两列，不用自己再算一遍残差。
/// 零线用虚线：残差围绕零线均匀散开说明无明显系统性偏差；
/// 出现漏斗形或弯曲说明存在异方差或非线性未建模。
/// </summary>
public sealed class ResidualPlot : PlotBase
{
    private readonly DataTable _table;
    private readonly int _xIndex, _observedIndex, _predictedIndex;
    private readonly List<(double X, double Residual)> _points = [];

    /// <param name="observedIndex">实测值列序号。</param>
    /// <param name="predictedIndex">预测值列序号。</param>
    public ResidualPlot(DataTable table, int xIndex, int observedIndex, int predictedIndex)
    {
        _table = table; _xIndex = xIndex; _observedIndex = observedIndex; _predictedIndex = predictedIndex;
        XLabel = table.Columns[xIndex].ColumnName;
        YLabel = "残差（实测 − 预测）";
        foreach (DataRow row in table.Rows)
        {
            var observed = VisualizationRenderContext.Number(row, observedIndex);
            var predicted = VisualizationRenderContext.Number(row, predictedIndex);
            if (!observed.HasValue || !predicted.HasValue) continue;
            var x = VisualizationRenderContext.Number(row, xIndex);
            if (!x.HasValue) continue;
            _points.Add((x.Value, observed.Value - predicted.Value));
        }
    }

    public override bool HasData => _points.Count > 0;

    protected override PlotBounds? GetBounds()
    {
        if (_points.Count == 0) return null;
        var ymin = Math.Min(0, _points.Min(p => p.Residual));
        var ymax = Math.Max(0, _points.Max(p => p.Residual));
        if (ymin == ymax) { ymin -= 1; ymax += 1; }
        return new PlotBounds(_points.Min(p => p.X), _points.Max(p => p.X), ymin, ymax).Expand(0.04);
    }

    protected override void DrawSeries(DrawingContext dc, Func<double, double, Point> map, Rect plot, PlotTheme theme)
    {
        var b = Bounds;
        theme.Dashed(map(b.MinX, 0), map(b.MaxX, 0), Brushes.Gray);
        var mean = _points.Average(p => p.Residual);
        foreach (var point in _points) theme.Dot(map(point.X, point.Residual), Brushes.MediumPurple);
        var meanLine = map(b.MinX, mean);
        var meanLine2 = map(b.MaxX, mean);
        theme.Polyline([meanLine, meanLine2], Brushes.SeaGreen, 1.2);
        theme.Text($"残差均值 {mean:G4}（绿线）；虚线为 0", plot.X + 8, plot.Y + 8, Brushes.SeaGreen, 10.5);
    }

    protected override PlotBase CloneCore() => new ResidualPlot(_table, _xIndex, _observedIndex, _predictedIndex)
    {
        Title = Title,
        Note = Note,
        Background = Brushes.White
    };
}
