using System.Windows;
using System.Windows.Media;

namespace FinEduApp;

internal sealed record PieSlice(string Label, double Value, Brush Fill);

/// <summary>
/// Donut chart drawn directly on the visual: no chart library, one ring wedge per distribution row.
/// A single 100% row is split into two half rings because a 360° arc would collapse to a point.
/// </summary>
internal sealed class PieChart : FrameworkElement
{
    public IReadOnlyList<PieSlice> Slices { get; set; } = [];
    public Brush TrackBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0xEE, 0xF3, 0xF3));
    public double Thickness { get; set; } = 24;

    protected override Size MeasureOverride(Size availableSize)
    {
        var side = Math.Min(availableSize.Width, availableSize.Height);
        if (double.IsInfinity(side) || double.IsNaN(side) || side <= 0) side = 160;
        return new Size(side, side);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var side = Math.Min(ActualWidth, ActualHeight);
        if (side <= 0) return;
        var outer = side / 2;
        var inner = Math.Max(0, outer - Thickness);
        var center = new Point(outer, outer);
        var total = Slices.Sum(slice => Math.Max(0, slice.Value));
        if (total <= 0)
        {
            drawing.DrawGeometry(TrackBrush, null, Ring(center, outer, inner, -90, 360));
            return;
        }
        var separator = new Pen(Brushes.White, 2);
        var angle = -90.0;
        foreach (var slice in Slices)
        {
            if (slice.Value <= 0) continue;
            var sweep = 360.0 * slice.Value / total;
            drawing.DrawGeometry(slice.Fill, separator, Ring(center, outer, inner, angle, sweep));
            angle += sweep;
        }
    }

    private static Geometry Ring(Point center, double outer, double inner, double start, double sweep)
    {
        // 接近整圈的扇环拆成两个 180° 的独立几何再组合。原实现把两个 figure 放进同一个
        // StreamGeometry.Open() 上下文：第一次 Close() 之后再次 BeginFigure 会抛出
        // “Cannot access a disposed object. ByteStreamGeometryContext”（真实诊断页
        // 只有一种作答结果时，饼图就是 100% 单切片，必然走到两个半环）。每个半环各用一个
        // 自己的上下文，保持同样的环形外观与原有 PieChart 控件不变。
        if (sweep >= 359.9)
        {
            var group = new GeometryGroup { FillRule = FillRule.Nonzero };
            group.Children.Add(SingleRing(center, outer, inner, start, 180));
            group.Children.Add(SingleRing(center, outer, inner, start + 180, 180));
            group.Freeze();
            return group;
        }
        return SingleRing(center, outer, inner, start, sweep);
    }

    private static StreamGeometry SingleRing(Point center, double outer, double inner, double from, double sweep)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            var to = from + sweep;
            var large = sweep > 180;
            context.BeginFigure(OnCircle(center, outer, from), true, true);
            context.ArcTo(OnCircle(center, outer, to), new Size(outer, outer), 0, large, SweepDirection.Clockwise, true, false);
            context.LineTo(OnCircle(center, inner, to), true, false);
            context.ArcTo(OnCircle(center, inner, from), new Size(inner, inner), 0, large, SweepDirection.Counterclockwise, true, false);
            context.Close();
        }
        geometry.Freeze();
        return geometry;
    }

    private static Point OnCircle(Point center, double radius, double degrees)
    {
        var radians = degrees * Math.PI / 180;
        return new Point(center.X + radius * Math.Cos(radians), center.Y + radius * Math.Sin(radians));
    }
}
