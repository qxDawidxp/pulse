using System.Windows;
using System.Windows.Media;

namespace PCPulse;

/// <summary>Small live line graph (last 60 samples).</summary>
public sealed class Sparkline : FrameworkElement
{
    static readonly Pen GridPen;
    double[] _data = System.Array.Empty<double>();
    double _max = 100;
    Pen _pen = null!;
    Brush _fill = null!;

    static Sparkline()
    {
        GridPen = new Pen(new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)), 1);
        GridPen.Freeze();
    }

    public Sparkline() => SetStroke(Theme.Blue);

    public int Capacity { get; set; } = 60;

    public void SetStroke(SolidColorBrush brush)
    {
        var c = brush.Color;
        _pen = new Pen(brush, 1.8) { LineJoin = PenLineJoin.Round };
        _pen.Freeze();
        var g = new LinearGradientBrush(Color.FromArgb(70, c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B), 90);
        g.Freeze();
        _fill = g;
        InvalidateVisual();
    }

    public void SetData(IEnumerable<double> data, double max)
    {
        _data = data.ToArray();
        _max = max <= 0 ? 1 : max;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 2 || h < 2) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        for (int i = 1; i <= 3; i++)
        {
            double y = Math.Round(h * i / 4) + 0.5;
            dc.DrawLine(GridPen, new Point(0, y), new Point(w, y));
        }

        int n = Math.Min(_data.Length, Capacity);
        if (n < 2) return;
        int start = _data.Length - n;
        double step = w / (Capacity - 1);
        double x0 = w - (n - 1) * step;

        Point Pt(int i) => new(x0 + i * step, h - 1 - Math.Clamp(_data[start + i] / _max, 0, 1) * (h - 2));

        var line = new StreamGeometry();
        using (var c = line.Open())
        {
            c.BeginFigure(Pt(0), false, false);
            for (int i = 1; i < n; i++) c.LineTo(Pt(i), true, true);
        }
        var area = new StreamGeometry();
        using (var c = area.Open())
        {
            c.BeginFigure(new Point(x0, h), true, true);
            for (int i = 0; i < n; i++) c.LineTo(Pt(i), false, false);
            c.LineTo(new Point(x0 + (n - 1) * step, h), false, false);
        }
        line.Freeze();
        area.Freeze();
        dc.DrawGeometry(_fill, null, area);
        dc.DrawGeometry(null, _pen, line);
    }
}
