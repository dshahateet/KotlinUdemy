using System.Collections;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SkyNova.App.Controls.Charts;

public enum ChartValueFormat { Number, Bytes, Percent, Seconds, MBps, Count }

/// <summary>
/// Lightweight vector chart base: theme-aware brushes (re-rendered on theme change), culture-aware labels,
/// hover tracking. Charts always lay out left-to-right internally and handle RTL explicitly where it matters.
/// </summary>
public abstract class ChartBase : FrameworkElement
{
    public static readonly DependencyProperty ValueFormatProperty = DependencyProperty.Register(
        nameof(ValueFormat), typeof(ChartValueFormat), typeof(ChartBase), new FrameworkPropertyMetadata(ChartValueFormat.Number, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty EmptyTextProperty = DependencyProperty.Register(
        nameof(EmptyText), typeof(string), typeof(ChartBase), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public ChartValueFormat ValueFormat { get => (ChartValueFormat)GetValue(ValueFormatProperty); set => SetValue(ValueFormatProperty, value); }
    public string? EmptyText { get => (string?)GetValue(EmptyTextProperty); set => SetValue(EmptyTextProperty, value); }

    protected Point? Mouse;
    private INotifyCollectionChanged? _observed;

    protected ChartBase()
    {
        FlowDirection = FlowDirection.LeftToRight;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        ClipToBounds = true;
        Loaded += (_, _) => ThemeService.ThemeChanged += OnThemeChanged;
        Unloaded += (_, _) => ThemeService.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e) => InvalidateVisual();

    protected static bool IsRtl => LocalizationService.IsRtl;

    protected void ObserveCollection(object? items)
    {
        if (_observed is not null) _observed.CollectionChanged -= OnItemsChanged;
        _observed = items as INotifyCollectionChanged;
        if (_observed is not null) _observed.CollectionChanged += OnItemsChanged;
        InvalidateVisual();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    protected static IEnumerable<T> Items<T>(IEnumerable? source) => source?.OfType<T>() ?? Enumerable.Empty<T>();

    protected Brush Res(string key, Brush? fallback = null) => TryFindResource(key) as Brush ?? fallback ?? Brushes.Gray;

    protected Brush SeriesBrush(int index) => Res($"Brush.Series{index % 6 + 1}");

    protected Typeface Typeface
    {
        get
        {
            var family = TryFindResource("Font.Text") as FontFamily ?? new FontFamily("Segoe UI");
            return new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        }
    }

    protected Typeface BoldTypeface
    {
        get
        {
            var family = TryFindResource("Font.Text") as FontFamily ?? new FontFamily("Segoe UI");
            return new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        }
    }

    protected FormattedText Text(string text, double size, Brush brush, bool bold = false)
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        return new FormattedText(text ?? "", LocalizationService.CurrentCulture, FlowDirection.LeftToRight,
            bold ? BoldTypeface : Typeface, size, brush, dpi);
    }

    protected string FormatValue(double v) => ValueFormat switch
    {
        ChartValueFormat.Bytes => Format.Bytes(v),
        ChartValueFormat.Percent => Format.Percent(v, 1),
        ChartValueFormat.Seconds => Format.Seconds(v),
        ChartValueFormat.MBps => Format.MBps(v),
        ChartValueFormat.Count => Format.Number(v, 0),
        _ => Format.Number(v, Math.Abs(v) < 10 && v % 1 != 0 ? 1 : 0),
    };

    protected void DrawEmpty(DrawingContext dc)
    {
        var t = Text(EmptyText ?? Loc.T("Common.NoData"), 13, Res("Brush.TextTertiary"));
        dc.DrawText(t, new Point((ActualWidth - t.Width) / 2, (ActualHeight - t.Height) / 2));
    }

    /// <summary>Draws a rounded tooltip box with lines of text near <paramref name="anchor"/>, kept inside the chart.</summary>
    protected void DrawTooltip(DrawingContext dc, Point anchor, IReadOnlyList<(string Text, Brush? Swatch)> lines)
    {
        if (lines.Count == 0) return;
        var fg = Res("Brush.Text");
        var texts = lines.Select((l, i) => Text(l.Text, 12, fg, i == 0)).ToList();
        const double pad = 8, swatch = 10, gap = 4;
        var hasSwatch = lines.Any(l => l.Swatch is not null);
        var w = texts.Max(t => t.WidthIncludingTrailingWhitespace) + pad * 2 + (hasSwatch ? swatch + 6 : 0);
        var h = texts.Sum(t => t.Height) + gap * (texts.Count - 1) + pad * 2;
        var x = anchor.X + 12;
        if (x + w > ActualWidth) x = anchor.X - 12 - w;
        x = Math.Max(0, x);
        var y = Math.Clamp(anchor.Y - h / 2, 0, Math.Max(0, ActualHeight - h));
        dc.DrawRoundedRectangle(Res("Brush.Flyout"), new Pen(Res("Brush.CardBorder"), 1), new Rect(x, y, w, h), 6, 6);
        var cy = y + pad;
        for (var i = 0; i < texts.Count; i++)
        {
            var tx = x + pad;
            if (lines[i].Swatch is { } sb)
            {
                dc.DrawRoundedRectangle(sb, null, new Rect(tx, cy + (texts[i].Height - swatch) / 2, swatch, swatch), 2, 2);
                tx += swatch + 6;
            }
            else if (hasSwatch) tx += swatch + 6;
            dc.DrawText(texts[i], new Point(tx, cy));
            cy += texts[i].Height + gap;
        }
    }

    protected static double NiceCeiling(double max)
    {
        if (max <= 0) return 1;
        var exp = Math.Pow(10, Math.Floor(Math.Log10(max)));
        var f = max / exp;
        var nice = f <= 1 ? 1 : f <= 2 ? 2 : f <= 2.5 ? 2.5 : f <= 5 ? 5 : 10;
        return nice * exp;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Mouse = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        Mouse = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        // Transparent background so the whole area receives mouse events.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (ActualWidth < 20 || ActualHeight < 20) return;
        Render(dc);
    }

    protected abstract void Render(DrawingContext dc);
}
