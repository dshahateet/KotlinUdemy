using System.Globalization;

namespace SkyNova.Reporting;

public enum StatusTone { Neutral, Success, Warning, Error, Info }

/// <summary>Parsing/formatting helpers shared by exporters and the UI.</summary>
public static class ReportFormatting
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];
    public const double BytesPerGb = 1024d * 1024d * 1024d;

    /// <summary>1536 -> "1.5 KB" (binary units, 1 KB = 1024 B).</summary>
    public static string FormatBytes(long bytes, IFormatProvider? culture = null, int decimals = 2)
    {
        culture ??= CultureInfo.InvariantCulture;
        double value = Math.Abs((double)bytes);
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1) { value /= 1024; unit++; }
        var sign = bytes < 0 ? "-" : "";
        var fmt = unit == 0 ? "0" : "0." + new string('#', Math.Max(0, decimals));
        return $"{sign}{value.ToString(fmt, culture)} {Units[unit]}";
    }

    /// <summary>"45 s", "3 min 05 s", "2 h 07 min", "1 d 03 h".</summary>
    public static string FormatDuration(TimeSpan duration)
    {
        var neg = duration < TimeSpan.Zero;
        if (neg) duration = duration.Negate();
        string text;
        if (duration.TotalSeconds < 1) text = $"{(int)duration.TotalMilliseconds} ms";
        else if (duration.TotalMinutes < 1) text = $"{(int)duration.TotalSeconds} s";
        else if (duration.TotalHours < 1) text = $"{(int)duration.TotalMinutes} min {duration.Seconds:00} s";
        else if (duration.TotalDays < 1) text = $"{(int)duration.TotalHours} h {duration.Minutes:00} min";
        else text = $"{(int)duration.TotalDays} d {duration.Hours:00} h";
        return neg ? "-" + text : text;
    }

    /// <summary>0.953 -> "95.3%".</summary>
    public static string FormatPercent(double fraction, IFormatProvider? culture = null, int decimals = 1)
        => fraction.ToString("P" + decimals.ToString(CultureInfo.InvariantCulture), culture ?? CultureInfo.InvariantCulture)
            .Replace(" %", "%", StringComparison.Ordinal);

    public static bool TryParseNumber(string? s, out double value)
        => double.TryParse(s?.Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value)
           && !double.IsNaN(value) && !double.IsInfinity(value);

    public static bool TryParseBytes(string? s, out long bytes)
    {
        bytes = 0;
        if (long.TryParse(s?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out bytes)) return true;
        if (TryParseNumber(s, out var d) && d is >= long.MinValue and <= long.MaxValue) { bytes = (long)Math.Round(d); return true; }
        return false;
    }

    /// <summary>Parses ISO-8601 values; values without an offset are treated as UTC.</summary>
    public static bool TryParseDate(string? s, out DateTimeOffset value)
        => DateTimeOffset.TryParse(s?.Trim(), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out value);

    /// <summary>"0.95" -> 0.95, "95%" -> 0.95.</summary>
    public static bool TryParsePercent(string? s, out double fraction)
    {
        fraction = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var t = s.Trim();
        if (t.EndsWith('%'))
        {
            if (!TryParseNumber(t[..^1], out var p)) return false;
            fraction = p / 100d;
            return true;
        }
        return TryParseNumber(t, out fraction);
    }

    public static double BytesToGb(long bytes) => bytes / BytesPerGb;

    /// <summary>Maps a status text to a tone. Status is always rendered as text too; colour is supplementary.</summary>
    public static StatusTone ClassifyStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return StatusTone.Neutral;
        var s = status.Trim().ToLowerInvariant();
        if (s.Contains("partial") || s.Contains("warn") || s.Contains("risk") || s.Contains("degraded") || s.Contains("expir") || s.Contains("overdue"))
            return StatusTone.Warning;
        if (s.Contains("fail") || s.Contains("unsuccess") || s.Contains("error") || s.Contains("critical") || s.Contains("corrupt") || s.Contains("offline") || s.Contains("unreachable") || s.Contains("missing"))
            return StatusTone.Error;
        if (s.Contains("success") || s.Contains("succeeded") || s is "ok" or "passed" or "pass" or "healthy" or "online" or "verified" or "completed" or "protected" or "compliant")
            return StatusTone.Success;
        if (s.Contains("running") || s.Contains("queued") || s.Contains("pending") || s.Contains("info") || s.Contains("skipped") || s.Contains("cancel"))
            return StatusTone.Info;
        return StatusTone.Neutral;
    }

    /// <summary>Formats a cell for human display (PDF / UI).</summary>
    public static string FormatCell(string? raw, ReportColumnKind kind, CultureInfo culture, TimeZoneInfo zone)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        switch (kind)
        {
            case ReportColumnKind.Number when TryParseNumber(raw, out var n):
                return n == Math.Floor(n) && Math.Abs(n) < 1e15 ? n.ToString("#,##0", culture) : n.ToString("#,##0.##", culture);
            case ReportColumnKind.Bytes when TryParseBytes(raw, out var b):
                return FormatBytes(b, culture);
            case ReportColumnKind.Date when TryParseDate(raw, out var d):
                return TimeZoneInfo.ConvertTime(d, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            case ReportColumnKind.Percent when TryParsePercent(raw, out var p):
                return FormatPercent(p, culture);
            default:
                return raw;
        }
    }
}
