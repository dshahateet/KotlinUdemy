using SkyNova.Core.Model;

namespace SkyNova.Core.Scheduling;

/// <summary>
/// Pure schedule math. All rules are expressed in the plan's local time zone and converted to UTC.
/// DST: a local time that does not exist (spring forward gap) runs at the first valid instant after the gap;
/// an ambiguous local time (fall back) runs once, at its first (daylight) occurrence.
/// </summary>
public static class ScheduleCalculator
{
    public static TimeZoneInfo ResolveTimeZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Local;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Local; }
        catch (InvalidTimeZoneException) { return TimeZoneInfo.Local; }
    }

    /// <summary>Next occurrence strictly after <paramref name="afterUtc"/>, or null if the rule has ended.</summary>
    public static DateTimeOffset? GetNextOccurrence(ScheduleRule rule, DateTimeOffset afterUtc, TimeZoneInfo tz)
    {
        if (!rule.Enabled) return null;
        return rule.Kind switch
        {
            ScheduleKind.EveryMinutes => NextInterval(rule, afterUtc, tz, TimeSpan.FromMinutes(Math.Max(1, rule.Interval))),
            ScheduleKind.EveryHours => NextInterval(rule, afterUtc, tz, TimeSpan.FromHours(Math.Max(1, rule.Interval))),
            _ => NextCalendar(rule, afterUtc, tz),
        };
    }

    /// <summary>All occurrences in (fromUtc, toUtc], capped by <paramref name="max"/>.</summary>
    public static IReadOnlyList<DateTimeOffset> GetOccurrences(ScheduleRule rule, DateTimeOffset fromUtc, DateTimeOffset toUtc, TimeZoneInfo tz, int max = 2000)
    {
        var list = new List<DateTimeOffset>();
        var cursor = fromUtc;
        while (list.Count < max)
        {
            var next = GetNextOccurrence(rule, cursor, tz);
            if (next is null || next > toUtc) break;
            list.Add(next.Value);
            cursor = next.Value;
        }
        return list;
    }

    private static DateTimeOffset? NextCalendar(ScheduleRule rule, DateTimeOffset afterUtc, TimeZoneInfo tz)
    {
        var times = rule.TimesOfDay.Count == 0 ? new List<TimeOnly> { new(0, 0) } : rule.TimesOfDay.Distinct().OrderBy(t => t).ToList();
        var localAfter = TimeZoneInfo.ConvertTime(afterUtc, tz);
        var day = DateOnly.FromDateTime(localAfter.DateTime).AddDays(-1); // DST shifts can move an instant to the previous local day
        // Search up to ~13 months ahead (monthly rules on day 31 etc.).
        for (var i = 0; i < 400; i++, day = day.AddDays(1))
        {
            if (rule.EndDate is { } end && day > end) return null;
            if (rule.StartDate is { } start && day < start) continue;
            if (!DayMatches(rule, day)) continue;
            foreach (var t in times)
            {
                var utc = ToUtc(day.ToDateTime(t), tz);
                if (utc > afterUtc) return utc;
            }
        }
        return null;
    }

    private static bool DayMatches(ScheduleRule rule, DateOnly day) => rule.Kind switch
    {
        ScheduleKind.Daily => rule.DaysOfWeek.Count == 0 || rule.DaysOfWeek.Contains(day.DayOfWeek),
        ScheduleKind.Weekly => rule.DaysOfWeek.Count == 0 ? day.DayOfWeek == DayOfWeek.Sunday : rule.DaysOfWeek.Contains(day.DayOfWeek),
        ScheduleKind.Monthly => (rule.DaysOfMonth.Count == 0 ? new List<int> { 1 } : rule.DaysOfMonth).Any(d =>
        {
            var dim = DateTime.DaysInMonth(day.Year, day.Month);
            // 0 = last day; days beyond the month length clamp to the last day (e.g. 31 in February).
            return d <= 0 || d > dim ? day.Day == dim : day.Day == d;
        }),
        _ => true,
    };

    /// <summary>
    /// Interval schedules are anchored to local midnight of each day (so "every 15 minutes" fires at :00/:15/:30/:45),
    /// optionally constrained to a daily window and day-of-week filter.
    /// </summary>
    private static DateTimeOffset? NextInterval(ScheduleRule rule, DateTimeOffset afterUtc, TimeZoneInfo tz, TimeSpan step)
    {
        var localAfter = TimeZoneInfo.ConvertTime(afterUtc, tz);
        var day = DateOnly.FromDateTime(localAfter.DateTime).AddDays(-1);
        for (var i = 0; i < 400; i++, day = day.AddDays(1))
        {
            if (rule.EndDate is { } end && day > end) return null;
            if (rule.StartDate is { } start && day < start) continue;
            if (rule.DaysOfWeek.Count > 0 && !rule.DaysOfWeek.Contains(day.DayOfWeek)) continue;

            var windowStart = rule.WindowStart ?? new TimeOnly(0, 0);
            var windowEnd = rule.WindowEnd ?? new TimeOnly(23, 59, 59);
            var dayStart = day.ToDateTime(TimeOnly.MinValue);
            // A window whose end is before its start crosses midnight (e.g. 22:00-02:00): it covers both ends of the day.
            var overnight = windowEnd < windowStart;
            // Walk the step grid from midnight. Interval rules measure elapsed time: in the repeated fall-back hour each local
            // time exists twice and both instants run, so a 15-minute log schedule never leaves a 75-minute gap; instants
            // that collapse together in a spring-forward gap run once. (Fixed daily times always fire once.)
            var instants = new SortedSet<DateTimeOffset>();
            for (var t = dayStart; t.Date == dayStart.Date; t += step)
            {
                var tod = TimeOnly.FromDateTime(t);
                if (overnight ? tod < windowStart && tod > windowEnd : tod < windowStart || tod > windowEnd) continue;
                foreach (var utc in IntervalInstants(t, tz)) instants.Add(utc);
            }
            foreach (var utc in instants)
                if (utc > afterUtc) return utc;
        }
        return null;
    }

    private static IEnumerable<DateTimeOffset> IntervalInstants(DateTime local, TimeZoneInfo tz)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (tz.IsAmbiguousTime(local))
        {
            foreach (var o in tz.GetAmbiguousTimeOffsets(local).OrderByDescending(o => o)) yield return new DateTimeOffset(local, o).ToUniversalTime();
            yield break;
        }
        yield return ToUtc(local, tz);
    }

    public static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo tz)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(local))
        {
            // Move forward minute by minute until we leave the gap (gaps are at most a few hours).
            var probe = local;
            for (var i = 0; i < 24 * 60 && tz.IsInvalidTime(probe); i++) probe = probe.AddMinutes(1);
            local = probe;
        }
        if (tz.IsAmbiguousTime(local))
        {
            // Earliest instant = the larger offset (daylight time).
            var offsets = tz.GetAmbiguousTimeOffsets(local);
            var offset = offsets.Max();
            return new DateTimeOffset(local, offset).ToUniversalTime();
        }
        return new DateTimeOffset(local, tz.GetUtcOffset(local)).ToUniversalTime();
    }

    public static bool IsInsideWindow(MaintenanceWindow? window, DateTimeOffset utc, TimeZoneInfo tz)
    {
        if (window is null) return true;
        var local = TimeZoneInfo.ConvertTime(utc, tz);
        var t = TimeOnly.FromDateTime(local.DateTime);
        var dow = local.DayOfWeek;
        bool inTime;
        if (window.Start <= window.End) inTime = t >= window.Start && t <= window.End;
        else
        {
            // overnight window e.g. 22:00-05:00: the day filter applies to the day the window started
            inTime = t >= window.Start || t <= window.End;
            if (t <= window.End) dow = local.AddDays(-1).DayOfWeek;
        }
        return inTime && (window.Days.Count == 0 || window.Days.Contains(dow));
    }

    /// <summary>Human readable description used by the UI and reports.</summary>
    public static string Describe(ScheduleRule r)
    {
        var type = r.BackupType switch { BackupType.Full => r.CopyOnly ? "Full (copy-only)" : "Full", BackupType.Differential => "Differential", _ => "Log" };
        string when = r.Kind switch
        {
            ScheduleKind.Daily => $"daily at {string.Join(", ", r.TimesOfDay.OrderBy(t => t).Select(t => t.ToString("HH:mm")))}"
                                  + (r.DaysOfWeek.Count > 0 ? $" on {string.Join(", ", r.DaysOfWeek.Select(d => d.ToString()[..3]))}" : ""),
            ScheduleKind.Weekly => $"weekly on {string.Join(", ", (r.DaysOfWeek.Count == 0 ? new List<DayOfWeek> { DayOfWeek.Sunday } : r.DaysOfWeek).Select(d => d.ToString()[..3]))} at {string.Join(", ", r.TimesOfDay.Select(t => t.ToString("HH:mm")))}",
            ScheduleKind.Monthly => $"monthly on day {string.Join(", ", (r.DaysOfMonth.Count == 0 ? new List<int> { 1 } : r.DaysOfMonth).Select(d => d == 0 ? "last" : d.ToString()))} at {string.Join(", ", r.TimesOfDay.Select(t => t.ToString("HH:mm")))}",
            ScheduleKind.EveryMinutes => $"every {r.Interval} minutes" + WindowText(r),
            ScheduleKind.EveryHours => $"every {r.Interval} hours" + WindowText(r),
            _ => r.Kind.ToString(),
        };
        return $"{type} {when}";
    }

    private static string WindowText(ScheduleRule r) =>
        r.WindowStart is null && r.WindowEnd is null ? "" : $" between {r.WindowStart:HH\\:mm} and {r.WindowEnd:HH\\:mm}";
}
