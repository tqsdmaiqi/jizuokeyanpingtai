using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace 插件驱动的科研算法集成平台.Controls.Visualization;

/// <summary>
/// 所有内置绘图模板的公共底座。
///
/// 为什么自己画：本项目没有引入任何图表库（唯一依赖是 MaterialDesignThemes），
/// 沿用 NumericResultPlot / SpatialPlot 的做法，用 DrawingContext 直接绘制，
/// 好处是零额外依赖、导出 PNG 稳定、缩放平移可以自己控制。
///
/// 子类只需给出数据范围与「怎么画」，坐标轴、网格、刻度、标题、
/// 缩放平移、导出用的克隆都由这里统一处理，保证 7 个模板的视觉口径一致。
/// </summary>
public abstract class PlotBase : FrameworkElement
{
    /// <summary>绘制的边距：左留刻度、上留标题、下留轴名。</summary>
    protected const double PadLeft = 74, PadTop = 46, PadRight = 24, PadBottom = 58;

    private double _zoom = 1;
    private Vector _pan;
    private Point? _drag;

    protected PlotBase()
    {
        Height = 360;
        MinWidth = 300;
        ClipToBounds = true;
        Focusable = true;
        Background = Brushes.White;
        MouseWheel += OnWheel;
        MouseLeftButtonDown += (_, e) => { _drag = e.GetPosition(this); CaptureMouse(); e.Handled = true; };
        MouseLeftButtonUp += (_, _) => { _drag = null; ReleaseMouseCapture(); };
        LostMouseCapture += (_, _) => _drag = null;
        MouseMove += (_, e) =>
        {
            var at = e.GetPosition(this);
            if (_drag is Point previous) { _pan += at - previous; _drag = at; InvalidateVisual(); }
        };
    }

    /// <summary>图件标题（画在图内左上角，导出 PNG 自带标题）。</summary>
    public string Title { get; set; } = "";

    /// <summary>横轴名。</summary>
    public string XLabel { get; set; } = "";

    /// <summary>纵轴名。</summary>
    public string YLabel { get; set; } = "";

    /// <summary>图下方的一行说明（数据来源、口径提示）。</summary>
    public string Note { get; set; } = "";

    /// <summary>底图颜色；导出时用白色。</summary>
    public Brush Background { get; set; }

    /// <summary>是否有可绘制的有限数值。</summary>
    public abstract bool HasData { get; }

    /// <summary>当前一帧使用的数据范围，供 DrawSeries 内对齐基线等使用。</summary>
    protected PlotBounds Bounds { get; private set; }

    /// <summary>数据范围；返回 null 表示无法确定（此时画“无数据”提示）。</summary>
    protected abstract PlotBounds? GetBounds();

    /// <summary>
    /// 是否由基类绘制数值刻度与网格。
    /// 类目轴（柱状图、特征重要性）设为 false，自己在 DrawSeries 里画类目标签，
    /// 这样仍能复用边框、缩放平移与导出逻辑。
    /// </summary>
    protected virtual bool ShowNumericTicks => true;

    /// <summary>真正画数据。map 把数据坐标映射到控件坐标，plot 是可绘图区。</summary>
    protected abstract void DrawSeries(DrawingContext dc, Func<double, double, Point> map, Rect plot, PlotTheme theme);

    /// <summary>导出用的深拷贝（不带缩放平移）。</summary>
    protected abstract PlotBase CloneCore();

    /// <summary>克隆一份用于 RenderTargetBitmap 导出。</summary>
    public PlotBase CreateExportCopy() => CloneCore();

    /// <summary>恢复默认缩放与平移。</summary>
    public void ResetView() { _zoom = 1; _pan = default; InvalidateVisual(); }

    /// <summary>放大一级。</summary>
    public void ZoomIn() { _zoom = Math.Clamp(_zoom * 1.25, 0.2, 200); InvalidateVisual(); }

    /// <summary>缩小一级。</summary>
    public void ZoomOut() { _zoom = Math.Clamp(_zoom / 1.25, 0.2, 200); InvalidateVisual(); }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        var at = e.GetPosition(this);
        var factor = e.Delta > 0 ? 1.2 : 1 / 1.2;
        var next = Math.Clamp(_zoom * factor, 0.2, 200);
        factor = next / _zoom;
        _pan = (at - new Point(ActualWidth / 2, ActualHeight / 2)) * (1 - factor) + _pan * factor;
        _zoom = next;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(Background, null, new Rect(RenderSize));

        void Text(string text, double x, double y, Brush? brush = null, double size = 11, FontWeight? weight = null)
        {
            var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
                size, brush ?? Brushes.SlateGray, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(formatted, new Point(x, y));
        }

        if (!string.IsNullOrWhiteSpace(Title)) Text(Title, 12, 12, Brushes.RoyalBlue, 12.5, FontWeights.SemiBold);
        if (_zoom != 1) Text($"缩放 {_zoom:0.##}×", Math.Max(12, ActualWidth - 84), 12, Brushes.LightSlateGray);

        var bounds = GetBounds();
        if (!HasData || bounds is null)
        {
            Text("没有可绘制的有限数值。", 12, PadTop);
            Text("请检查 results 里声明的图件数据文件与 mapping 列名是否匹配。", 12, PadTop + 20, Brushes.LightSlateGray);
            return;
        }

        var plot = new Rect(PadLeft, PadTop,
            Math.Max(1, ActualWidth - PadLeft - PadRight),
            Math.Max(1, ActualHeight - PadTop - PadBottom));
        if (plot.Width < 10 || plot.Height < 10) return;

        var b = bounds.Value;
        Bounds = b;
        Point Map(double x, double y)
        {
            var nx = b.MaxX - b.MinX == 0 ? 0.5 : (x - b.MinX) / (b.MaxX - b.MinX);
            var ny = b.MaxY - b.MinY == 0 ? 0.5 : (y - b.MinY) / (b.MaxY - b.MinY);
            var px = plot.X + nx * plot.Width;
            var py = plot.Y + plot.Height - ny * plot.Height;
            // 以绘图区中心为锚点做缩放平移，坐标轴刻度由调用方按同一 map 绘制。
            var center = new Point(plot.X + plot.Width / 2, plot.Y + plot.Height / 2);
            return new Point(center.X + (px - center.X) * _zoom + _pan.X,
                center.Y + (py - center.Y) * _zoom + _pan.Y);
        }

        var theme = new PlotTheme(this, dc, Text, plot, Map, b);

        // 网格与刻度：5 等分，数值按有效位数打印，避免 0.30000000000000004。
        for (var i = 0; i <= 4; i++)
        {
            var y = b.MinY + (b.MaxY - b.MinY) * i / 4;
            var left = Map(b.MinX, y);
            var right = Map(b.MaxX, y);
            if (ShowNumericTicks)
            {
                dc.DrawLine(new Pen(Brushes.AliceBlue, 1), left, right);
                Text(Format(y), 6, left.Y - 7);

                var x = b.MinX + (b.MaxX - b.MinX) * i / 4;
                var tick = Map(x, b.MinY);
                dc.DrawLine(new Pen(Brushes.AliceBlue, 1), tick, Map(x, b.MaxY));
                Text(Format(x), tick.X - 14, plot.Y + plot.Height + 8);
            }
        }

        dc.DrawLine(new Pen(Brushes.SlateGray, 1), Map(b.MinX, b.MinY), Map(b.MaxX, b.MinY));
        dc.DrawLine(new Pen(Brushes.SlateGray, 1), Map(b.MinX, b.MinY), Map(b.MinX, b.MaxY));

        dc.PushClip(new RectangleGeometry(plot));
        DrawSeries(dc, Map, plot, theme);
        dc.Pop();

        if (!string.IsNullOrWhiteSpace(XLabel)) Text(XLabel, plot.X + plot.Width / 2 - 40, ActualHeight - 26, Brushes.DimGray, 11.5);
        if (!string.IsNullOrWhiteSpace(YLabel))
        {
            var formatted = new FormattedText(YLabel, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei UI"), 11.5, Brushes.DimGray, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.PushTransform(new RotateTransform(-90, 14, plot.Y + plot.Height / 2));
            dc.DrawText(formatted, new Point(14 - formatted.Width / 2, plot.Y + plot.Height / 2));
            dc.Pop();
        }
        if (!string.IsNullOrWhiteSpace(Note)) Text(Note, 12, ActualHeight - 20, Brushes.LightSlateGray, 10.5);
    }

    private static string Format(double value)
    {
        var magnitude = Math.Abs(value);
        if (magnitude == 0) return "0";
        if (magnitude >= 1e6 || magnitude < 1e-3) return value.ToString("0.###E+0", CultureInfo.InvariantCulture);
        return value.ToString("G4", CultureInfo.InvariantCulture);
    }
}

/// <summary>数据范围（数据坐标系）。</summary>
public readonly record struct PlotBounds(double MinX, double MaxX, double MinY, double MaxY)
{
    /// <summary>按比例外扩，避免点贴在边框上。</summary>
    public PlotBounds Expand(double ratio = 0.06)
    {
        // 位置属性是 init-only，只能在构造函数里赋值，这里先用局部变量算好再重建。
        var minX = MinX;
        var maxX = MaxX;
        var minY = MinY;
        var maxY = MaxY;
        var dx = maxX - minX;
        var dy = maxY - minY;
        if (dx <= 0) { minX -= 0.5; maxX += 0.5; dx = 1; }
        if (dy <= 0) { minY -= 0.5; maxY += 0.5; dy = 1; }
        return new PlotBounds(minX - dx * ratio, maxX + dx * ratio, minY - dy * ratio, maxY + dy * ratio);
    }
}

/// <summary>绘制期共享的样式与小工具，避免各模板各画一套。</summary>
public sealed class PlotTheme(
    PlotBase owner,
    DrawingContext dc,
    Action<string, double, double, Brush?, double, FontWeight?> text,
    Rect plot,
    Func<double, double, Point> map,
    PlotBounds bounds)
{
    public PlotBase Owner { get; } = owner;
    public DrawingContext Dc { get; } = dc;
    public Rect Plot { get; } = plot;
    public Func<double, double, Point> Map { get; } = map;
    public PlotBounds Bounds { get; } = bounds;

    public void Text(string content, double x, double y, Brush? brush = null, double size = 11, FontWeight? weight = null)
        => text(content, x, y, brush, size, weight);

    /// <summary>点：统一半径 2.6，和 NumericResultPlot 的视觉重量一致。</summary>
    public void Dot(Point at, Brush brush, double radius = 2.6) => Dc.DrawEllipse(brush, null, at, radius, radius);

    /// <summary>折线：StreamGeometry 一次性成形，冻结后重绘更快。</summary>
    public void Polyline(IReadOnlyList<Point> points, Brush brush, double thickness = 1.4)
    {
        if (points.Count < 2) return;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(points[0], false, false);
            for (var i = 1; i < points.Count; i++) ctx.LineTo(points[i], true, false);
        }
        geometry.Freeze();
        Dc.DrawGeometry(null, new Pen(brush, thickness), geometry);
    }

    /// <summary>柱：从底轴往上长，负值向下。</summary>
    public void Bar(Rect rect, Brush brush, Pen? pen = null) => Dc.DrawRectangle(brush, pen, rect);

    /// <summary>阈值线（如残差 0 线），虚线以免被误读为数据。</summary>
    public void Dashed(Point from, Point to, Brush brush) =>
        Dc.DrawLine(new Pen(brush, 1) { DashStyle = DashStyles.Dash }, from, to);
}
