using System.Collections;
using System.Windows;
using System.Windows.Media;

namespace SkyNova.App.Controls.Charts;

/// <summary>Donut chart with legend (name, value, share) for distributions.</summary>
public sealed class DonutChart : ChartBase
{
    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
        nameof(Items), typeof(IEnumerable), typeof(DonutChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender,
            (d, e) => ((DonutChart)d).ObserveCollection(e.NewValue)));
    public static readonly DependencyProperty CenterLabelProperty = DependencyProperty.Register(
        nameof(CenterLabel), typeof(string), typeof(DonutChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IEnumerable? Items { get => (IEnumerable?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    public string? CenterLabel { get => (string?)GetValue(CenterLabelProperty); set => SetValue(CenterLabelProperty, value); }

    protected override void Render(DrawingContext dc)
    {
        var items = Items<NamedValue>(Items).Where(i => i.Value > 0).ToList();
        var total = items.Sum(i => i.Value);
        if (items.Count == 0 || total <= 0) { DrawEmpty(dc); return; }

        var size = Math.Min(ActualHeight, ActualWidth * 0.45);
        var radius = size / 2 - 4;
        var thickness = Math.Max(10, radius * 0.32);
        var legendX = IsRtl ? 0 : size + 16;
        var cx = IsRtl ? ActualWidth - size / 2 : size / 2;
        var center = new Point(cx, ActualHeight / 2);

        int? hover = null;
        if (Mouse is { } m)
        {
            var dx = m.X - center.X; var dy = m.Y - center.Y;
            var dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist <= radius && dist >= radius - thickness)
            {
                var ang = (Math.Atan2(dy, dx) * 180 / Math.PI + 90 + 360) % 360;
                double acc = 0;
                for (var i = 0; i < items.Count; i++)
                {
                    var sweep = items[i].Value / total * 360;
                    if (ang >= acc && ang < acc + sweep) { hover = i; break; }
                    acc += sweep;
                }
            }
        }

        double start = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var sweep = items[i].Value / total * 360;
            var r = hover == i ? radius + 3 : radius;
            DrawArc(dc, center, r, thickness, start, Math.Max(0.5, sweep - (items.Count > 1 ? 1.2 : 0)), SeriesBrush(i));
            start += sweep;
        }

        var fg = Res("Brush.Text");
        var secondary = Res("Brush.TextSecondary");
        var centerText = Text(FormatValue(total), Math.Max(11, Math.Min(18, radius / 4)), fg, true);
        dc.DrawText(centerText, new Point(center.X - centerText.Width / 2, center.Y - centerText.Height / 2 - (CenterLabel is null ? 0 : 7)));
        if (CenterLabel is not null)
        {
            var cl = Text(CenterLabel, 11, secondary);
            dc.DrawText(cl, new Point(center.X - cl.Width / 2, center.Y + 4));
        }

        // Legend
        var rowH = 22d;
        var legendW = ActualWidth - size - 16;
        var top = Math.Max(0, (ActualHeight - rowH * Math.Min(items.Count, (int)(ActualHeight / rowH))) / 2);
        for (var i = 0; i < items.Count && (i + 1) * rowH <= ActualHeight; i++)
        {
            var y = top + i * rowH;
            var share = items[i].Value / total * 100;
            var name = Text(items[i].Name, 12, fg);
            name.MaxTextWidth = Math.Max(10, legendW * 0.55);
            name.MaxLineCount = 1;
            name.Trimming = System.Windows.TextTrimming.CharacterEllipsis;
            var val = Text($"{FormatValue(items[i].Value)} · {Format.Percent(share, 0)}", 12, secondary);
            if (!IsRtl)
            {
                dc.DrawRoundedRectangle(SeriesBrush(i), null, new Rect(legendX, y + 5, 10, 10), 2, 2);
                dc.DrawText(name, new Point(legendX + 16, y + 2));
                dc.DrawText(val, new Point(Math.Max(legendX + 16 + name.Width + 8, ActualWidth - val.Width), y + 2));
            }
            else
            {
                var right = ActualWidth - size - 16;
                dc.DrawRoundedRectangle(SeriesBrush(i), null, new Rect(right - 10, y + 5, 10, 10), 2, 2);
                dc.DrawText(name, new Point(right - 16 - Math.Min(name.Width, legendW * 0.55), y + 2));
                dc.DrawText(val, new Point(0, y + 2));
            }
        }

        if (hover is { } h)
            DrawTooltip(dc, Mouse!.Value, new List<(string, Brush?)> { (items[h].Name, null), ($"{FormatValue(items[h].Value)} ({Format.Percent(items[h].Value / total * 100, 1)})", SeriesBrush(h)) });
    }

    internal static void DrawArc(DrawingContext dc, Point c, double r, double thickness, double startDeg, double sweepDeg, Brush brush)
    {
        if (sweepDeg >= 359.99)
        {
            dc.DrawEllipse(null, new Pen(brush, thickness), c, r - thickness / 2, r - thickness / 2);
            return;
        }
        var mid = r - thickness / 2;
        Point P(double deg) { var rad = (deg - 90) * Math.PI / 180; return new Point(c.X + mid * Math.Cos(rad), c.Y + mid * Math.Sin(rad)); }
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(P(startDeg), false, false);
            ctx.ArcTo(P(startDeg + sweepDeg), new Size(mid, mid), 0, sweepDeg > 180, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        dc.DrawGeometry(null, new Pen(brush, thickness) { StartLineCap = PenLineCap.Flat, EndLineCap = PenLineCap.Flat }, g);
    }
}

/// <summary>Ring gauge 0..100 with a centered value; tone follows the value (green ≥ 80, orange ≥ 50, red below).</summary>
public sealed class RingGauge : ChartBase
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(RingGauge), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(RingGauge), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty HasValueProperty = DependencyProperty.Register(
        nameof(HasValue), typeof(bool), typeof(RingGauge), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public string? Label { get => (string?)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public bool HasValue { get => (bool)GetValue(HasValueProperty); set => SetValue(HasValueProperty, value); }

    protected override void Render(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        var r = size / 2 - 2;
        var thick = Math.Max(6, r * 0.16);
        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        var v = Math.Clamp(Value, 0, 100);
        var tone = v >= 80 ? "Brush.Success" : v >= 50 ? "Brush.Warning" : "Brush.Danger";
        DonutChart.DrawArc(dc, c, r, thick, 0, 359.999, Res("Brush.BarTrack"));
        if (HasValue && v > 0) DonutChart.DrawArc(dc, c, r, thick, 0, v / 100 * 360, Res(tone));
        var t = Text(HasValue ? Format.Number(v, 0) : Format.Dash, Math.Max(12, r * 0.42), Res("Brush.Text"), true);
        dc.DrawText(t, new Point(c.X - t.Width / 2, c.Y - t.Height / 2 - (Label is null ? 0 : r * 0.12)));
        if (Label is not null)
        {
            var l = Text(Label, Math.Max(10, r * 0.16), Res("Brush.TextSecondary"));
            l.MaxTextWidth = Math.Max(10, r * 1.4);
            l.MaxLineCount = 1;
            l.Trimming = System.Windows.TextTrimming.CharacterEllipsis;
            dc.DrawText(l, new Point(c.X - Math.Min(l.Width, r * 1.4) / 2, c.Y + r * 0.2));
        }
    }
}
