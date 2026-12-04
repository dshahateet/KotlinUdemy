namespace SkyNova.App.Infrastructure;

/// <summary>Culture-aware formatting of sizes, durations, percentages and times (uses the selected UI culture).</summary>
public static class Format
{
    public const string Dash = "—";
    private static CultureInfo C => LocalizationService.CurrentCulture;

    public static string Bytes(long bytes) => Bytes((double)bytes);
    public static string Bytes(int bytes) => Bytes((double)bytes);
    public static string Bytes(long? bytes) => bytes is null ? Dash : Bytes((double)bytes.Value);

    public static string Bytes(double bytes)
    {
        string[] units = { "Unit.B", "Unit.KB", "Unit.MB", "Unit.GB", "Unit.TB", "Unit.PB" };
        var neg = bytes < 0;
        var v = Math.Abs(bytes);
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        var num = i == 0 ? v.ToString("N0", C) : v.ToString(v >= 100 ? "N0" : v >= 10 ? "N1" : "N2", C);
        return (neg ? "-" : "") + num + " " + Loc.T(units[i]);
    }

    public static string Speed(double? bytesPerSecond) =>
        bytesPerSecond is null or <= 0 ? Dash : Bytes(bytesPerSecond.Value) + Loc.T("Unit.PerSecond");

    public static string MBps(double? mbps) => mbps is null or <= 0 ? Dash : mbps.Value.ToString("N1", C) + " " + Loc.T("Unit.MBps");

    public static string Percent(double? value, int decimals = 1) =>
        value is null || double.IsNaN(value.Value) ? Dash : value.Value.ToString("N" + decimals, C) + "%";

    public static string Number(double? value, int decimals = 0) => value is null ? Dash : value.Value.ToString("N" + decimals, C);

    public static string Duration(TimeSpan? span)
    {
        if (span is null) return Dash;
        var t = span.Value.Duration();
        if (t.TotalSeconds < 1) return t.TotalMilliseconds.ToString("N0", C) + " " + Loc.T("Unit.Ms");
        if (t.TotalMinutes < 1) return t.Seconds.ToString(C) + " " + Loc.T("Unit.S");
        if (t.TotalHours < 1) return $"{t.Minutes.ToString(C)} {Loc.T("Unit.Min")} {t.Seconds.ToString("00", C)} {Loc.T("Unit.S")}";
        if (t.TotalDays < 1) return $"{((int)t.TotalHours).ToString(C)} {Loc.T("Unit.H")} {t.Minutes.ToString("00", C)} {Loc.T("Unit.Min")}";
        return $"{((int)t.TotalDays).ToString(C)} {Loc.T("Unit.D")} {t.Hours.ToString(C)} {Loc.T("Unit.H")}";
    }

    public static string Seconds(double? seconds) => seconds is null ? Dash : Duration(TimeSpan.FromSeconds(seconds.Value));

    public static string DateTime(DateTimeOffset? utc) =>
        utc is null ? Dash : utc.Value.ToLocalTime().ToString("g", C);

    public static string DateTimeLong(DateTimeOffset? utc) =>
        utc is null ? Dash : utc.Value.ToLocalTime().ToString("F", C);

    public static string Date(DateTimeOffset? utc) => utc is null ? Dash : utc.Value.ToLocalTime().ToString("d", C);

    public static string Time(DateTimeOffset? utc) => utc is null ? Dash : utc.Value.ToLocalTime().ToString("t", C);

    public static string Relative(DateTimeOffset? utc)
    {
        if (utc is null) return Dash;
        var delta = DateTimeOffset.UtcNow - utc.Value;
        var future = delta < TimeSpan.Zero;
        var d = delta.Duration();
        string amount;
        if (d.TotalSeconds < 45) return Loc.T(future ? "Time.InMoments" : "Time.JustNow");
        if (d.TotalMinutes < 60) amount = Loc.F("Time.Minutes", (int)Math.Round(d.TotalMinutes));
        else if (d.TotalHours < 24) amount = Loc.F("Time.Hours", (int)Math.Round(d.TotalHours));
        else if (d.TotalDays < 60) amount = Loc.F("Time.Days", (int)Math.Round(d.TotalDays));
        else return DateTime(utc);
        return Loc.F(future ? "Time.InFormat" : "Time.AgoFormat", amount);
    }
}
