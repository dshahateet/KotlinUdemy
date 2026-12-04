namespace SkyNova.App.ViewModels.Pages;

public sealed class CalendarEntry(ScheduleOccurrence o)
{
    public ScheduleOccurrence Occurrence { get; } = o;
    public DateTime Local => o.WhenUtc.ToLocalTime().DateTime;
    public string Time => Local.ToString("t", LocalizationService.CurrentCulture);
    public string PlanName => o.PlanName;
    public BackupType BackupType => o.BackupType;
    public string TypeText => o.BackupType == BackupType.Full && o.CopyOnly ? Loc.T("Schedule.FullCopyOnly") : Loc.Enum(o.BackupType);
    public string Summary => $"{Time} · {PlanName}";
    public string Detail => Loc.F("Calendar.EntryDetail", TypeText, o.DatabaseCount);
}

public sealed partial class CalendarDay : ObservableObject
{
    public CalendarDay(DateTime date, bool inMonth, IEnumerable<CalendarEntry> entries)
    {
        Date = date;
        InMonth = inMonth;
        Entries = entries.OrderBy(e => e.Local).ToList();
    }

    public DateTime Date { get; }
    public bool InMonth { get; }
    public bool IsToday => Date == DateTime.Today;
    public string DayNumber => Date.Day.ToString(LocalizationService.CurrentCulture);
    public string Header => Date.ToString("ddd d", LocalizationService.CurrentCulture);
    public List<CalendarEntry> Entries { get; }
    public IEnumerable<CalendarEntry> Visible => Entries.Take(4);
    public bool HasMore => Entries.Count > 4;
    public string MoreText => Loc.F("Calendar.More", Entries.Count - 4);
    public int FullCount => Entries.Count(e => e.BackupType == BackupType.Full);
    public int DiffCount => Entries.Count(e => e.BackupType == BackupType.Differential);
    public int LogCount => Entries.Count(e => e.BackupType == BackupType.Log);
    [ObservableProperty] private bool _isSelected;
}

public sealed partial class CalendarViewModel : PageViewModel
{
    public CalendarViewModel(AppServices services) : base(services) { }

    public override string TitleKey => "Nav.Calendar";
    public override string Glyph => IconGlyph.Calendar;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PeriodTitle))] private DateTime _anchor = DateTime.Today;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PeriodTitle), nameof(IsWeek))] private bool _isMonth = true;
    public bool IsWeek => !IsMonth;
    [ObservableProperty] private List<Option<Guid?>> _planOptions = new();
    [ObservableProperty] private Guid? _planFilter;
    public ObservableCollection<CalendarDay> Days { get; } = new();
    public List<string> DayNames { get; private set; } = new();
    [ObservableProperty] private CalendarDay? _selectedDay;
    [ObservableProperty] private int _totalRuns;
    private Guid? _pendingPlan;

    public string PeriodTitle
    {
        get
        {
            var c = LocalizationService.CurrentCulture;
            if (IsMonth) return Anchor.ToString("Y", c);
            var start = StartOfWeek(Anchor);
            return $"{start.ToString("d MMM", c)} – {start.AddDays(6).ToString("d MMM yyyy", c)}";
        }
    }

    private static DateTime StartOfWeek(DateTime d)
    {
        var first = LocalizationService.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        var diff = ((int)d.DayOfWeek - (int)first + 7) % 7;
        return d.Date.AddDays(-diff);
    }

    public void FocusPlan(Guid planId)
    {
        _pendingPlan = planId;
        if (PlanOptions.Any(p => p.Value == planId)) PlanFilter = planId;
    }

    partial void OnPlanFilterChanged(Guid? value) { if (HasLoaded && !IsLoading) _ = RefreshAsync(); }
    partial void OnIsMonthChanged(bool value) => _ = RefreshAsync();

    partial void OnSelectedDayChanged(CalendarDay? oldValue, CalendarDay? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    protected override async Task LoadAsync()
    {
        var c = LocalizationService.CurrentCulture;
        var first = c.DateTimeFormat.FirstDayOfWeek;
        DayNames = Enumerable.Range(0, 7).Select(i => c.DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)(((int)first + i) % 7))).ToList();
        OnPropertyChanged(nameof(DayNames));
        OnPropertyChanged(nameof(PeriodTitle));

        DateTime start, end;
        if (IsMonth)
        {
            var monthStart = new DateTime(Anchor.Year, Anchor.Month, 1);
            start = StartOfWeek(monthStart);
            end = start.AddDays(42);
        }
        else
        {
            start = StartOfWeek(Anchor);
            end = start.AddDays(7);
        }

        var plans = await Api.GetPlansAsync();
        var opts = new List<Option<Guid?>> { new(null, Loc.T("Calendar.AllPlans")) };
        opts.AddRange(plans.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).Select(p => new Option<Guid?>(p.Id, p.Name)));
        var keep = _pendingPlan ?? PlanFilter;
        _pendingPlan = null;
        PlanOptions = opts;
        if (keep is not null && opts.Any(o => o.Value == keep)) _planFilter = keep;
        else _planFilter = null;
        OnPropertyChanged(nameof(PlanFilter));

        var fromUtc = new DateTimeOffset(start, TimeZoneInfo.Local.GetUtcOffset(start)).ToUniversalTime();
        var toUtc = new DateTimeOffset(end, TimeZoneInfo.Local.GetUtcOffset(end)).ToUniversalTime();
        var occ = await Api.GetCalendarAsync(fromUtc, toUtc, PlanFilter);
        var entries = occ.Select(o => new CalendarEntry(o)).ToList();
        var selectedDate = SelectedDay?.Date ?? DateTime.Today;
        Days.Clear();
        for (var d = start; d < end; d = d.AddDays(1))
        {
            var day = d;
            Days.Add(new CalendarDay(day, !IsMonth || day.Month == Anchor.Month, entries.Where(e => e.Local.Date == day)));
        }
        TotalRuns = entries.Count;
        SelectedDay = Days.FirstOrDefault(x => x.Date == selectedDate) ?? Days.FirstOrDefault(x => x.InMonth);
        IsEmpty = false;
    }

    [RelayCommand]
    private Task PreviousAsync()
    {
        Anchor = IsMonth ? Anchor.AddMonths(-1) : Anchor.AddDays(-7);
        return RefreshAsync();
    }

    [RelayCommand]
    private Task NextAsync()
    {
        Anchor = IsMonth ? Anchor.AddMonths(1) : Anchor.AddDays(7);
        return RefreshAsync();
    }

    [RelayCommand]
    private Task TodayAsync()
    {
        Anchor = DateTime.Today;
        SelectedDay = null;
        return RefreshAsync();
    }

    [RelayCommand]
    private void SelectDay(CalendarDay? day)
    {
        if (day is not null) SelectedDay = day;
    }

    [RelayCommand]
    private void SetMode(string? mode) => IsMonth = mode != "week";
}
