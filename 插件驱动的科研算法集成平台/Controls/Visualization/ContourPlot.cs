using System.Data;
using System.Windows;
using System.Windows.Media;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Controls.Visualization;

/// <summary>
/// builtin.contour：X/Y/值 三元数据的等值线（分层设色 + 阈值线）。
///
/// 实现口径（必须在 Note 里如实告诉用户，不能冒充专业插值）：
/// 1. 先把散点分箱到 80×80 网格取平均；
/// 2. 空格用邻域均值迭代扩散若干轮补齐；
/// 3. 按分位数阈值分层设色，并在格边线性内插画阈值线。
/// 这是「分箱 + 扩散平滑」的近似，不是三角剖分、不是克里金、不是反距离权重，
/// 因此它只适合看趋势形态，不能用于储量计算或等值线成图交付。
/// 数据不足（少于 6 个有效点，或 X/Y 无跨度）时直接不画，避免给出误导图形。
/// </summary>
public sealed class ContourPlot : PlotBase
{
    private const int GridSize = 80;

    private readonly DataTable _table;
    private readonly int _xIndex, _yIndex, _valueIndex, _levelCount;
    private readonly List<(double X, double Y, double Value)> _points = [];
    private double[,]? _field;

    public ContourPlot(DataTable table, int xIndex, int yIndex, int valueIndex, int levelCount)
    {
        _table = table; _xIndex = xIndex; _yIndex = yIndex; _valueIndex = valueIndex;
        _levelCount = Math.Clamp(levelCount <= 0 ? 8 : levelCount, 3, 12);
        XLabel = table.Columns[xIndex].ColumnName;
        YLabel = table.Columns[yIndex].ColumnName;
        foreach (DataRow row in table.Rows)
        {
            var x = VisualizationRenderContext.Number(row, xIndex);
            var y = VisualizationRenderContext.Number(row, yIndex);
            var value = VisualizationRenderContext.Number(row, valueIndex);
            if (x.HasValue && y.HasValue && value.HasValue) _points.Add((x.Value, y.Value, value.Value));
        }
    }

    public override bool HasData =>
        _points.Count >= 6 &&
        _points.Max(p => p.X) > _points.Min(p => p.X) &&
        _points.Max(p => p.Y) > _points.Min(p => p.Y);

    protected override PlotBounds? GetBounds()
    {
        if (_points.Count == 0) return null;
        return new PlotBounds(
            _points.Min(p => p.X), _points.Max(p => p.X),
            _points.Min(p => p.Y), _points.Max(p => p.Y)).Expand(0.03);
    }

    protected override void DrawSeries(DrawingContext dc, Func<double, double, Point> map, Rect plot, PlotTheme theme)
    {
        _field ??= BuildField();
        var field = _field;
        if (field is null)
        {
            theme.Text("点位分布过于集中，网格化后无有效单元，已跳过等值线绘制。", plot.X + 8, plot.Y + 8, Brushes.IndianRed, 11);
            return;
        }

        var values = new List<double>();
        for (var i = 0; i < GridSize; i++)
            for (var j = 0; j < GridSize; j++)
                if (!double.IsNaN(field[i, j])) values.Add(field[i, j]);
        if (values.Count == 0) return;
        values.Sort();
        var minValue = values[0];
        var maxValue = values[^1];
        if (maxValue <= minValue) maxValue = minValue + 1;

        // 阈值：按分位数取，避免极值把等值线挤成一条。
        var thresholds = new double[_levelCount];
        for (var i = 0; i < _levelCount; i++)
            thresholds[i] = values[(int)Math.Round((values.Count - 1) * (i + 1.0) / (_levelCount + 1))];

        var b = Bounds;
        var cellW = (b.MaxX - b.MinX) / GridSize;
        var cellH = (b.MaxY - b.MinY) / GridSize;

        // 第一层：分层设色（每格一色）。
        for (var i = 0; i < GridSize; i++)
        {
            for (var j = 0; j < GridSize; j++)
            {
                var value = field[i, j];
                if (double.IsNaN(value)) continue;
                var t = (value - minValue) / (maxValue - minValue);
                var topLeft = map(b.MinX + i * cellW, b.MinY + (j + 1) * cellH);
                var bottomRight = map(b.MinX + (i + 1) * cellW, b.MinY + j * cellH);
                var rect = new Rect(topLeft, bottomRight);
                theme.Bar(rect, RampBrush(t));
            }
        }

        // 第二层：阈值线（格边线性内插，比直接画格框更接近真实等值线形态）。
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(150, 40, 45, 60)), 0.7);
        pen.Freeze();
        foreach (var threshold in thresholds)
        {
            for (var i = 0; i < GridSize; i++)
            {
                for (var j = 0; j < GridSize; j++)
                {
                    var v = field[i, j];
                    if (double.IsNaN(v)) continue;
                    var x0 = b.MinX + (i + 0.5) * cellW;
                    var y0 = b.MinY + (j + 0.5) * cellH;
                    DrawCrossing(dc, pen, map, threshold, v, x0, y0, cellW, cellH,
                        i + 1 < GridSize ? field[i + 1, j] : double.NaN,
                        j + 1 < GridSize ? field[i, j + 1] : double.NaN);
                }
            }
        }

        theme.Text($"值域 {minValue:G4} → {maxValue:G4}，{_levelCount} 级", plot.X + 8, plot.Y + 8, Brushes.DimGray, 10.5);
        // 简易色标：左下角横条。
        var barTop = plot.Y + plot.Height - 16;
        for (var i = 0; i < 40; i++)
            theme.Bar(new Rect(plot.X + 8 + i * 3, barTop, 3, 8), RampBrush(i / 39.0));
    }

    /// <summary>相邻两格跨越阈值时，在格边上内插出一小段阈值线。</summary>
    private static void DrawCrossing(DrawingContext dc, Pen pen, Func<double, double, Point> map, double threshold,
        double v, double x0, double y0, double cellW, double cellH, double rightValue, double topValue)
    {
        if (!double.IsNaN(rightValue) && (v - threshold) * (rightValue - threshold) < 0)
        {
            var ratio = (threshold - v) / (rightValue - v);
            var x = x0 + cellW * ratio;
            dc.DrawLine(pen, map(x, y0 - cellH / 2), map(x, y0 + cellH / 2));
        }
        if (!double.IsNaN(topValue) && (v - threshold) * (topValue - threshold) < 0)
        {
            var ratio = (threshold - v) / (topValue - v);
            var y = y0 + cellH * ratio;
            dc.DrawLine(pen, map(x0 - cellW / 2, y), map(x0 + cellW / 2, y));
        }
    }

    /// <summary>蓝 → 青 → 绿 → 黄 → 红 的固定色带，与项目其它配色口径一致。</summary>
    private static Brush RampBrush(double t)
    {
        t = Math.Clamp(t, 0, 1);
        Color[] anchors =
        [
            Color.FromRgb(48, 78, 180),
            Color.FromRgb(52, 152, 200),
            Color.FromRgb(104, 190, 130),
            Color.FromRgb(236, 200, 90),
            Color.FromRgb(214, 88, 66)
        ];
        var scaled = t * (anchors.Length - 1);
        var index = Math.Min(anchors.Length - 2, (int)scaled);
        var local = scaled - index;
        var a = anchors[index];
        var b = anchors[index + 1];
        var brush = new SolidColorBrush(Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * local),
            (byte)(a.G + (b.G - a.G) * local),
            (byte)(a.B + (b.B - a.B) * local)));
        brush.Freeze();
        return brush;
    }

    /// <summary>分箱取均值 + 邻域迭代扩散补齐，得到规则网格。</summary>
    private double[,]? BuildField()
    {
        var b = GetBounds();
        if (b is null) return null;

        var sums = new double[GridSize, GridSize];
        var counts = new int[GridSize, GridSize];
        var spanX = b.Value.MaxX - b.Value.MinX;
        var spanY = b.Value.MaxY - b.Value.MinY;
        foreach (var (x, y, value) in _points)
        {
            var i = Math.Clamp((int)((x - b.Value.MinX) / spanX * GridSize), 0, GridSize - 1);
            var j = Math.Clamp((int)((y - b.Value.MinY) / spanY * GridSize), 0, GridSize - 1);
            sums[i, j] += value;
            counts[i, j]++;
        }

        var field = new double[GridSize, GridSize];
        for (var i = 0; i < GridSize; i++)
            for (var j = 0; j < GridSize; j++)
                field[i, j] = counts[i, j] > 0 ? sums[i, j] / counts[i, j] : double.NaN;

        // 扩散 8 轮：每一轮把空格填成已知邻格的均值，让画面连续。
        for (var pass = 0; pass < 8; pass++)
        {
            var changed = false;
            var next = (double[,])field.Clone();
            for (var i = 0; i < GridSize; i++)
            {
                for (var j = 0; j < GridSize; j++)
                {
                    if (!double.IsNaN(field[i, j])) continue;
                    double sum = 0;
                    var n = 0;
                    for (var di = -1; di <= 1; di++)
                    {
                        for (var dj = -1; dj <= 1; dj++)
                        {
                            var ni = i + di; var nj = j + dj;
                            if (ni < 0 || nj < 0 || ni >= GridSize || nj >= GridSize) continue;
                            if (double.IsNaN(field[ni, nj])) continue;
                            sum += field[ni, nj]; n++;
                        }
                    }
                    if (n == 0) continue;
                    next[i, j] = sum / n;
                    changed = true;
                }
            }
            field = next;
            if (!changed) break;
        }

        var known = 0;
        foreach (var value in field) if (!double.IsNaN(value)) known++;
        return known == 0 ? null : field;
    }

    protected override PlotBase CloneCore() => new ContourPlot(_table, _xIndex, _yIndex, _valueIndex, _levelCount)
    {
        Title = Title,
        Note = Note,
        Background = Brushes.White
    };
}
