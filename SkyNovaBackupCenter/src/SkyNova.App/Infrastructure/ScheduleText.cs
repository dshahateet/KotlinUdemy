namespace SkyNova.App.Infrastructure;

/// <summary>Localized, human-readable schedule descriptions (the Core describer is English-only).</summary>
public static class ScheduleText
{
    private static CultureInfo C => LocalizationService.CurrentCulture;

    public static string Day(DayOfWeek d) => C.DateTimeFormat.GetAbbreviatedDayName(d);

    public static string Describe(ScheduleRule r)
    {
        var type = r.BackupType == BackupType.Full && r.CopyOnly ? Loc.T("Schedule.FullCopyOnly") : Loc.Enum(r.BackupType);
        var times = string.Join(", ", r.TimesOfDay.OrderBy(t => t).Select(t => t.ToString("HH:mm", CultureInfo.InvariantCulture)));
        string when = r.Kind switch
        {
            ScheduleKind.Daily => Loc.F("Schedule.DailyAt", times) + (r.DaysOfWeek.Count > 0 ? " · " + string.Join(", ", r.DaysOfWeek.Select(Day)) : ""),
            ScheduleKind.Weekly => Loc.F("Schedule.WeeklyOn", string.Join(", ", (r.DaysOfWeek.Count == 0 ? new List<DayOfWeek> { DayOfWeek.Sunday } : r.DaysOfWeek).Select(Day)), times),
            ScheduleKind.Monthly => Loc.F("Schedule.MonthlyOn", string.Join(", ", (r.DaysOfMonth.Count == 0 ? new List<int> { 1 } : r.DaysOfMonth).Select(d => d == 0 ? Loc.T("Schedule.LastDay") : d.ToString(C))), times),
            ScheduleKind.EveryMinutes => Loc.F("Schedule.EveryMinutes", r.Interval) + Window(r),
            ScheduleKind.EveryHours => Loc.F("Schedule.EveryHours", r.Interval) + Window(r),
            _ => r.Kind.ToString(),
        };
        var text = $"{type} · {when}";
        if (!r.Enabled) text += " · " + Loc.T("Common.Disabled");
        return text;
    }

    private static string Window(ScheduleRule r) =>
        r.WindowStart is null && r.WindowEnd is null ? "" :
        " · " + Loc.F("Schedule.Between", r.WindowStart?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "00:00", r.WindowEnd?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "23:59");
}
