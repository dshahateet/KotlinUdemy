using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SkyNova.App.Controls.Charts;

/// <summary>Bar chart for <see cref="NamedValue"/> lists. Horizontal bars (default) mirror in RTL; vertical columns otherwise.</summary>
public sealed class BarChart : ChartBase
{
    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
        nameof(Items), typeof(IEnumerable), typeof(BarChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender,
            (d, e) => ((BarChart)d).ObserveCollection(e.NewValue)));
    public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(
        nameof(Orientation), typeof(Orientation), typeof(BarChart), new FrameworkPropertyMetadata(Orientation.Horizontal, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BarBrushKeyProperty = DependencyProperty.Register(
        nameof(BarBrushKey), typeof(string), typeof(BarChart), new FrameworkPropertyMetadata("Brush.Series1", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MultiColorProperty = DependencyProperty.Register(
        nameof(MultiColor), typeof(bool), typeof(BarChart), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MaxItemsProperty = DependencyProperty.Register(
        nameof(MaxItems), typeof(int), typeof(BarChart), new FrameworkPropertyMetadata(12, FrameworkPropertyMetadataOptions.AffectsRender));

    public IEnumerable? Items { get => (IEnumerable?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    public Orientation Orientation { get => (Orientation)GetValue(OrientationProperty); set => SetValue(OrientationProperty, value); }
    public string BarBrushKey { get => (string)GetValue(BarBrushKeyProperty); set => SetValue(BarBrushKeyProperty, value); }
    public bool MultiColor { get => (bool)GetValue(MultiColorProperty); set => SetValue(MultiColorProperty, value); }
    public int MaxItems { get => (int)GetValue(MaxItemsProperty); set => SetValue(MaxItemsProperty, value); }

    private Brush BarBrush(int i) => MultiColor ? SeriesBrush(i) : Res(BarBrushKey);

    protected override void Render(DrawingContext dc)
    {
        var items = Items<NamedValue>(Items).Take(Math.Max(1, MaxItems)).ToList();
        if (items.Count == 0) { DrawEmpty(dc); return; }
        if (Orientation == Orientation.Horizontal) RenderHorizontal(dc, items);
        else RenderVertical(dc, items);
    }

    private void RenderHorizontal(DrawingContext dc, List<NamedValue> items)
    {
        var fg = Res("Brush.Text");
        var secondary = Res("Brush.TextSecondary");
        var track = Res("Brush.BarTrack");
        var max = Math.Max(items.Max(i => i.Value), 0.000001);
        var labels = items.Select(i => Text(i.Name, 12, fg)).ToList();
        var values = items.Select(i => Text(FormatValue(i.Value), 12, secondary)).ToList();
        var labelW = Math.Min(ActualWidth * 0.35, labels.Max(l => l.Width) + 10);
        var valueW = values.Max(v => v.Width) + 10;
        var rowH = Math.Min(34, ActualHeight / items.Count);
        var barH = Math.Max(6, Math.Min(14, rowH * 0.45));
        var barArea = Math.Max(10, ActualWidth - labelW - valueW);
        int? hover = Mouse is { } m ? (int)(m.Y / rowH) : null;

        for (var i = 0; i < items.Count; i++)
        {
            var cy = i * rowH + rowH / 2;
            var w = barArea * Math.Max(0, items[i].Value) / max;
            var label = labels[i];
            label.MaxTextWidth = Math.Max(10, labelW - 10);
            label.MaxLineCount = 1;
            label.Trimming = TextTrimming.CharacterEllipsis;
            Rect barRect, trackRect;
            if (!IsRtl)
            {
                dc.DrawText(label, new Point(0, cy - label.Height / 2));
                trackRect = new Rect(labelW, cy - barH / 2, barArea, barH);
                barRect = new Rect(labelW, cy - barH / 2, Math.Max(w, items[i].Value > 0 ? 2 : 0), barH);
                dc.DrawRoundedRectangle(track, null, trackRect, barH / 2, barH / 2);
                dc.DrawRoundedRectangle(BarBrush(i), null, barRect, barH / 2, barH / 2);
                dc.DrawText(values[i], new Point(labelW + barArea + 8, cy - values[i].Height / 2));
            }
            else
            {
                dc.DrawText(label, new Point(ActualWidth - Math.Min(label.Width, labelW - 10), cy - label.Height / 2));
                var right = ActualWidth - labelW;
                trackRect = new Rect(right - barArea, cy - barH / 2, barArea, barH);
                var bw = Math.Max(w, items[i].Value > 0 ? 2 : 0);
                barRect = new Rect(right - bw, cy - barH / 2, bw, barH);
                dc.DrawRoundedRectangle(track, null, trackRect, barH / 2, barH / 2);
                dc.DrawRoundedRectangle(BarBrush(i), null, barRect, barH / 2, barH / 2);
                dc.DrawText(values[i], new Point(right - barArea - 8 - values[i].Width, cy - values[i].Height / 2));
            }
            if (hover == i)
                DrawTooltip(dc, new Point(Mouse!.Value.X, cy), new List<(string, Brush?)> { (items[i].Name, null), (FormatValue(items[i].Value), BarBrush(i)) });
        }
    }

    private void RenderVertical(DrawingContext dc, List<NamedValue> items)
    {
        var secondary = Res("Brush.TextSecondary");
        var grid = new Pen(Res("Brush.ChartGrid"), 1);
        var maxV = NiceCeiling(items.Max(i => i.Value));
        var yLabels = Enumerable.Range(0, 5).Select(i => maxV * i / 4).ToList();
        var yTexts = yLabels.Select(v => Text(FormatValue(v), 11, secondary)).ToList();
        var left = yTexts.Max(t => t.Width) + 8;
        const double bottom = 22;
        var plot = new Rect(left, 6, Math.Max(10, ActualWidth - left - 4), Math.Max(10, ActualHeight - 6 - bottom));
        for (var i = 0; i < yLabels.Count; i++)
        {
            var y = Math.Round(plot.Bottom - plot.Height * i / 4) + 0.5;
            dc.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            dc.DrawText(yTexts[i], new Point(left - 6 - yTexts[i].Width, y - yTexts[i].Height / 2));
        }
        var slot = plot.Width / items.Count;
        var bw = Math.Min(48, slot * 0.6);
        int? hover = Mouse is { } m && plot.Contains(m) ? (int)((m.X - plot.Left) / slot) : null;
        for (var i = 0; i < items.Count; i++)
        {
            var idx = IsRtl ? items.Count - 1 - i : i;
            var h = plot.Height * Math.Max(0, items[idx].Value) / maxV;
            var x = plot.Left + slot * i + (slot - bw) / 2;
            var rect = new Rect(x, plot.Bottom - h, bw, Math.Max(h, 0));
            var brush = BarBrush(idx);
            dc.DrawRoundedRectangle(brush, null, rect, 3, 3);
            var lbl = Text(items[idx].Name, 11, secondary);
            lbl.MaxTextWidth = Math.Max(10, slot - 4);
            lbl.MaxLineCount = 1;
            lbl.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(lbl, new Point(plot.Left + slot * i + (slot - Math.Min(lbl.Width, slot - 4)) / 2, plot.Bottom + 4));
            if (hover == i)
                DrawTooltip(dc, new Point(x + bw / 2, plot.Bottom - h / 2), new List<(string, Brush?)> { (items[idx].Name, null), (FormatValue(items[idx].Value), brush) });
        }
    }
}
