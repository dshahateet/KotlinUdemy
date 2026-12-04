using System.Collections;
using System.Windows;
using System.Windows.Media;

namespace SkyNova.App.Controls.Charts;

/// <summary>Line / area chart for <see cref="TimeSeries"/> lists with axes, legend and hover tooltip.</summary>
public sealed class LineChart : ChartBase
{
    public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(
        nameof(Series), typeof(IEnumerable), typeof(LineChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender,
            (d, e) => ((LineChart)d).ObserveCollection(e.NewValue)));
    public static readonly DependencyProperty IsAreaProperty = DependencyProperty.Register(
        nameof(IsArea), typeof(bool), typeof(LineChart), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SeriesOffsetProperty = DependencyProperty.Register(
        nameof(SeriesOffset), typeof(int), typeof(LineChart), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public IEnumerable? Series { get => (IEnumerable?)GetValue(SeriesProperty); set => SetValue(SeriesProperty, value); }
    public bool IsArea { get => (bool)GetValue(IsAreaProperty); set => SetValue(IsAreaProperty, value); }
    /// <summary>Index of the first palette color (lets several charts on a page use different colors).</summary>
    public int SeriesOffset { get => (int)GetValue(SeriesOffsetProperty); set => SetValue(SeriesOffsetProperty, value); }

    protected override void Render(DrawingContext dc)
    {
        var series = Items<TimeSeries>(Series).Where(s => s.Points.Count > 0).ToList();
        if (series.Count == 0) { DrawEmpty(dc); return; }

        var secondary = Res("Brush.TextSecondary");
        var grid = new Pen(Res("Brush.ChartGrid"), 1);
        var all = series.SelectMany(s => s.Points).ToList();
        var minT = all.Min(p => p.Time).UtcTicks;
        var maxT = all.Max(p => p.Time).UtcTicks;
        if (maxT == minT) { minT -= TimeSpan.TicksPerHour * 12; maxT += TimeSpan.TicksPerHour * 12; }
        var maxV = NiceCeiling(all.Max(p => p.Value));
        var minV = Math.Min(0, all.Min(p => p.Value));

        // Legend
        double legendH = 0;
        if (series.Count > 1 || !string.IsNullOrEmpty(series[0].Name))
        {
            var lx = 0d;
            for (var i = 0; i < series.Count; i++)
            {
                var t = Text(series[i].Name, 12, secondary);
                dc.DrawRoundedRectangle(SeriesBrush(i + SeriesOffset), null, new Rect(lx, 4, 10, 10), 2, 2);
                dc.DrawText(t, new Point(lx + 14, 1));
                lx += 14 + t.Width + 16;
            }
            legendH = 22;
        }

        var yLabels = Enumerable.Range(0, 5).Select(i => minV + (maxV - minV) * i / 4).ToList();
        var labelTexts = yLabels.Select(v => Text(FormatValue(v), 11, secondary)).ToList();
        var left = labelTexts.Max(t => t.Width) + 8;
        const double bottom = 22;
        var plot = new Rect(left, legendH + 6, Math.Max(10, ActualWidth - left - 8), Math.Max(10, ActualHeight - legendH - 6 - bottom));

        double X(long ticks) => plot.Left + (ticks - minT) / (double)(maxT - minT) * plot.Width;
        double Y(double v) => plot.Bottom - (v - minV) / (maxV - minV == 0 ? 1 : maxV - minV) * plot.Height;

        for (var i = 0; i < yLabels.Count; i++)
        {
            var y = Math.Round(Y(yLabels[i])) + 0.5;
            dc.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            dc.DrawText(labelTexts[i], new Point(left - 6 - labelTexts[i].Width, y - labelTexts[i].Height / 2));
        }

        // X labels: up to 6 evenly spaced dates
        var span = TimeSpan.FromTicks(maxT - minT);
        var fmt = span.TotalDays > 2 ? "MMM d" : "HH:mm";
        var count = (int)Math.Clamp(plot.Width / 90, 2, 6);
        for (var i = 0; i <= count; i++)
        {
            var ticks = minT + (maxT - minT) * i / count;
            var t = Text(new DateTimeOffset(ticks, TimeSpan.Zero).ToLocalTime().ToString(fmt, LocalizationService.CurrentCulture), 11, secondary);
            var x = X(ticks) - t.Width / 2;
            x = Math.Clamp(x, plot.Left - 4, ActualWidth - t.Width);
            dc.DrawText(t, new Point(x, plot.Bottom + 4));
        }

        for (var si = 0; si < series.Count; si++)
        {
            var s = series[si];
            var brush = SeriesBrush(si + SeriesOffset);
            var pts = s.Points.OrderBy(p => p.Time).Select(p => new Point(X(p.Time.UtcTicks), Y(p.Value))).ToList();
            if (IsArea && pts.Count > 1)
            {
                var area = new StreamGeometry();
                using (var ctx = area.Open())
                {
                    ctx.BeginFigure(new Point(pts[0].X, plot.Bottom), true, true);
                    foreach (var p in pts) ctx.LineTo(p, true, true);
                    ctx.LineTo(new Point(pts[^1].X, plot.Bottom), true, true);
                }
                area.Freeze();
                var fill = brush.Clone();
                fill.Opacity = series.Count > 1 ? 0.12 : 0.18;
                dc.DrawGeometry(fill, null, area);
            }
            var line = new StreamGeometry();
            using (var ctx = line.Open())
            {
                ctx.BeginFigure(pts[0], false, false);
                foreach (var p in pts.Skip(1)) ctx.LineTo(p, true, true);
            }
            line.Freeze();
            dc.DrawGeometry(null, new Pen(brush, 2) { LineJoin = PenLineJoin.Round }, line);
            if (pts.Count == 1) dc.DrawEllipse(brush, null, pts[0], 3.5, 3.5);
        }

        // Hover
        if (Mouse is { } m && plot.Contains(m))
        {
            var ticksAtMouse = minT + (long)((m.X - plot.Left) / plot.Width * (maxT - minT));
            var nearest = all.OrderBy(p => Math.Abs(p.Time.UtcTicks - ticksAtMouse)).First().Time;
            var x = X(nearest.UtcTicks);
            dc.DrawLine(new Pen(Res("Brush.TextTertiary"), 1) { DashStyle = DashStyles.Dash }, new Point(x, plot.Top), new Point(x, plot.Bottom));
            var lines = new List<(string, Brush?)> { (nearest.ToLocalTime().ToString(span.TotalDays > 2 ? "D" : "g", LocalizationService.CurrentCulture), null) };
            for (var si = 0; si < series.Count; si++)
            {
                var p = series[si].Points.FirstOrDefault(pt => pt.Time == nearest);
                if (p is null) continue;
                var brush = SeriesBrush(si + SeriesOffset);
                dc.DrawEllipse(Res("Brush.Card"), new Pen(brush, 2), new Point(x, Y(p.Value)), 4, 4);
                lines.Add(($"{series[si].Name}: {FormatValue(p.Value)}", brush));
            }
            DrawTooltip(dc, new Point(x, m.Y), lines);
        }
    }
}
