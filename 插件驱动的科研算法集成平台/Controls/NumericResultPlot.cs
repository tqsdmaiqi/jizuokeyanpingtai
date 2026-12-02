using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace 插件驱动的科研算法集成平台.Controls;

/// <summary>普通预测曲线及验证散点图；不把记录序号解释为空间坐标。</summary>
public sealed class NumericResultPlot : FrameworkElement
{
    private readonly List<(double X, double Y)> _points = [];
    private readonly DataTable _table;
    public NumericResultPlot CreateExportCopy() => new(_table, _validation);
    private readonly bool _validation;
    private readonly string _label;
    public NumericResultPlot(DataTable table, bool validation)
    {
        Height = 330; MinWidth = 280; ClipToBounds = true;
        _table = table;
        _validation = validation;
        var column = validation ? table.Columns.IndexOf("predicted") : table.Columns.Cast<DataColumn>().Last(c => !c.ColumnName.Equals("x", StringComparison.OrdinalIgnoreCase) && !c.ColumnName.Equals("y", StringComparison.OrdinalIgnoreCase)).Ordinal;
        _label = validation ? "实测值 → 预测值（虚线为理想预测）" : $"{table.Columns[column].ColumnName} · 按文件记录顺序（非空间图）";
        var stride = Math.Max(1, (int)Math.Ceiling(table.Rows.Count / 20000.0));
        for (var i = 0; i < table.Rows.Count; i += stride)
        {
            var row = table.Rows[i];
            if (!double.TryParse(row[column].ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var y) || !double.IsFinite(y)) continue;
            var x = (double)i + 1;
            if (validation && (!double.TryParse(row["observed"].ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out x) || !double.IsFinite(x))) continue;
            _points.Add((x,y));
        }
    }
    public bool HasData => _points.Count > 0;
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(Brushes.White,null,new Rect(RenderSize));
        void Text(string text, double x, double y, Brush? brush = null) => dc.DrawText(new FormattedText(text,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,new Typeface("Microsoft YaHei UI"),11,brush ?? Brushes.SlateGray,VisualTreeHelper.GetDpi(this).PixelsPerDip),new Point(x,y));
        Text(_label,12,8,Brushes.RoyalBlue);
        if (!HasData) { Text("没有可绘制的有限数值。",12,40); return; }
        var xmin=_points.Min(p=>p.X);var xmax=_points.Max(p=>p.X);var ymin=_points.Min(p=>p.Y);var ymax=_points.Max(p=>p.Y);
        if (_validation) { xmin=ymin=Math.Min(xmin,ymin);xmax=ymax=Math.Max(xmax,ymax); }
        if (xmin==xmax) { xmin-=.5;xmax+=.5; } if (ymin==ymax) { ymin-=.5;ymax+=.5; }
        var width=Math.Max(1,ActualWidth-100);var height=Math.Max(1,ActualHeight-90);
        Point Map(double x,double y)=>new(72+(x-xmin)/(xmax-xmin)*width,42+height-(y-ymin)/(ymax-ymin)*height);
        for(var i=0;i<=4;i++)
        {
            var y=ymin+(ymax-ymin)*i/4;var screen=Map(xmin,y);
            dc.DrawLine(new Pen(Brushes.AliceBlue,1),screen,Map(xmax,y));Text(y.ToString("G4"),4,screen.Y-7);
            var x=xmin+(xmax-xmin)*i/4;Text(x.ToString("G4"),Map(x,ymin).X-12,42+height+8);
        }
        dc.DrawLine(new Pen(Brushes.SlateGray,1),Map(xmin,ymin),Map(xmax,ymin));dc.DrawLine(new Pen(Brushes.SlateGray,1),Map(xmin,ymin),Map(xmin,ymax));
        if (_validation) dc.DrawLine(new Pen(Brushes.Gray,1){DashStyle=DashStyles.Dash},Map(xmin,xmin),Map(xmax,xmax));
        if (_validation) foreach(var p in _points) dc.DrawEllipse(Brushes.RoyalBlue,null,Map(p.X,p.Y),2.5,2.5);
        else
        {
            var geometry=new StreamGeometry();using(var ctx=geometry.Open()){ctx.BeginFigure(Map(_points[0].X,_points[0].Y),false,false);foreach(var p in _points.Skip(1))ctx.LineTo(Map(p.X,p.Y),true,false);}geometry.Freeze();dc.DrawGeometry(null,new Pen(Brushes.RoyalBlue,1.2),geometry);
            if(_points.Count==1)dc.DrawEllipse(Brushes.RoyalBlue,null,Map(_points[0].X,_points[0].Y),3,3);
        }
        Text(_validation ? "横轴：验证集实测值；纵轴：验证集预测值" : "横轴：记录序号；纵轴：预测值",72,ActualHeight-20);
    }
}
