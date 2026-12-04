namespace SkyNova.App.ViewModels.Wizards;

/// <summary>One step of a wizard (shown in the step rail).</summary>
public sealed partial class WizardStep(int index, string titleKey) : ObservableObject
{
    public int Index { get; } = index;
    public int Number => Index + 1;
    public string TitleKey { get; } = titleKey;
    public string Title => Loc.T(TitleKey);
    [ObservableProperty] private bool _isCurrent;
    [ObservableProperty] private bool _isDone;
}

/// <summary>Editable schedule rule.</summary>
public sealed partial class ScheduleRuleItem : ObservableObject
{
    private readonly Action _changed;

    public ScheduleRuleItem(ScheduleRule rule, Action changed)
    {
        _changed = changed;
        Id = rule.Id;
        _label = rule.Label;
        _kind = rule.Kind;
        _backupType = rule.BackupType;
        _copyOnly = rule.CopyOnly;
        _timesText = string.Join(", ", rule.TimesOfDay.OrderBy(t => t).Select(t => t.ToString("HH:mm", CultureInfo.InvariantCulture)));
        _daysOfMonthText = string.Join(", ", rule.DaysOfMonth.Select(d => d.ToString(CultureInfo.InvariantCulture)));
        _interval = rule.Interval;
        _windowStartText = rule.WindowStart?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
        _windowEndText = rule.WindowEnd?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
        _enabled = rule.Enabled;
        StartDate = rule.StartDate?.ToDateTime(TimeOnly.MinValue);
        EndDate = rule.EndDate?.ToDateTime(TimeOnly.MinValue);
        var first = LocalizationService.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        Days = Enumerable.Range(0, 7).Select(i => (DayOfWeek)(((int)first + i) % 7))
            .Select(d => new Selectable<DayOfWeek>(d, ScheduleText.Day(d), rule.DaysOfWeek.Contains(d))).ToList();
        foreach (var d in Days) d.PropertyChanged += (_, _) => Changed();
    }

    public Guid Id { get; }
    public List<Option<ScheduleKind>> Kinds { get; } = Options.ForEnum<ScheduleKind>();
    public List<Option<BackupType>> Types { get; } = Options.ForEnum<BackupType>();
    public List<Selectable<DayOfWeek>> Days { get; }

    [ObservableProperty] private string? _label;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UsesTimes), nameof(UsesDays), nameof(UsesDaysOfMonth), nameof(UsesInterval))] private ScheduleKind _kind;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CopyOnlyApplies))] private BackupType _backupType;
    [ObservableProperty] private bool _copyOnly;
    [ObservableProperty] private string _timesText;
    [ObservableProperty] private string _daysOfMonthText;
    [ObservableProperty] private int _interval;
    [ObservableProperty] private string _windowStartText;
    [ObservableProperty] private string _windowEndText;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private DateTime? _startDate;
    [ObservableProperty] private DateTime? _endDate;

    public bool UsesTimes => Kind is ScheduleKind.Daily or ScheduleKind.Weekly or ScheduleKind.Monthly;
    public bool UsesDays => Kind is ScheduleKind.Daily or ScheduleKind.Weekly or ScheduleKind.EveryHours or ScheduleKind.EveryMinutes;
    public bool UsesDaysOfMonth => Kind == ScheduleKind.Monthly;
    public bool UsesInterval => Kind is ScheduleKind.EveryMinutes or ScheduleKind.EveryHours;
    public bool CopyOnlyApplies => BackupType != BackupType.Differential;

    /// <summary>True when this rule would affect existing log chains or differential bases.</summary>
    public bool AffectsChains => Enabled && (BackupType is BackupType.Log or BackupType.Differential || (BackupType == BackupType.Full && !CopyOnly));

    public string Summary => TryBuild(out var r, out _) ? ScheduleText.Describe(r!) : Loc.T("Schedule.Invalid");

    partial void OnBackupTypeChanged(BackupType value)
    {
        if (value == BackupType.Differential) CopyOnly = false;
        if (value == BackupType.Log) CopyOnly = false;
        Changed();
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not (nameof(Summary) or nameof(AffectsChains))) Changed();
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(AffectsChains));
        _changed();
    }

    private static bool TryParseTime(string text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text.Trim(), new[] { "H:mm", "HH:mm", "H", "HH" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    public bool TryBuild(out ScheduleRule? rule, out string? error)
    {
        rule = null;
        error = null;
        var r = new ScheduleRule
        {
            Id = Id, Label = string.IsNullOrWhiteSpace(Label) ? null : Label.Trim(), Kind = Kind, BackupType = BackupType,
            CopyOnly = CopyOnlyApplies && CopyOnly, Enabled = Enabled, Interval = Interval,
            StartDate = StartDate is { } sd ? DateOnly.FromDateTime(sd) : null,
            EndDate = EndDate is { } ed ? DateOnly.FromDateTime(ed) : null,
            TimesOfDay = new(), DaysOfWeek = Days.Where(d => d.IsSelected).Select(d => d.Value).ToList(), DaysOfMonth = new(),
        };
        if (UsesTimes)
        {
            foreach (var part in (TimesText ?? "").Split(new[] { ',', ';', ' ', '،' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!TryParseTime(part, out var t)) { error = Loc.F("Schedule.BadTime", part); return false; }
                if (!r.TimesOfDay.Contains(t)) r.TimesOfDay.Add(t);
            }
            if (r.TimesOfDay.Count == 0) { error = Loc.T("Schedule.NeedTime"); return false; }
        }
        if (Kind == ScheduleKind.Weekly && r.DaysOfWeek.Count == 0) { error = Loc.T("Schedule.NeedDay"); return false; }
        if (UsesDaysOfMonth)
        {
            foreach (var part in (DaysOfMonthText ?? "").Split(new[] { ',', ';', ' ', '،' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) || d < 0 || d > 31) { error = Loc.F("Schedule.BadDayOfMonth", part); return false; }
                if (!r.DaysOfMonth.Contains(d)) r.DaysOfMonth.Add(d);
            }
            if (r.DaysOfMonth.Count == 0) { error = Loc.T("Schedule.NeedDayOfMonth"); return false; }
        }
        if (UsesInterval)
        {
            var max = Kind == ScheduleKind.EveryMinutes ? 1440 : 168;
            if (Interval < 1 || Interval > max) { error = Loc.F("Schedule.BadInterval", 1, max); return false; }
            if (!string.IsNullOrWhiteSpace(WindowStartText))
            {
                if (!TryParseTime(WindowStartText, out var ws)) { error = Loc.F("Schedule.BadTime", WindowStartText); return false; }
                r.WindowStart = ws;
            }
            if (!string.IsNullOrWhiteSpace(WindowEndText))
            {
                if (!TryParseTime(WindowEndText, out var we)) { error = Loc.F("Schedule.BadTime", WindowEndText); return false; }
                r.WindowEnd = we;
            }
        }
        if (r.StartDate is { } s && r.EndDate is { } e && e < s) { error = Loc.T("Schedule.BadDates"); return false; }
        rule = r;
        return true;
    }
}

/// <summary>Server selection with its database checklist.</summary>
public sealed partial class PlanServerItem : ObservableObject
{
    private readonly Action _changed;

    public PlanServerItem(ServerRow row, IEnumerable<DatabaseRow> databases, PlanTarget? target, Action changed)
    {
        _changed = changed;
        Row = row;
        _isSelected = target is not null;
        _allUserDatabases = target?.AllUserDatabases ?? true;
        _includeSystemDatabases = target?.IncludeSystemDatabases ?? false;
        _autoIncludeNew = target?.AutoIncludeNewDatabases ?? true;
        Databases = databases.OrderBy(d => d.Info.IsSystem).ThenBy(d => d.Info.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(d => new PlanDatabaseItem(d, target)).ToList();
        foreach (var d in Databases) d.PropertyChanged += (_, _) => _changed();
    }

    public ServerRow Row { get; }
    public Guid Id => Row.Server.Id;
    public string Name => Options.ServerName(Row.Server);
    public string Address => Row.Server.DataSource;
    public object Status => Row.Snapshot?.Status ?? ServerStatus.Unknown;
    public List<PlanDatabaseItem> Databases { get; }
    public bool HasDatabases => Databases.Count > 0;

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ExplicitSelection))] private bool _allUserDatabases;
    [ObservableProperty] private bool _includeSystemDatabases;
    [ObservableProperty] private bool _autoIncludeNew;
    public bool ExplicitSelection => !AllUserDatabases;

    partial void OnIsSelectedChanged(bool value) => _changed();
    partial void OnAllUserDatabasesChanged(bool value) => _changed();
    partial void OnIncludeSystemDatabasesChanged(bool value) => _changed();

    public int EffectiveCount => !IsSelected ? 0 : AllUserDatabases
        ? Databases.Count(d => (!d.IsSystem || IncludeSystemDatabases) && !d.IsExcluded)
        : Databases.Count(d => d.IsIncluded);

    public PlanTarget Build() => new()
    {
        ServerId = Id,
        AllUserDatabases = AllUserDatabases,
        IncludeSystemDatabases = IncludeSystemDatabases,
        AutoIncludeNewDatabases = AutoIncludeNew,
        IncludedDatabases = AllUserDatabases ? new() : Databases.Where(d => d.IsIncluded).Select(d => d.Name).ToList(),
        ExcludedDatabases = AllUserDatabases ? Databases.Where(d => d.IsExcluded).Select(d => d.Name).ToList() : new(),
    };
}

public sealed partial class PlanDatabaseItem : ObservableObject
{
    public PlanDatabaseItem(DatabaseRow row, PlanTarget? target)
    {
        Row = row;
        _isIncluded = target?.IncludedDatabases.Contains(row.Info.Name, StringComparer.OrdinalIgnoreCase) ?? false;
        _isExcluded = target?.ExcludedDatabases.Contains(row.Info.Name, StringComparer.OrdinalIgnoreCase) ?? false;
    }

    public DatabaseRow Row { get; }
    public string Name => Row.Info.Name;
    public bool IsSystem => Row.Info.IsSystem;
    public string RecoveryModel => Row.Info.RecoveryModel;
    public long SizeBytes => Row.Info.TotalSizeBytes;
    [ObservableProperty] private bool _isIncluded;
    [ObservableProperty] private bool _isExcluded;
}

public sealed partial class PlanDestinationItem : ObservableObject
{
    private readonly Action _changed;

    public PlanDestinationItem(StorageDestination d, PlanDestination? existing, Action changed)
    {
        _changed = changed;
        Destination = d;
        _isSelected = existing is not null;
        _role = existing?.Role ?? DestinationRole.Required;
        _isPrimary = existing?.IsPrimary ?? false;
    }

    public StorageDestination Destination { get; }
    public Guid Id => Destination.Id;
    public string Name => Destination.Name;
    public DestinationKind Kind => Destination.Kind;
    public string Location => Destination.Kind is DestinationKind.GoogleDrive or DestinationKind.OneDrive
        ? Destination.RemoteFolderPath ?? Format.Dash : Destination.RootPath ?? Destination.VolumeLabel ?? Format.Dash;
    public List<Option<DestinationRole>> Roles { get; } = Options.ForEnum<DestinationRole>();
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private DestinationRole _role;
    [ObservableProperty] private bool _isPrimary;

    partial void OnIsSelectedChanged(bool value) => _changed();
    partial void OnIsPrimaryChanged(bool value) => _changed();
    partial void OnRoleChanged(DestinationRole value) => _changed();
}
