using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace SkyNova.App.Converters;

public abstract class OneWayConverter : IValueConverter
{
    public abstract object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture);
    public virtual object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class ByteSizeConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c) => value switch
    {
        long l => Format.Bytes(l),
        int i => Format.Bytes((long)i),
        double d => Format.Bytes(d),
        _ => Format.Dash,
    };
}

public sealed class SpeedConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c) => value switch
    {
        double d => Format.Speed(d),
        long l => Format.Speed(l),
        _ => Format.Dash,
    };
}

public sealed class DurationConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c) => value switch
    {
        TimeSpan ts => Format.Duration(ts),
        double d => Format.Seconds(d),
        _ => Format.Dash,
    };
}

public sealed class PercentConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var decimals = p is string s && int.TryParse(s, out var n) ? n : 1;
        return value switch
        {
            double d => Format.Percent(d, decimals),
            float f => Format.Percent(f, decimals),
            int i => Format.Percent(i, decimals),
            _ => Format.Dash,
        };
    }
}

public sealed class NumberConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var decimals = p is string s && int.TryParse(s, out var n) ? n : 0;
        return value switch
        {
            double d => Format.Number(d, decimals),
            int i => Format.Number(i, decimals),
            long l => Format.Number(l, decimals),
            _ => Format.Dash,
        };
    }
}

/// <summary>UTC DateTimeOffset → local time text. Parameter: "date", "time", "long" or default (short date + time).</summary>
public sealed class DateTimeConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c)
    {
        DateTimeOffset? v = value switch { DateTimeOffset d => d, DateTime dt => new DateTimeOffset(dt), _ => null };
        return (p as string) switch
        {
            "date" => Format.Date(v),
            "time" => Format.Time(v),
            "long" => Format.DateTimeLong(v),
            _ => Format.DateTime(v),
        };
    }
}

public sealed class RelativeTimeConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c) => value switch
    {
        DateTimeOffset d => Format.Relative(d),
        _ => Format.Dash,
    };
}

public sealed class EnumTextConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c) => value is null ? Format.Dash : Loc.Enum(value);
}

/// <summary>Localizes a resource key held in the bound value.</summary>
public sealed class ResourceKeyConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c) => value is string s ? Loc.T(s) : "";
}

public sealed class StatusTextConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c) => StatusMapper.TextOf(value);
}

public sealed class StatusGlyphConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c) => StatusMapper.GlyphOf(value);
}

/// <summary>Status/tone → brush. Parameter "bg" returns the subtle background brush.</summary>
public sealed class StatusBrushConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var tone = StatusMapper.ToneOf(value);
        var key = (p as string) == "bg" ? StatusMapper.BackgroundKey(tone) : StatusMapper.ForegroundKey(tone);
        return Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;
    }
}

public sealed class DestinationGlyphConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c) => value switch
    {
        DestinationKind k => IconGlyph.For(k),
        NotificationChannelKind n => IconGlyph.For(n),
        _ => IconGlyph.Storage,
    };
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }
    public bool UseHidden { get; set; }

    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var b = value is true;
        if (Invert) b = !b;
        return b ? Visibility.Visible : UseHidden ? Visibility.Hidden : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => (value is Visibility.Visible) ^ Invert;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) => value is not true;
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => value is not true;
}

/// <summary>null / empty string / empty collection / zero → Collapsed (Invert to swap).</summary>
public sealed class HasValueToVisibilityConverter : OneWayConverter
{
    public bool Invert { get; set; }

    public override object? Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var has = value switch
        {
            null => false,
            string s => !string.IsNullOrWhiteSpace(s),
            ICollection col => col.Count > 0,
            int i => i != 0,
            long l => l != 0,
            double d => d != 0,
            bool b => b,
            _ => true,
        };
        if (Invert) has = !has;
        return has ? Visibility.Visible : Visibility.Collapsed;
    }
}

/// <summary>Two-way enum ↔ RadioButton.IsChecked. ConverterParameter = enum member name.</summary>
public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) =>
        value is not null && p is not null && string.Equals(value.ToString(), p.ToString(), StringComparison.Ordinal);

    public object ConvertBack(object? value, Type targetType, object? p, CultureInfo c)
    {
        if (value is not true || p is null) return Binding.DoNothing;
        var enumType = Nullable.GetUnderlyingType(targetType) ?? targetType;
        return enumType.IsEnum ? Enum.Parse(enumType, p.ToString()!) : Binding.DoNothing;
    }
}

/// <summary>Visible when the value's string form equals the parameter.</summary>
public sealed class EqualsToVisibilityConverter : OneWayConverter
{
    public bool Invert { get; set; }
    public override object? Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var eq = value is not null && p is not null && string.Equals(value.ToString(), p.ToString(), StringComparison.Ordinal);
        if (Invert) eq = !eq;
        return eq ? Visibility.Visible : Visibility.Collapsed;
    }
}

/// <summary>Multi: [value, maximum, availableWidth] → width proportional to value / maximum.</summary>
public sealed class ProportionConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type t, object? p, CultureInfo c)
    {
        if (values.Length < 3) return 0d;
        var v = ToDouble(values[0]);
        var max = ToDouble(values[1]);
        var w = ToDouble(values[2]);
        if (max <= 0 || w <= 0 || v <= 0) return 0d;
        return Math.Max(0, Math.Min(w, w * v / max));
    }

    private static double ToDouble(object? o) => o switch
    {
        double d => d, long l => l, int i => i, float f => f, decimal m => (double)m, _ => 0,
    };

    public object[] ConvertBack(object? value, Type[] t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Severity → glyph for lists of checks.</summary>
public sealed class CheckGlyphConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c) => StatusMapper.GlyphOf(value);
}

/// <summary>A double 0..100 (percent) → 0..1 for opacity or scale; also clamps.</summary>
public sealed class PercentToFractionConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c) => value is double d ? Math.Clamp(d / 100.0, 0, 1) : 0d;
}

/// <summary>Bool → one of two resource strings: ConverterParameter "Key.True|Key.False".</summary>
public sealed class BoolToTextConverter : OneWayConverter
{
    public override object? Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var parts = (p as string ?? "Common.Yes|Common.No").Split('|');
        return Loc.T(value is true ? parts[0] : parts.Length > 1 ? parts[1] : "");
    }
}
