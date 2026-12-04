using SkyNova.App.ViewModels.Dialogs;

namespace SkyNova.App.ViewModels.Pages;

public sealed class DatabaseItem(DatabaseRow row)
{
    public DatabaseRow Row { get; } = row;
    public DatabaseInfo Info => Row.Info;
    public string Name => Row.Info.Name;
    public string Server => Row.ServerDisplayName;
    public Guid ServerId => Row.Info.ServerId;
    public string State => Row.Info.State;
    public string RecoveryModel => Row.Info.RecoveryModel;
    public long SizeBytes => Row.Info.TotalSizeBytes;
    public DateTimeOffset? LastFull => Row.Info.LastFullBackupUtc;
    public DateTimeOffset? LastDiff => Row.Info.LastDiffBackupUtc;
    public DateTimeOffset? LastLog => Row.Info.LastLogBackupUtc;
    public DateTimeOffset? LastSkyNova => Row.LastSkyNovaBackupUtc;
    public DateTimeOffset? LastVerified => Row.LastVerifiedBackupUtc;
    public DateTimeOffset? NextScheduled => Row.NextScheduledUtc;
    public string Plans => Row.PlanNames.Count == 0 ? Format.Dash : string.Join(", ", Row.PlanNames);
    public ProtectionStatus Protection => Row.Protection;
    public string? ProtectionDetail => Row.ProtectionDetail;
    public bool BackupEnabled => Row.Settings.BackupEnabled;
    public bool IsSystem => Row.Info.IsSystem;
    public bool ExistsOnServer => Row.Info.ExistsOnServer;
    public string Flags
    {
        get
        {
            var f = new List<string>();
            if (Row.Info.IsSystem) f.Add(Loc.T("Databases.FlagSystem"));
            if (Row.Info.IsReadOnly) f.Add(Loc.T("Databases.FlagReadOnly"));
            if (Row.Info.IsInAvailabilityGroup) f.Add(Loc.T("Databases.FlagAg"));
            if (Row.Info.HasEncryptionKeyTde) f.Add(Loc.T("Databases.FlagTde"));
            if (!Row.Info.ExistsOnServer) f.Add(Loc.T("Databases.FlagMissing"));
            return string.Join(" · ", f);
        }
    }
}

public sealed partial class DatabasesViewModel : PageViewModel
{
    private List<DatabaseItem> _all = new();
    private Guid? _pendingServerFilter;
    private bool _suppressReload;

    public DatabasesViewModel(AppServices services) : base(services) { }

    public override string TitleKey => "Nav.Databases";
    public override string Glyph => IconGlyph.Database;
    public override bool SupportsSearch => true;

    public ObservableCollection<DatabaseItem> Items { get; } = new();
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(BackupNowCommand), nameof(ToggleBackupCommand), nameof(AssignPlanCommand))]
    private DatabaseItem? _selected;

    [ObservableProperty] private List<Option<Guid?>> _serverOptions = new();
    [ObservableProperty] private Guid? _serverFilter;
    public List<Option<ProtectionStatus?>> ProtectionOptions { get; private set; } = Options.ForEnumWithAll<ProtectionStatus>();
    [ObservableProperty] private ProtectionStatus? _protectionFilter;
    [ObservableProperty] private bool _showSystem = true;

    [ObservableProperty] private int _protectedCount;
    [ObservableProperty] private int _atRiskCount;
    [ObservableProperty] private int _unprotectedCount;
    [ObservableProperty] private int _excludedCount;

    public List<BackupPlan> Plans { get; private set; } = new();

    partial void OnServerFilterChanged(Guid? value) => ApplyFilter();
    partial void OnProtectionFilterChanged(ProtectionStatus? value) => ApplyFilter();
    partial void OnShowSystemChanged(bool value) => ApplyFilter();

    /// <summary>Called by other pages (Servers → "Show databases").</summary>
    public void FilterServer(Guid serverId)
    {
        _pendingServerFilter = serverId;
        if (ServerOptions.Any(o => o.Value == serverId)) ServerFilter = serverId;
    }

    protected override async Task LoadAsync()
    {
        var serversTask = Api.GetServersAsync();
        var dbTask = Api.GetDatabasesAsync(null);
        var plansTask = Api.GetPlansAsync();
        await Task.WhenAll(serversTask, dbTask, plansTask);
        Plans = plansTask.Result.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var keep = _pendingServerFilter ?? ServerFilter;
        _pendingServerFilter = null;
        ServerOptions = Options.Servers(serversTask.Result);
        ProtectionOptions = Options.ForEnumWithAll<ProtectionStatus>();
        OnPropertyChanged(nameof(ProtectionOptions));
        _all = dbTask.Result.Select(r => new DatabaseItem(r))
            .OrderBy(d => d.Server, StringComparer.CurrentCultureIgnoreCase).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        ProtectedCount = _all.Count(d => d.Protection == ProtectionStatus.Protected);
        AtRiskCount = _all.Count(d => d.Protection is ProtectionStatus.AtRisk or ProtectionStatus.Failing);
        UnprotectedCount = _all.Count(d => d.Protection == ProtectionStatus.Unprotected);
        ExcludedCount = _all.Count(d => d.Protection == ProtectionStatus.Excluded);
        _suppressReload = true;
        ServerFilter = keep is not null && ServerOptions.Any(o => o.Value == keep) ? keep : null;
        _suppressReload = false;
        ApplyFilter();
    }

    protected override void ApplyFilter()
    {
        if (_suppressReload) return;
        var q = SearchText.Trim();
        (Guid ServerId, string Name)? selectedKey = Selected is null ? null : (Selected.ServerId, Selected.Name);
        Items.Clear();
        foreach (var d in _all)
        {
            if (ServerFilter is { } s && d.ServerId != s) continue;
            if (ProtectionFilter is { } p && d.Protection != p) continue;
            if (!ShowSystem && d.IsSystem) continue;
            if (q.Length > 0 && !d.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                && !d.Server.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                && !d.Plans.Contains(q, StringComparison.CurrentCultureIgnoreCase)) continue;
            Items.Add(d);
        }
        Selected = selectedKey is null ? null : Items.FirstOrDefault(i => i.ServerId == selectedKey.Value.ServerId && i.Name == selectedKey.Value.Name);
        IsEmpty = _all.Count == 0;
    }

    [RelayCommand]
    private void ClearFilters()
    {
        _suppressReload = true;
        ServerFilter = null;
        ProtectionFilter = null;
        ShowSystem = true;
        _suppressReload = false;
        SearchText = "";
        ApplyFilter();
    }

    private bool CanAct(DatabaseItem? item) => (item ?? Selected) is not null;

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task BackupNowAsync(DatabaseItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        var dlg = new BackupNowDialogViewModel(S, item, Plans);
        if (await S.Dialogs.ShowAsync(dlg) && dlg.StartedJobId is { } id)
        {
            S.Toasts.Success(Loc.T("BackupNow.Started"), Loc.F("BackupNow.StartedBody", item.Name, id.ToString("N")[..8]));
        }
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task ToggleBackupAsync(DatabaseItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        var enable = !item.BackupEnabled;
        if (!enable && !await ConfirmAsync("Databases.ExcludeTitle", Loc.F("Databases.ExcludeBody", item.Name), danger: false, confirmKey: "Databases.Exclude"))
            return;
        var settings = new DatabaseSettings
        {
            ServerId = item.ServerId, DatabaseName = item.Name, BackupEnabled = enable,
            AssignedPlanId = item.Row.Settings.AssignedPlanId, Notes = item.Row.Settings.Notes,
        };
        if (await RunAsync(() => Api.SaveDatabaseSettingsAsync(settings), enable ? "Databases.Included" : "Databases.Excluded"))
            await RefreshAsync();
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task AssignPlanAsync(DatabaseItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        var dlg = new AssignPlanDialogViewModel(item, Plans);
        if (!await S.Dialogs.ShowAsync(dlg)) return;
        var settings = new DatabaseSettings
        {
            ServerId = item.ServerId, DatabaseName = item.Name, BackupEnabled = item.Row.Settings.BackupEnabled,
            AssignedPlanId = dlg.SelectedPlan?.Value, Notes = dlg.Notes,
        };
        if (await RunAsync(() => Api.SaveDatabaseSettingsAsync(settings), "Databases.PlanAssigned")) await RefreshAsync();
    }

    [RelayCommand]
    private void OpenRestore(DatabaseItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        var page = S.Navigation.NavigateTo<RestoreViewModel>();
        page.Prefill(item.ServerId, item.Name);
    }

    [RelayCommand]
    private void OpenHistory(DatabaseItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        var page = S.Navigation.NavigateTo<HistoryViewModel>();
        page.SearchText = item.Name;
    }
}

/// <summary>Assigns a preferred plan and notes for a database.</summary>
public sealed partial class AssignPlanDialogViewModel : DialogViewModel
{
    public AssignPlanDialogViewModel(DatabaseItem item, IEnumerable<BackupPlan> plans)
    {
        Title = Loc.F("Databases.AssignPlanTitle", item.Name);
        PlanOptions = new List<Option<Guid?>> { new(null, Loc.T("Databases.NoPreferredPlan")) };
        PlanOptions.AddRange(plans.Select(p => new Option<Guid?>(p.Id, p.Name)));
        SelectedPlan = PlanOptions.FirstOrDefault(o => o.Value == item.Row.Settings.AssignedPlanId) ?? PlanOptions[0];
        Notes = item.Row.Settings.Notes;
    }

    public List<Option<Guid?>> PlanOptions { get; }
    [ObservableProperty] private Option<Guid?>? _selectedPlan;
    [ObservableProperty] private string? _notes;

    [RelayCommand]
    private void Confirm() => Close(true);
}

/// <summary>
/// Manual backup. Copy-only is the default for full backups; the operator must explicitly confirm before the request is sent.
/// </summary>
public sealed partial class BackupNowDialogViewModel : DialogViewModel
{
    private readonly AppServices _s;
    private readonly DatabaseItem _item;

    public BackupNowDialogViewModel(AppServices s, DatabaseItem item, IEnumerable<BackupPlan> plans)
    {
        _s = s;
        _item = item;
        Title = Loc.F("BackupNow.Title", item.Name);
        PlanOptions = new List<Option<Guid?>> { new(null, Loc.T("BackupNow.DefaultSettings")) };
        PlanOptions.AddRange(plans.Where(p => p.Enabled).Select(p => new Option<Guid?>(p.Id, p.Name)));
        var preferred = item.Row.Settings.AssignedPlanId;
        SelectedPlan = PlanOptions.FirstOrDefault(o => o.Value == preferred) ?? PlanOptions[0];
        UpdateWarnings();
    }

    public override double DialogWidth => 600;
    public string DatabaseName => _item.Name;
    public string ServerName => _item.Server;
    public string RecoveryModel => _item.RecoveryModel;
    public string SizeText => Format.Bytes(_item.SizeBytes);
    public List<Option<BackupType>> Types { get; } = Options.ForEnum<BackupType>();
    public List<Option<Guid?>> PlanOptions { get; }

    [ObservableProperty] private Option<Guid?>? _selectedPlan;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsFull), nameof(CopyOnlyApplies))] private BackupType _backupType = BackupType.Full;
    [ObservableProperty] private bool _copyOnly = true;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartCommand))] private bool _confirmed;
    public ObservableCollection<string> Warnings { get; } = new();
    [ObservableProperty] private bool _hasWarnings;
    [ObservableProperty] private bool _isBlocked;

    public Guid? StartedJobId { get; private set; }
    public bool IsFull => BackupType == BackupType.Full;
    /// <summary>Copy-only applies to full and log backups (SQL Server ignores it for differentials).</summary>
    public bool CopyOnlyApplies => BackupType != BackupType.Differential;

    partial void OnBackupTypeChanged(BackupType value)
    {
        if (value == BackupType.Full) CopyOnly = true;
        else if (value == BackupType.Differential) CopyOnly = false;
        else CopyOnly = false;
        UpdateWarnings();
    }

    partial void OnCopyOnlyChanged(bool value) => UpdateWarnings();

    private void UpdateWarnings()
    {
        Warnings.Clear();
        IsBlocked = false;
        if (BackupType == BackupType.Log && string.Equals(_item.RecoveryModel, "SIMPLE", StringComparison.OrdinalIgnoreCase))
        {
            Warnings.Add(Loc.T("BackupNow.WarnLogSimple"));
            IsBlocked = true;
        }
        if (BackupType == BackupType.Differential)
        {
            Warnings.Add(_item.LastFull is null ? Loc.T("BackupNow.WarnDiffNoBase") : Loc.F("BackupNow.WarnDiffBase", Format.DateTime(_item.LastFull)));
            if (_item.LastFull is null) IsBlocked = true;
        }
        if (BackupType == BackupType.Log && _item.LastFull is null)
            Warnings.Add(Loc.T("BackupNow.WarnLogNoFull"));
        if (!CopyOnly && BackupType != BackupType.Differential)
            Warnings.Add(Loc.T(BackupType == BackupType.Log ? "BackupNow.WarnLogChain" : "BackupNow.WarnNotCopyOnly"));
        if (BackupType == BackupType.Differential)
            Warnings.Add(Loc.T("BackupNow.WarnDiffChain"));
        HasWarnings = Warnings.Count > 0;
        StartCommand.NotifyCanExecuteChanged();
    }

    private bool CanStart() => Confirmed && !IsBlocked && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        IsBusy = true;
        StartCommand.NotifyCanExecuteChanged();
        try
        {
            StartedJobId = await _s.Gateway.Api.BackupNowAsync(new BackupNowRequest
            {
                ServerId = _item.ServerId,
                DatabaseName = _item.Name,
                BackupType = BackupType,
                CopyOnly = CopyOnlyApplies && CopyOnly,
                PlanId = SelectedPlan?.Value,
                Confirmed = true,
            });
            IsBusy = false;
            Close(true);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            StartCommand.NotifyCanExecuteChanged();
            await _s.Dialogs.ErrorAsync(ex, Loc.T("BackupNow.Failed"));
        }
    }
}
