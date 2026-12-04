using SkyNova.App.ViewModels.Dialogs;

namespace SkyNova.App.ViewModels.Pages;

public sealed class CatalogItem(BackupRecord r)
{
    public BackupRecord Record { get; } = r;
    public Guid Id => r.Id;
    public string DatabaseName => r.DatabaseName;
    public string ServerName => string.IsNullOrEmpty(r.InstanceName) ? r.ServerName : $"{r.ServerName}\\{r.InstanceName}";
    public BackupType BackupType => r.BackupType;
    public bool CopyOnly => r.CopyOnly;
    public DateTimeOffset End => r.EndUtc;
    public long DatabaseSize => r.DatabaseSizeBytes;
    public long FinalSize => r.FinalSizeBytes;
    public string FileName => r.FileName;
    public bool Locked => r.ManualLock || r.Protected;
    public bool Encrypted => r.ArchiveEncrypted || r.SqlEncrypted;
    public RestoreTestResult RestoreTest => r.RestoreTest;
    public bool Verified => r.Verification.HasFlag(BackupVerificationState.BackupVerified) || r.Verification.HasFlag(BackupVerificationState.ArchiveVerified);
    public int LocationCount => r.Locations.Count(l => l.DeletedUtc is null);
    public string TypeText => r.BackupType == BackupType.Full && r.CopyOnly ? Loc.T("Schedule.FullCopyOnly") : Loc.Enum(r.BackupType);
}

public sealed record RestoreFileMove(string LogicalName, string Type, string Original, string Target, long SizeBytes);

public sealed partial class RestoreViewModel : PageViewModel
{
    private List<ServerRow> _servers = new();
    private Guid? _pendingServer;
    private string? _pendingDatabase;
    private Guid? _pendingBackup;
    private Guid? _lastRestoreId;

    public RestoreViewModel(AppServices services) : base(services)
    {
        Gateway.RestoreChanged += OnRestoreChanged;
    }

    public override string TitleKey => "Nav.Restore";
    public override string Glyph => IconGlyph.Restore;
    public override bool SupportsSearch => true;

    // ---- source ----
    [ObservableProperty] private List<Option<Guid?>> _serverOptions = new();
    [ObservableProperty] private Guid? _sourceServer;
    [ObservableProperty] private string _databaseFilter = "";
    public ObservableCollection<CatalogItem> Catalog { get; } = new();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasBackup))] private CatalogItem? _selectedBackup;
    public bool HasBackup => SelectedBackup is not null;
    [ObservableProperty] private bool _usePointInTime;
    [ObservableProperty] private DateTime? _pitDate;
    [ObservableProperty] private string _pitTime = "";
    [ObservableProperty] private bool _isSearching;

    // ---- target ----
    [ObservableProperty] private List<Option<Guid>> _targetServers = new();
    [ObservableProperty] private Guid _targetServerId;
    [ObservableProperty] private string _targetDatabaseName = "";
    [ObservableProperty] private List<Option<Guid?>> _locationOptions = new();
    [ObservableProperty] private Guid? _preferredDestination;
    [ObservableProperty] private string? _dataFolder;
    [ObservableProperty] private string? _logFolder;
    [ObservableProperty] private bool _leaveRestoring;
    [ObservableProperty] private bool _overwriteExisting;
    [ObservableProperty] private bool _targetExists;

    // ---- analysis ----
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAnalysis), nameof(CanStart))] private RestoreAnalysis? _analysis;
    public bool HasAnalysis => Analysis is not null;
    public ObservableCollection<CatalogItem> Sequence { get; } = new();
    public ObservableCollection<RestoreFileMove> FileMoves { get; } = new();
    [ObservableProperty] private bool _isAnalyzing;
    [ObservableProperty] private string? _analysisError;
    [ObservableProperty] private string? _stagingText;
    [ObservableProperty] private bool _stagingOk;
    public bool CanStart => Analysis is { CanRestore: true } && !IsBusy;

    // ---- history ----
    public ObservableCollection<RestoreOperation> History { get; } = new();
    [ObservableProperty] private RestoreOperation? _current;

    /// <summary>Called from other pages to start from a database or a specific backup.</summary>
    public void Prefill(Guid serverId, string databaseName, Guid? backupId = null)
    {
        _pendingServer = serverId;
        _pendingDatabase = databaseName;
        _pendingBackup = backupId;
        if (HasLoaded && !IsLoading) _ = RefreshAsync();
    }

    partial void OnSelectedBackupChanged(CatalogItem? value)
    {
        Analysis = null;
        AnalysisError = null;
        Sequence.Clear();
        FileMoves.Clear();
        if (value is null) return;
        if (string.IsNullOrWhiteSpace(TargetDatabaseName) || Catalog.Any(c => c.DatabaseName == TargetDatabaseName)) TargetDatabaseName = value.DatabaseName;
        var opts = new List<Option<Guid?>> { new(null, Loc.T("Restore.AnyLocation")) };
        opts.AddRange(value.Record.Locations.Where(l => l.DeletedUtc is null)
            .Select(l => new Option<Guid?>(l.DestinationId, $"{Loc.Enum(l.Kind)} · {l.Path}")));
        LocationOptions = opts;
        PreferredDestination = null;
        if (value.Record.ServerId != Guid.Empty && TargetServers.Any(t => t.Value == value.Record.ServerId) && TargetServerId == Guid.Empty)
            TargetServerId = value.Record.ServerId;
        PitDate ??= value.End.LocalDateTime.Date;
    }

    partial void OnTargetServerIdChanged(Guid value) { Analysis = null; _ = CheckTargetExistsAsync(); }
    partial void OnTargetDatabaseNameChanged(string value) { Analysis = null; _ = CheckTargetExistsAsync(); }
    partial void OnDataFolderChanged(string? value) => BuildMoves();
    partial void OnLogFolderChanged(string? value) => BuildMoves();
    partial void OnUsePointInTimeChanged(bool value) => Analysis = null;
    partial void OnSourceServerChanged(Guid? value) { if (!IsLoading && HasLoaded) _ = SearchAsync(); }

    protected override async Task LoadAsync()
    {
        _servers = await Api.GetServersAsync();
        ServerOptions = Options.Servers(_servers);
        TargetServers = _servers.OrderBy(s => Options.ServerName(s.Server), StringComparer.CurrentCultureIgnoreCase)
            .Select(s => new Option<Guid>(s.Server.Id, Options.ServerName(s.Server))).ToList();
        if (_pendingServer is { } ps)
        {
            SourceServer = ServerOptions.Any(o => o.Value == ps) ? ps : null;
            DatabaseFilter = _pendingDatabase ?? "";
            TargetServerId = TargetServers.Any(t => t.Value == ps) ? ps : Guid.Empty;
            TargetDatabaseName = _pendingDatabase ?? "";
            _pendingServer = null;
        }
        await SearchCoreAsync();
        if (_pendingBackup is { } pb)
        {
            SelectedBackup = Catalog.FirstOrDefault(c => c.Id == pb) ?? SelectedBackup;
            _pendingBackup = null;
        }
        _pendingDatabase = null;
        await LoadHistoryAsync();
        IsEmpty = false;
    }

    private async Task LoadHistoryAsync()
    {
        var hist = await Api.GetRestoreHistoryAsync(50);
        History.Clear();
        foreach (var h in hist.OrderByDescending(h => h.StartedUtc)) History.Add(h);
        if (_lastRestoreId is { } id) Current = History.FirstOrDefault(h => h.Id == id);
    }

    protected override void ApplyFilter() => DatabaseFilter = SearchText;

    [RelayCommand]
    private async Task SearchAsync()
    {
        try { await SearchCoreAsync(); }
        catch (Exception ex) { await S.Dialogs.ErrorAsync(ex); }
    }

    private async Task SearchCoreAsync()
    {
        IsSearching = true;
        try
        {
            var list = await Api.QueryCatalogAsync(new CatalogQuery
            {
                ServerId = SourceServer,
                DatabaseName = string.IsNullOrWhiteSpace(DatabaseFilter) ? null : DatabaseFilter.Trim(),
                Take = 500,
            });
            var keep = SelectedBackup?.Id;
            Catalog.Clear();
            foreach (var r in list.Where(r => !r.IsDeleted).OrderByDescending(r => r.EndUtc)) Catalog.Add(new CatalogItem(r));
            SelectedBackup = Catalog.FirstOrDefault(c => c.Id == keep) ?? Catalog.FirstOrDefault();
        }
        finally { IsSearching = false; }
    }

    private async Task CheckTargetExistsAsync()
    {
        TargetExists = false;
        if (TargetServerId == Guid.Empty || string.IsNullOrWhiteSpace(TargetDatabaseName) || !Gateway.IsConnected) return;
        try
        {
            var dbs = await Api.GetDatabasesAsync(TargetServerId);
            TargetExists = dbs.Any(d => d.Info.ExistsOnServer && string.Equals(d.Info.Name, TargetDatabaseName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (!TargetExists) OverwriteExisting = false;
        }
        catch (Exception ex) { UiLog.Warn($"Target check failed: {ex.Message}"); }
    }

    private DateTimeOffset? PointInTimeUtc()
    {
        if (!UsePointInTime || PitDate is not { } d) return null;
        var t = TimeOnly.TryParse(PitTime, CultureInfo.InvariantCulture, out var tt) ? tt : new TimeOnly(23, 59, 59);
        var local = d.Date + t.ToTimeSpan();
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUniversalTime();
    }

    private RestoreAnalysisRequest BuildSource() => UsePointInTime && SelectedBackup is not null
        ? new RestoreAnalysisRequest
        {
            ServerId = SelectedBackup.Record.ServerId, DatabaseName = SelectedBackup.DatabaseName, PointInTimeUtc = PointInTimeUtc(),
            TargetServerId = TargetServerId == Guid.Empty ? null : TargetServerId, PreferredDestinationId = PreferredDestination,
        }
        : new RestoreAnalysisRequest
        {
            BackupId = SelectedBackup?.Id, TargetServerId = TargetServerId == Guid.Empty ? null : TargetServerId, PreferredDestinationId = PreferredDestination,
        };

    [RelayCommand]
    private async Task AnalyzeAsync()
    {
        AnalysisError = null;
        if (SelectedBackup is null) { AnalysisError = Loc.T("Restore.Err.PickBackup"); return; }
        if (TargetServerId == Guid.Empty) { AnalysisError = Loc.T("Restore.Err.PickTarget"); return; }
        if (UsePointInTime && PointInTimeUtc() is null) { AnalysisError = Loc.T("Restore.Err.PickTime"); return; }
        IsAnalyzing = true;
        try
        {
            var a = await Api.AnalyzeRestoreAsync(BuildSource());
            Sequence.Clear();
            foreach (var r in a.Sequence) Sequence.Add(new CatalogItem(r));
            DataFolder = string.IsNullOrWhiteSpace(DataFolder) ? a.DefaultDataFolder : DataFolder;
            LogFolder = string.IsNullOrWhiteSpace(LogFolder) ? a.DefaultLogFolder : LogFolder;
            StagingOk = a.AvailableStagingBytes >= a.RequiredStagingBytes;
            StagingText = Loc.F("Restore.StagingText", Format.Bytes(a.RequiredStagingBytes), Format.Bytes(a.AvailableStagingBytes));
            Analysis = a;
            BuildMoves();
            if (!a.CanRestore) AnalysisError = a.Error ?? Loc.T("Restore.CannotRestore");
        }
        catch (Exception ex) { AnalysisError = ErrorText.From(ErrorText.Unwrap(ex)); }
        finally { IsAnalyzing = false; }
    }

    private void BuildMoves()
    {
        FileMoves.Clear();
        if (Analysis is null) return;
        foreach (var f in Analysis.Files)
        {
            var folder = f.Type == "L" ? LogFolder : DataFolder;
            var name = f.PhysicalName.Replace('/', '\\');
            var file = name.Contains('\\') ? name[(name.LastIndexOf('\\') + 1)..] : name;
            if (!string.Equals(TargetDatabaseName, SelectedBackup?.DatabaseName, StringComparison.OrdinalIgnoreCase) && SelectedBackup is not null)
                file = file.Replace(SelectedBackup.DatabaseName, TargetDatabaseName.Trim(), StringComparison.OrdinalIgnoreCase);
            var target = string.IsNullOrWhiteSpace(folder) ? f.PhysicalName : folder.TrimEnd('\\') + "\\" + file;
            FileMoves.Add(new RestoreFileMove(f.LogicalName, Loc.T(f.Type == "L" ? "Restore.FileLog" : "Restore.FileData"), f.PhysicalName, target, f.SizeBytes));
        }
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        if (Analysis is not { CanRestore: true } || SelectedBackup is null) return;
        var target = TargetDatabaseName.Trim();
        if (string.IsNullOrWhiteSpace(target)) { AnalysisError = Loc.T("Restore.Err.TargetName"); return; }
        var targetServerName = TargetServers.FirstOrDefault(t => t.Value == TargetServerId)?.Text ?? "";
        string? token = null;
        string? confirmName = null;

        if (TargetExists)
        {
            if (!OverwriteExisting) { AnalysisError = Loc.F("Restore.Err.Exists", target); return; }
            // 1) explicit dangerous confirmation with the database name typed
            if (!await S.Dialogs.ConfirmAsync(Loc.T("Restore.OverwriteTitle"), Loc.F("Restore.OverwriteBody", target, targetServerName),
                    Loc.T("Restore.OverwriteConfirm"), danger: true, typedConfirmation: target)) return;
            // 2) administrator approval token (audited)
            var reason = new TextInputDialogViewModel(Loc.T("Restore.ReasonTitle"), Loc.T("Restore.Reason"), "", Loc.T("Restore.ReasonHint"));
            if (!await S.Dialogs.ShowAsync(reason) || string.IsNullOrWhiteSpace(reason.Text)) return;
            var ok = await RunAsync(async () => token = await Api.RequestOverwriteApprovalAsync(TargetServerId, target, reason.Text.Trim()), null, "Restore.ApprovalFailed");
            if (!ok || token is null) return;
            confirmName = target;
        }
        else
        {
            var details = new List<string>
            {
                Loc.F("Restore.SummarySource", SelectedBackup.DatabaseName, Format.DateTime(Analysis.RecoverableToUtc ?? SelectedBackup.End)),
                Loc.F("Restore.SummaryTarget", target, targetServerName),
                Loc.F("Restore.SummaryFiles", Sequence.Count),
            };
            if (LeaveRestoring) details.Add(Loc.T("Restore.LeaveRestoring"));
            if (!await S.Dialogs.ConfirmAsync(Loc.T("Restore.StartTitle"), Loc.T("Restore.StartBody"), Loc.T("Restore.Start"), details: details)) return;
        }

        Guid id = Guid.Empty;
        var started = await RunAsync(async () => id = await Api.StartRestoreAsync(new RestoreRequest
        {
            Source = BuildSource(),
            TargetServerId = TargetServerId,
            TargetDatabaseName = target,
            DataFolder = string.IsNullOrWhiteSpace(DataFolder) ? null : DataFolder.Trim(),
            LogFolder = string.IsNullOrWhiteSpace(LogFolder) ? null : LogFolder.Trim(),
            LeaveRestoring = LeaveRestoring,
            OverwriteExisting = TargetExists && OverwriteExisting,
            OverwriteConfirmationName = confirmName,
            OverwriteApprovalToken = token,
        }), null, "Restore.StartFailed");
        if (!started) return;
        _lastRestoreId = id;
        S.Toasts.Info(Loc.T("Restore.Started"), Loc.F("Restore.StartedBody", target));
        await LoadHistoryAsync();
    }

    private void OnRestoreChanged(RestoreOperation op)
    {
        var existing = History.FirstOrDefault(h => h.Id == op.Id);
        if (existing is not null) History[History.IndexOf(existing)] = op;
        else History.Insert(0, op);
        if (op.Id == _lastRestoreId) Current = op;
        if (op.Id == _lastRestoreId && op.Status >= JobStatus.Completed)
        {
            if (op.Status == JobStatus.Completed) S.Toasts.Success(Loc.T("Restore.Completed"), op.TargetDatabaseName);
            else S.Toasts.Error(Loc.T("Restore.Failed"), op.ErrorMessage ?? op.TargetDatabaseName);
        }
    }

    [RelayCommand]
    private async Task VerifyAsync(CatalogItem? item)
    {
        item ??= SelectedBackup;
        if (item is null) return;
        List<PlanCheck>? checks = null;
        await RunAsync(async () => checks = await Api.VerifyBackupAsync(item.Id, PreferredDestination));
        if (checks is not null) await S.Dialogs.ShowAsync(ChecksDialogViewModel.FromChecks(Loc.F("Restore.VerifyTitle", item.FileName), checks));
    }

    [RelayCommand]
    private async Task ToggleLockAsync(CatalogItem? item)
    {
        item ??= SelectedBackup;
        if (item is null) return;
        var lockIt = !item.Record.ManualLock;
        if (!lockIt && !await ConfirmAsync("Restore.UnlockTitle", Loc.F("Restore.UnlockBody", item.FileName), danger: true, confirmKey: "Restore.Unlock")) return;
        if (await RunAsync(() => Api.SetBackupLockAsync(item.Id, lockIt), lockIt ? "Restore.Locked" : "Restore.Unlocked")) await SearchAsync();
    }

    [RelayCommand]
    private async Task RebuildCatalogAsync()
    {
        List<StorageDestination>? dests = null;
        if (!await RunAsync(async () => dests = await Api.GetDestinationsAsync()) || dests is null) return;
        if (!await S.Dialogs.ConfirmAsync(Loc.T("Restore.RebuildTitle"), Loc.T("Restore.RebuildBody"), Loc.T("Restore.Rebuild"),
                details: dests.Select(d => d.Name))) return;
        CatalogRebuildReport? report = null;
        if (!await RunAsync(async () => report = await Api.RebuildCatalogAsync(dests.Select(d => d.Id).ToList())) || report is null) return;
        await S.Dialogs.AlertAsync(Loc.T("Restore.RebuildDone"),
            Loc.F("Restore.RebuildReport", report.ManifestsFound, report.Added, report.AlreadyKnown, report.LocationsAdded),
            report.Errors.Count > 0 ? Tone.Warning : Tone.Success, report.Errors);
        await SearchAsync();
    }

    [RelayCommand]
    private async Task RefreshHistoryAsync()
    {
        try { await LoadHistoryAsync(); } catch (Exception ex) { await S.Dialogs.ErrorAsync(ex); }
    }
}
