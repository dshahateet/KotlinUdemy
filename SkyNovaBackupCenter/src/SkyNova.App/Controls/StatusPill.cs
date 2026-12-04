using System.Windows;
using System.Windows.Controls;

namespace SkyNova.App.Controls;

/// <summary>Colored badge with icon + text. Accepts any status enum, Severity, bool or <see cref="Tone"/>.</summary>
public sealed class StatusPill : Control
{
    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(
        nameof(Status), typeof(object), typeof(StatusPill), new PropertyMetadata(null, (d, _) => ((StatusPill)d).Update()));
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(StatusPill), new PropertyMetadata(null, (d, _) => ((StatusPill)d).Update()));
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(StatusPill), new PropertyMetadata(""));
    public static readonly DependencyProperty DisplayTextProperty = DependencyProperty.Register(
        nameof(DisplayText), typeof(string), typeof(StatusPill), new PropertyMetadata(""));
    public static readonly DependencyProperty ToneOverrideProperty = DependencyProperty.Register(
        nameof(ToneOverride), typeof(Tone?), typeof(StatusPill), new PropertyMetadata(null, (d, _) => ((StatusPill)d).Update()));

    public object? Status { get => GetValue(StatusProperty); set => SetValue(StatusProperty, value); }
    /// <summary>Optional text overriding the localized status name.</summary>
    public string? Text { get => (string?)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string Glyph { get => (string)GetValue(GlyphProperty); private set => SetValue(GlyphProperty, value); }
    public string DisplayText { get => (string)GetValue(DisplayTextProperty); private set => SetValue(DisplayTextProperty, value); }
    public Tone? ToneOverride { get => (Tone?)GetValue(ToneOverrideProperty); set => SetValue(ToneOverrideProperty, value); }

    public StatusPill()
    {
        Focusable = false;
        Update();
    }

    private void Update()
    {
        var tone = ToneOverride ?? StatusMapper.ToneOf(Status);
        Glyph = StatusMapper.GlyphOf(ToneOverride is null ? Status : tone);
        DisplayText = Text ?? StatusMapper.TextOf(Status);
        SetResourceReference(BackgroundProperty, StatusMapper.BackgroundKey(tone));
        SetResourceReference(ForegroundProperty, StatusMapper.ForegroundKey(tone));
    }
}

/// <summary>Dashboard KPI tile: caption, big value, optional sub-text, glyph and tone accent.</summary>
public sealed class KpiTile : Control
{
    public static readonly DependencyProperty CaptionProperty = DependencyProperty.Register(nameof(Caption), typeof(string), typeof(KpiTile));
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(string), typeof(KpiTile));
    public static readonly DependencyProperty SubTextProperty = DependencyProperty.Register(nameof(SubText), typeof(string), typeof(KpiTile));
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(KpiTile));
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(Tone), typeof(KpiTile), new PropertyMetadata(Tone.Neutral, (d, _) => ((KpiTile)d).UpdateTone()));
    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(nameof(AccentBrush), typeof(System.Windows.Media.Brush), typeof(KpiTile));
    public static readonly DependencyProperty AccentBackgroundProperty = DependencyProperty.Register(nameof(AccentBackground), typeof(System.Windows.Media.Brush), typeof(KpiTile));

    public string? Caption { get => (string?)GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }
    public string? Value { get => (string?)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public string? SubText { get => (string?)GetValue(SubTextProperty); set => SetValue(SubTextProperty, value); }
    public string? Glyph { get => (string?)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public Tone Tone { get => (Tone)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }
    public System.Windows.Media.Brush? AccentBrush { get => (System.Windows.Media.Brush?)GetValue(AccentBrushProperty); set => SetValue(AccentBrushProperty, value); }
    public System.Windows.Media.Brush? AccentBackground { get => (System.Windows.Media.Brush?)GetValue(AccentBackgroundProperty); set => SetValue(AccentBackgroundProperty, value); }

    public KpiTile()
    {
        Focusable = false;
        UpdateTone();
    }

    private void UpdateTone()
    {
        SetResourceReference(AccentBrushProperty, Tone == Tone.Neutral ? "Brush.Accent" : StatusMapper.ForegroundKey(Tone));
        SetResourceReference(AccentBackgroundProperty, Tone == Tone.Neutral ? "Brush.AccentSubtle" : StatusMapper.BackgroundKey(Tone));
    }
}

/// <summary>
/// Hosts page content and overlays the standard states bound to <see cref="ViewModels.PageViewModel"/>:
/// initial loading, service not connected (Retry + Open Service Management), error banner and empty state.
/// </summary>
public sealed class PageStateHost : ContentControl
{
    public static readonly DependencyProperty EmptyTextProperty = DependencyProperty.Register(nameof(EmptyText), typeof(string), typeof(PageStateHost));
    public static readonly DependencyProperty EmptyHintProperty = DependencyProperty.Register(nameof(EmptyHint), typeof(string), typeof(PageStateHost));
    public static readonly DependencyProperty EmptyGlyphProperty = DependencyProperty.Register(nameof(EmptyGlyph), typeof(string), typeof(PageStateHost), new PropertyMetadata(IconGlyph.Info));
    public static readonly DependencyProperty EmptyActionTextProperty = DependencyProperty.Register(nameof(EmptyActionText), typeof(string), typeof(PageStateHost));
    public static readonly DependencyProperty EmptyActionCommandProperty = DependencyProperty.Register(nameof(EmptyActionCommand), typeof(System.Windows.Input.ICommand), typeof(PageStateHost));

    public string? EmptyText { get => (string?)GetValue(EmptyTextProperty); set => SetValue(EmptyTextProperty, value); }
    public string? EmptyHint { get => (string?)GetValue(EmptyHintProperty); set => SetValue(EmptyHintProperty, value); }
    public string EmptyGlyph { get => (string)GetValue(EmptyGlyphProperty); set => SetValue(EmptyGlyphProperty, value); }
    public string? EmptyActionText { get => (string?)GetValue(EmptyActionTextProperty); set => SetValue(EmptyActionTextProperty, value); }
    public System.Windows.Input.ICommand? EmptyActionCommand { get => (System.Windows.Input.ICommand?)GetValue(EmptyActionCommandProperty); set => SetValue(EmptyActionCommandProperty, value); }
}

/// <summary>A horizontal bar whose fill width is proportional to Value / Maximum. RTL-aware through layout mirroring.</summary>
public sealed class ProportionBar : Control
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(ProportionBar), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsArrange));
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(ProportionBar), new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsArrange));
    public static readonly DependencyProperty BarBrushProperty = DependencyProperty.Register(
        nameof(BarBrush), typeof(System.Windows.Media.Brush), typeof(ProportionBar));
    public static readonly DependencyProperty FillWidthProperty = DependencyProperty.Register(
        nameof(FillWidth), typeof(double), typeof(ProportionBar), new PropertyMetadata(0d));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public System.Windows.Media.Brush? BarBrush { get => (System.Windows.Media.Brush?)GetValue(BarBrushProperty); set => SetValue(BarBrushProperty, value); }
    public double FillWidth { get => (double)GetValue(FillWidthProperty); private set => SetValue(FillWidthProperty, value); }

    protected override Size ArrangeOverride(Size arrangeBounds)
    {
        var max = Maximum;
        var frac = max <= 0 || Value <= 0 ? 0 : Math.Clamp(Value / max, 0, 1);
        var w = arrangeBounds.Width * frac;
        // Keep tiny non-zero values visible.
        if (Value > 0 && w < 3) w = Math.Min(3, arrangeBounds.Width);
        FillWidth = w;
        return base.ArrangeOverride(arrangeBounds);
    }
}
