using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using 插件驱动的科研算法集成平台.Services;

namespace 插件驱动的科研算法集成平台.Controls;

public sealed class SpatialPlot : FrameworkElement
{
    private readonly SpatialDataset _data;
    private readonly Dictionary<string, Brush> _categories = new();
    private double _zoom = 1;
    private Vector _pan;
    private Point? _drag;
    private double _scale, _cx, _cy, _min, _max;
    public string Legend { get; }
    public IReadOnlyDictionary<string, Brush> CategoryColors => _categories;
    public SpatialPlot(SpatialDataset data)
    {
        _data = data; MinHeight = 320; Height = 390; ClipToBounds = true; Focusable = true;
        var values = data.Points.Where(p => p.Value.HasValue).Select(p => p.Value!.Value).ToList();
        _min = values.Count == 0 ? 0 : values.Min(); _max = values.Count == 0 ? 0 : values.Max();
        var labels = data.Points.Select(p => p.Category).Distinct().Order().ToList();
        for (var i = 0; i < labels.Count; i++)
            _categories[labels[i]] = new SolidColorBrush(Color.FromRgb((byte)(50 + i * 71 % 180), (byte)(70 + i * 113 % 160), (byte)(90 + i * 47 % 160)));
        Legend = !string.IsNullOrWhiteSpace(data.Config?.CategoryField) ? "分类图例：" + string.Join("；", labels.Select((x,i) => $"{i+1}: {x}"))
            : values.Count > 0 ? $"值域：{_min:G5}（蓝） → {_max:G5}（红）；缺失值为灰色" : "蓝色：有效 XY 坐标";
        MouseWheel += (_, e) => { var at = e.GetPosition(this); var factor = e.Delta > 0 ? 1.2 : 1 / 1.2; var next = Math.Clamp(_zoom * factor, 0.05, 100); factor = next / _zoom; _pan = (at - new Point(ActualWidth/2, ActualHeight/2)) * (1-factor) + _pan * factor; _zoom = next; InvalidateVisual(); e.Handled = true; };
        MouseLeftButtonDown += (_, e) => { _drag = e.GetPosition(this); CaptureMouse(); e.Handled = true; };
        MouseLeftButtonUp += (_, _) => { _drag = null; ReleaseMouseCapture(); };
        LostMouseCapture += (_, _) => _drag = null;
        MouseMove += (_, e) => {
            var at = e.GetPosition(this);
            if (_drag is Point previous) { PanBy(at - previous); _drag = at; return; }
            var nearest = _data.Points.Select(p => (Point:p, Distance:(Screen(p)-at).LengthSquared)).MinBy(p => p.Distance);
            ToolTip = nearest.Point is not null && nearest.Distance < 100 ? $"X: {nearest.Point.X:G9}\nY: {nearest.Point.Y:G9}\n值: {nearest.Point.Value}\n类别: {nearest.Point.Category}" : null;
        };
    }
    public void PanBy(Vector delta) { _pan += delta; InvalidateVisual(); }
    public void ResetView() { _zoom = 1; _pan = default; InvalidateVisual(); }
    private Point Screen(SpatialPoint p) => new(ActualWidth/2 + _pan.X + (p.X-_cx)*_scale*_zoom, ActualHeight/2 + _pan.Y - (p.Y-_cy)*_scale*_zoom);
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc); dc.DrawRectangle(Brushes.White, new Pen(Brushes.LightSteelBlue,1), new Rect(RenderSize));
        if (_data.Points.Count == 0) return;
        var xmin=_data.Points.Min(p=>p.X); var xmax=_data.Points.Max(p=>p.X); var ymin=_data.Points.Min(p=>p.Y); var ymax=_data.Points.Max(p=>p.Y);
        _cx=xmin/2+xmax/2; _cy=ymin/2+ymax/2;
        _scale=Math.Min(Math.Max(1,ActualWidth-48)/Math.Max(1e-12,xmax-xmin), Math.Max(1,ActualHeight-48)/Math.Max(1e-12,ymax-ymin));
        foreach(var p in _data.Points)
        {
            Brush color = Brushes.RoyalBlue;
            if (!string.IsNullOrWhiteSpace(_data.Config?.CategoryField)) color=_categories[p.Category];
            else if (!string.IsNullOrWhiteSpace(_data.Config?.ValueField)) { var t=p.Value.HasValue ? (_max==_min ? .5 : (p.Value.Value-_min)/(_max-_min)) : -1; color=t<0 ? Brushes.Gray : new SolidColorBrush(Color.FromRgb((byte)(40+210*t),70,(byte)(250-210*t))); }
            dc.DrawEllipse(color,null,Screen(p),3,3);
        }
        var label = new FormattedText($"X →   Y ↑   等比例坐标 · 缩放 {_zoom:0.##}×",CultureInfo.CurrentCulture,FlowDirection.LeftToRight,new Typeface("Microsoft YaHei UI"),12,Brushes.SlateGray,VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(label,new Point(8,8));
    }
}
