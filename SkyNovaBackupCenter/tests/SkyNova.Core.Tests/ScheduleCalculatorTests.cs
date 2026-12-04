using SkyNova.Core.Model;
using SkyNova.Core.Scheduling;

namespace SkyNova.Core.Tests;

public class ScheduleCalculatorTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private static DateTimeOffset U(int y, int mo, int d, int h, int mi = 0) => new(y, mo, d, h, mi, 0, TimeSpan.Zero);

    private static ScheduleRule Daily(params TimeOnly[] times) => new() { Kind = ScheduleKind.Daily, TimesOfDay = times.ToList() };

    // ---------------- calendar rules ----------------

    [Fact]
    public void Daily_returns_next_time_strictly_after_the_reference()
    {
        var rule = Daily(new TimeOnly(8, 0));
        // 2026-12-04 is winter time in Berlin (UTC+1): 08:00 local = 07:00Z
        Assert.Equal(U(2026, 12, 4, 7), ScheduleCalculator.GetNextOccurrence(rule, U(2026, 12, 4, 6), Berlin));
        // exactly at the occurrence -> the next day
        Assert.Equal(U(2026, 12, 5, 7), ScheduleCalculator.GetNextOccurrence(rule, U(2026, 12, 4, 7), Berlin));
    }

    [Fact]
    public void Daily_with_several_times_uses_them_in_order_and_ignores_duplicates()
    {
        var rule = Daily(new TimeOnly(18, 0), new TimeOnly(6, 0), new TimeOnly(12, 0), new TimeOnly(6, 0));
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 12, 4, 0), U(2026, 12, 5, 23, 59), Utc);
        Assert.Equal(new[]
        {
            U(2026, 12, 4, 6), U(2026, 12, 4, 12), U(2026, 12, 4, 18),
            U(2026, 12, 5, 6), U(2026, 12, 5, 12), U(2026, 12, 5, 18),
        }, occ);
    }

    [Fact]
    public void Daily_with_day_of_week_filter_only_fires_on_those_days()
    {
        var rule = Daily(new TimeOnly(1, 0));
        rule.DaysOfWeek = new() { DayOfWeek.Monday, DayOfWeek.Wednesday };
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 12, 4, 0), U(2026, 12, 18, 0), Utc);
        Assert.Equal(4, occ.Count);
        Assert.All(occ, o => Assert.Contains(o.DayOfWeek, new[] { DayOfWeek.Monday, DayOfWeek.Wednesday }));
    }

    [Fact]
    public void Weekly_defaults_to_sunday_and_honours_explicit_days()
    {
        var sunday = new ScheduleRule { Kind = ScheduleKind.Weekly, TimesOfDay = new() { new TimeOnly(3, 0) } };
        // 2026-12-04 is a Friday -> next Sunday is 12-06
        Assert.Equal(U(2026, 12, 6, 3), ScheduleCalculator.GetNextOccurrence(sunday, U(2026, 12, 4, 0), Utc));

        var monFri = new ScheduleRule { Kind = ScheduleKind.Weekly, TimesOfDay = new() { new TimeOnly(3, 0) }, DaysOfWeek = new() { DayOfWeek.Monday, DayOfWeek.Friday } };
        var occ = ScheduleCalculator.GetOccurrences(monFri, U(2026, 12, 4, 0), U(2026, 12, 14, 23), Utc);
        Assert.Equal(new[] { U(2026, 12, 4, 3), U(2026, 12, 7, 3), U(2026, 12, 11, 3), U(2026, 12, 14, 3) }, occ);
    }

    [Fact]
    public void Monthly_specific_day()
    {
        var rule = new ScheduleRule { Kind = ScheduleKind.Monthly, DaysOfMonth = new() { 15 }, TimesOfDay = new() { new TimeOnly(2, 0) } };
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 12, 4, 0), U(2027, 2, 28, 0), Utc);
        Assert.Equal(new[] { U(2026, 12, 15, 2), U(2027, 1, 15, 2), U(2027, 2, 15, 2) }, occ);
    }

    [Fact]
    public void Monthly_day_zero_means_last_day_of_month()
    {
        var rule = new ScheduleRule { Kind = ScheduleKind.Monthly, DaysOfMonth = new() { 0 }, TimesOfDay = new() { new TimeOnly(23, 0) } };
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 12, 4, 0), U(2027, 4, 30, 23, 30), Utc);
        Assert.Equal(new[] { U(2026, 12, 31, 23), U(2027, 1, 31, 23), U(2027, 2, 28, 23), U(2027, 3, 31, 23), U(2027, 4, 30, 23) }, occ);
    }

    [Fact]
    public void Monthly_day_beyond_month_length_clamps_to_last_day_and_fires_once()
    {
        // 29, 30 and 31 all clamp to Feb 28 2027 – must not produce three runs that day.
        var rule = new ScheduleRule { Kind = ScheduleKind.Monthly, DaysOfMonth = new() { 29, 30, 31 }, TimesOfDay = new() { new TimeOnly(1, 0) } };
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2027, 2, 1, 0), U(2027, 3, 1, 0), Utc);
        Assert.Equal(new[] { U(2027, 2, 28, 1) }, occ);

        var day31 = new ScheduleRule { Kind = ScheduleKind.Monthly, DaysOfMonth = new() { 31 }, TimesOfDay = new() { new TimeOnly(1, 0) } };
        Assert.Equal(U(2027, 4, 30, 1), ScheduleCalculator.GetNextOccurrence(day31, U(2027, 4, 1, 0), Utc));
        Assert.Equal(U(2028, 2, 29, 1), ScheduleCalculator.GetNextOccurrence(day31, U(2028, 2, 1, 0), Utc)); // leap year
    }

    [Fact]
    public void Monthly_without_days_defaults_to_first_of_month()
    {
        var rule = new ScheduleRule { Kind = ScheduleKind.Monthly, TimesOfDay = new() { new TimeOnly(4, 0) } };
        Assert.Equal(U(2027, 1, 1, 4), ScheduleCalculator.GetNextOccurrence(rule, U(2026, 12, 4, 0), Utc));
    }

    [Fact]
    public void Calendar_rule_without_times_runs_at_midnight()
    {
        var rule = new ScheduleRule { Kind = ScheduleKind.Daily, TimesOfDay = new() };
        Assert.Equal(U(2026, 12, 5, 0), ScheduleCalculator.GetNextOccurrence(rule, U(2026, 12, 4, 0), Utc));
    }

    // ---------------- interval rules ----------------

    [Fact]
    public void Every_minutes_is_aligned_to_local_midnight_grid()
    {
        var rule = new ScheduleRule { Kind = ScheduleKind.EveryMinutes, Interval = 15 };
        Assert.Equal(U(2026, 12, 4, 10, 15), ScheduleCalculator.GetNextOccurrence(rule, U(2026, 12, 4, 10, 7), Utc));
        Assert.Equal(U(2026, 12, 4, 10, 30), ScheduleCalculator.GetNextOccurrence(rule, U(2026, 12, 4, 10, 15), Utc));
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 12, 4, 0), U(2026, 12, 5, 0), Utc);
        Assert.Equal(96, occ.Count);
        Assert.Equal(U(2026, 12, 4, 0, 15), occ[0]);
        Assert.Equal(U(2026, 12, 5, 0), occ[^1]);
    }

    [Fact]
    public void Every_hours_fires_on_hour_grid()
    {
        var rule = new ScheduleRule { Kind = ScheduleKind.EveryHours, Interval = 4 };
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 12, 4, 1), U(2026, 12, 5, 1), Utc);
        Assert.Equal(new[] { U(2026, 12, 4, 4), U(2026, 12, 4, 8), U(2026, 12, 4, 12), U(2026, 12, 4, 16), U(2026, 12, 4, 20), U(2026, 12, 5, 0) }, occ);
    }

    [Fact]
    public void Interval_of_zero_is_treated_as_one()
    {
        var rule = new ScheduleRule { Kind = ScheduleKind.EveryMinutes, Interval = 0 };
        Assert.Equal(U(2026, 12, 4, 10, 1), ScheduleCalculator.GetNextOccurrence(rule, U(2026, 12, 4, 10, 0), Utc));
    }

    [Fact]
    public void Interval_window_limits_runs_to_the_window()
    {
        var rule = new ScheduleRule { Kind = ScheduleKind.EveryMinutes, Interval = 30, WindowStart = new TimeOnly(8, 10), WindowEnd = new TimeOnly(10, 0) };
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 12, 4, 0), U(2026, 12, 5, 9, 0), Utc);
        // start 08:10 aligned up to 08:30; end inclusive 10:00
        Assert.Equal(new[]
        {
            U(2026, 12, 4, 8, 30), U(2026, 12, 4, 9), U(2026, 12, 4, 9, 30), U(2026, 12, 4, 10),
            U(2026, 12, 5, 8, 30), U(2026, 12, 5, 9),
        }, occ);
    }

    [Fact]
    public void Interval_window_crossing_midnight_runs_overnight()
    {
        // e.g. log backups every hour between 22:00 and 02:00
        var rule = new ScheduleRule { Kind = ScheduleKind.EveryHours, Interval = 1, WindowStart = new TimeOnly(22, 0), WindowEnd = new TimeOnly(2, 0) };
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 12, 4, 12), U(2026, 12, 5, 12), Utc);
        Assert.Equal(new[] { U(2026, 12, 4, 22), U(2026, 12, 4, 23), U(2026, 12, 5, 0), U(2026, 12, 5, 1), U(2026, 12, 5, 2) }, occ);
    }

    [Fact]
    public void Interval_with_day_filter()
    {
        var rule = new ScheduleRule { Kind = ScheduleKind.EveryHours, Interval = 6, DaysOfWeek = new() { DayOfWeek.Saturday } };
        // Friday 12-04 -> first run Saturday 12-05 00:00
        Assert.Equal(U(2026, 12, 5, 0), ScheduleCalculator.GetNextOccurrence(rule, U(2026, 12, 4, 1), Utc));
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 12, 4, 1), U(2026, 12, 7, 0), Utc);
        Assert.Equal(4, occ.Count);
        Assert.All(occ, o => Assert.Equal(DayOfWeek.Saturday, o.DayOfWeek));
    }

    // ---------------- start / end / enabled ----------------

    [Fact]
    public void Start_date_delays_first_run_and_end_date_stops_the_rule()
    {
        var rule = Daily(new TimeOnly(8, 0));
        rule.StartDate = new DateOnly(2026, 12, 10);
        rule.EndDate = new DateOnly(2026, 12, 12);
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 12, 1, 0), U(2027, 1, 31, 0), Utc);
        Assert.Equal(new[] { U(2026, 12, 10, 8), U(2026, 12, 11, 8), U(2026, 12, 12, 8) }, occ);
        Assert.Null(ScheduleCalculator.GetNextOccurrence(rule, U(2026, 12, 12, 8), Utc));
    }

    [Fact]
    public void End_date_applies_to_interval_rules()
    {
        var rule = new ScheduleRule { Kind = ScheduleKind.EveryHours, Interval = 12, EndDate = new DateOnly(2026, 12, 4) };
        Assert.Equal(U(2026, 12, 4, 12), ScheduleCalculator.GetNextOccurrence(rule, U(2026, 12, 4, 1), Utc));
        Assert.Null(ScheduleCalculator.GetNextOccurrence(rule, U(2026, 12, 4, 12), Utc));
    }

    [Fact]
    public void Disabled_rule_never_fires()
    {
        var rule = Daily(new TimeOnly(8, 0));
        rule.Enabled = false;
        Assert.Null(ScheduleCalculator.GetNextOccurrence(rule, U(2026, 12, 4, 0), Utc));
        Assert.Empty(ScheduleCalculator.GetOccurrences(rule, U(2026, 12, 4, 0), U(2027, 12, 4, 0), Utc));
    }

    [Fact]
    public void GetOccurrences_respects_range_and_max()
    {
        var rule = new ScheduleRule { Kind = ScheduleKind.EveryMinutes, Interval = 1 };
        var capped = ScheduleCalculator.GetOccurrences(rule, U(2026, 12, 4, 0), U(2026, 12, 5, 0), Utc, max: 10);
        Assert.Equal(10, capped.Count);
        // (from, to] : from excluded, to included
        var range = ScheduleCalculator.GetOccurrences(rule, U(2026, 12, 4, 0, 0), U(2026, 12, 4, 0, 3), Utc);
        Assert.Equal(new[] { U(2026, 12, 4, 0, 1), U(2026, 12, 4, 0, 2), U(2026, 12, 4, 0, 3) }, range);
    }

    // ---------------- DST (Europe/Berlin, 2026: spring forward Mar 29 02:00->03:00, fall back Oct 25 03:00->02:00) ----------------

    [Fact]
    public void Spring_forward_gap_time_moves_to_first_valid_instant()
    {
        var rule = Daily(new TimeOnly(2, 30));
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 3, 27, 12), U(2026, 3, 30, 12), Berlin);
        Assert.Equal(new[]
        {
            U(2026, 3, 28, 1, 30), // 02:30 CET (+1)
            U(2026, 3, 29, 1, 0),  // 02:30 does not exist -> 03:00 CEST (+2) = 01:00Z
            U(2026, 3, 30, 0, 30), // 02:30 CEST (+2)
        }, occ);
    }

    [Fact]
    public void Fall_back_ambiguous_time_fires_once_at_earliest_instant()
    {
        var rule = Daily(new TimeOnly(2, 30));
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 10, 23, 12), U(2026, 10, 26, 12), Berlin);
        Assert.Equal(new[]
        {
            U(2026, 10, 24, 0, 30), // 02:30 CEST
            U(2026, 10, 25, 0, 30), // ambiguous: first (daylight) occurrence only
            U(2026, 10, 26, 1, 30), // 02:30 CET
        }, occ);
    }

    [Fact]
    public void Interval_schedule_has_no_duplicates_across_fall_back_hour()
    {
        var rule = new ScheduleRule { Kind = ScheduleKind.EveryMinutes, Interval = 15 };
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 10, 24, 22), U(2026, 10, 25, 3), Berlin);
        Assert.Equal(occ.Count, occ.Distinct().Count());
        for (var i = 1; i < occ.Count; i++) Assert.True(occ[i] > occ[i - 1]);
        // Local 02:00-02:45 exists twice (CEST 00:00Z..00:45Z, then CET 01:00Z..01:45Z). Interval rules run both, so the
        // elapsed time between runs never exceeds the interval (RPO for log backups is preserved across the change).
        Assert.Contains(U(2026, 10, 25, 0, 45), occ);
        Assert.Contains(U(2026, 10, 25, 1, 0), occ);
        Assert.Contains(U(2026, 10, 25, 1, 45), occ);
        Assert.Contains(U(2026, 10, 25, 2, 0), occ); // 03:00 CET
        for (var i = 1; i < occ.Count; i++) Assert.Equal(TimeSpan.FromMinutes(15), occ[i] - occ[i - 1]);
    }

    [Fact]
    public void Interval_schedule_has_no_duplicates_across_spring_forward_gap()
    {
        var rule = new ScheduleRule { Kind = ScheduleKind.EveryMinutes, Interval = 15 };
        var occ = ScheduleCalculator.GetOccurrences(rule, U(2026, 3, 28, 23), U(2026, 3, 29, 2), Berlin);
        Assert.Equal(occ.Count, occ.Distinct().Count());
        for (var i = 1; i < occ.Count; i++) Assert.True(occ[i] > occ[i - 1]);
        // 01:45 CET = 00:45Z, then the gap collapses onto 03:00 CEST = 01:00Z, then 01:15Z...
        Assert.Contains(U(2026, 3, 29, 0, 45), occ);
        Assert.Contains(U(2026, 3, 29, 1, 0), occ);
        Assert.Contains(U(2026, 3, 29, 1, 15), occ);
        Assert.Equal(12, occ.Count); // 23:15Z..02:00Z every 15 minutes
    }

    [Fact]
    public void ToUtc_handles_gap_and_ambiguous_times()
    {
        Assert.Equal(U(2026, 3, 29, 1, 0), ScheduleCalculator.ToUtc(new DateTime(2026, 3, 29, 2, 15, 0), Berlin));
        Assert.Equal(U(2026, 10, 25, 0, 15), ScheduleCalculator.ToUtc(new DateTime(2026, 10, 25, 2, 15, 0), Berlin));
        Assert.Equal(U(2026, 12, 4, 7, 0), ScheduleCalculator.ToUtc(new DateTime(2026, 12, 4, 8, 0, 0, DateTimeKind.Local), Berlin));
    }

    [Fact]
    public void New_York_spring_forward_also_works()
    {
        var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        // 2026-03-08 02:00 EST -> 03:00 EDT
        var rule = Daily(new TimeOnly(2, 0));
        Assert.Equal(U(2026, 3, 8, 7, 0), ScheduleCalculator.GetNextOccurrence(rule, U(2026, 3, 7, 12), ny)); // 03:00 EDT
    }

    [Fact]
    public void ResolveTimeZone_falls_back_to_local_for_unknown_or_empty()
    {
        Assert.Equal(TimeZoneInfo.Local.Id, ScheduleCalculator.ResolveTimeZone(null).Id);
        Assert.Equal(TimeZoneInfo.Local.Id, ScheduleCalculator.ResolveTimeZone("  ").Id);
        Assert.Equal(TimeZoneInfo.Local.Id, ScheduleCalculator.ResolveTimeZone("Not/AZone").Id);
        Assert.Equal("Europe/Berlin", ScheduleCalculator.ResolveTimeZone("Europe/Berlin").Id);
    }

    // ---------------- maintenance windows ----------------

    [Fact]
    public void IsInsideWindow_null_window_allows_everything()
        => Assert.True(ScheduleCalculator.IsInsideWindow(null, U(2026, 12, 4, 12), Utc));

    [Fact]
    public void IsInsideWindow_same_day_window()
    {
        var w = new MaintenanceWindow { Start = new TimeOnly(1, 0), End = new TimeOnly(5, 0) };
        Assert.True(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 4, 3), Utc));
        Assert.True(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 4, 1), Utc));
        Assert.True(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 4, 5), Utc));
        Assert.False(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 4, 6), Utc));
        Assert.False(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 4, 0, 59), Utc));
        // evaluated in the plan time zone: 00:30Z = 01:30 Berlin
        Assert.True(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 4, 0, 30), Berlin));
    }

    [Fact]
    public void IsInsideWindow_window_crossing_midnight()
    {
        var w = new MaintenanceWindow { Start = new TimeOnly(22, 0), End = new TimeOnly(5, 0) };
        Assert.True(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 4, 23), Utc));
        Assert.True(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 4, 4), Utc));
        Assert.False(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 4, 12), Utc));
        Assert.False(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 4, 21, 59), Utc));
    }

    [Fact]
    public void IsInsideWindow_overnight_day_filter_applies_to_start_day()
    {
        // Window starts Friday 22:00 and ends Saturday 05:00.
        var w = new MaintenanceWindow { Start = new TimeOnly(22, 0), End = new TimeOnly(5, 0), Days = new() { DayOfWeek.Friday } };
        Assert.True(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 4, 23), Utc));  // Fri 23:00
        Assert.True(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 5, 3), Utc));   // Sat 03:00 (Friday's window)
        Assert.False(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 4, 3), Utc));  // Fri 03:00 belongs to Thursday's window
        Assert.False(ScheduleCalculator.IsInsideWindow(w, U(2026, 12, 5, 23), Utc)); // Sat 23:00
    }

    // ---------------- describe ----------------

    public static TheoryData<ScheduleKind> Kinds => new(Enum.GetValues<ScheduleKind>());

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Describe_returns_text_for_every_kind(ScheduleKind kind)
    {
        var rule = new ScheduleRule { Kind = kind, Interval = 15, DaysOfMonth = new() { 0 }, WindowStart = new TimeOnly(1, 0), WindowEnd = new TimeOnly(5, 0) };
        var text = ScheduleCalculator.Describe(rule);
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.StartsWith("Full (copy-only)", text);
    }

    [Fact]
    public void Describe_includes_type_and_times()
    {
        var log = new ScheduleRule { Kind = ScheduleKind.EveryMinutes, Interval = 15, BackupType = BackupType.Log };
        Assert.Equal("Log every 15 minutes", ScheduleCalculator.Describe(log));
        var daily = new ScheduleRule { Kind = ScheduleKind.Daily, CopyOnly = false, TimesOfDay = new() { new TimeOnly(20, 0), new TimeOnly(8, 0) } };
        Assert.Equal("Full daily at 08:00, 20:00", ScheduleCalculator.Describe(daily));
        var monthly = new ScheduleRule { Kind = ScheduleKind.Monthly, BackupType = BackupType.Differential, DaysOfMonth = new() { 0 } };
        Assert.Contains("last", ScheduleCalculator.Describe(monthly));
    }
}
