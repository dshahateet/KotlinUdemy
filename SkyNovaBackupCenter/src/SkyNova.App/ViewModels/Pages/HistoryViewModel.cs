namespace SkyNova.App.ViewModels.Pages;

public sealed class HistoryItem(BackupJob job, string serverName)
{
    public BackupJob Job { get; } = job;
    public Guid Id => Job.Id;
    public string ShortId => Job.ShortId;
    public string ServerName { get; } = serverName;
    public string DatabaseName => Job.DatabaseName;
    public string PlanName => Job.PlanName ?? Loc.T("Activity.Manual");
    public JobStatus Status => Job.Status;
    public BackupType BackupType => Job.BackupType;
    public bool CopyOnly => Job.CopyOnly;
    public DateTimeOffset? Started => Job.StartedUtc ?? Job.CreatedUtc;
    public DateTimeOffset? Finished => Job.FinishedUtc;
    public TimeSpan? Duration => Job.StartedUtc is { } s && Job.FinishedUtc is { } f ? f - s : null;
    public long? DatabaseSize => Job.DatabaseSizeBytes;
    public long? FinalSize => Job.ArtifactSizeBytes;
    public double? SavedPercent => Job.DatabaseSizeBytes is > 0 && Job.ArtifactSizeBytes is { } a ? 100.0 * (1 - (double)a / Job.DatabaseSizeBytes.Value) : null;
    public string ArchiveText => Job.ArchiveFormatUsed is { } f ? Loc.Enum(f) : Infrastructure.Format.Dash;
    public bool Encrypted => Job.Encrypted;
    public string Verification => Job.Verification == BackupVerificationState.None ? Infrastructure.Format.Dash
        : string.Join(", ", Enum.GetValues<BackupVerificationState>().Where(v => v != BackupVerificationState.None && Job.Verification.HasFlag(v)).Select(v => Loc.Enum(v)));
    public string? Error => Job.ErrorMessage;
    public int Attempt => Job.Attempt;
    public bool CanRetry => Job.Status is JobStatus.Failed or JobStatus.PartialSuccess or JobStatus.Cancelled;
}

public sealed partial class HistoryViewModel : PageViewModel
{
    private List<HistoryItem> _all = new();
    private Dictionary<Guid, string> _serverNames = new();

    public HistoryViewModel(AppServices services) : base(services)
    {
        Gateway.JobChanged += j => { if (IsActive && j.Status >= JobStatus.Completed) _ = RefreshAsync(); };
    }

    public override string TitleKey => "Nav.History";
    public override string Glyph => IconGlyph.History;
    public override bool SupportsSearch => true;

    public ObservableCollection<HistoryItem> Items { get; } = new();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelection))] private HistoryItem? _selected;
    public bool HasSelection => Selected is not null;
    [ObservableProperty] private JobDetail? _detail;
    public ObservableCollection<TransferView> Transfers { get; } = new();
    public ObservableCollection<JobLogEntry> Log { get; } = new();
    [ObservableProperty] private bool _isLoadingDetail;

    [ObservableProperty] private List<Option<Guid?>> _serverOptions = new();
    [ObservableProperty] private Guid? _serverFilter;
    public List<Option<JobStatus?>> StatusOptions { get; private set; } = Options.ForEnumWithAll<JobStatus>();
    [ObservableProperty] private JobStatus? _statusFilter;
    public List<Option<BackupType?>> TypeOptions { get; private set; } = Options.ForEnumWithAll<BackupType>();
    [ObservableProperty] private BackupType? _typeFilter;
    [ObservableProperty] private DateTime? _fromDate = DateTime.Today.AddDays(-7);
    [ObservableProperty] private DateTime? _toDate;
    [ObservableProperty] private int _total;
    [ObservableProperty] private int _failedCount;
    [ObservableProperty] private int _succeededCount;

    partial void OnServerFilterChanged(Guid? value) => ReloadSoon();
    partial void OnStatusFilterChanged(JobStatus? value) => ReloadSoon();
    partial void OnFromDateChanged(DateTime? value) => ReloadSoon();
    partial void OnToDateChanged(DateTime? value) => ReloadSoon();
    partial void OnTypeFilterChanged(BackupType? value) => ApplyFilter();

    private bool _loadingOptions;
    private void ReloadSoon() { if (!_loadingOptions && HasLoaded) _ = RefreshAsync(); }

    protected override async Task LoadAsync()
    {
        var servers = await Api.GetServersAsync();
        _serverNames = servers.ToDictionary(s => s.Server.Id, s => Options.ServerName(s.Server));
        _loadingOptions = true;
        var keep = ServerFilter;
        ServerOptions = Options.Servers(servers);
        ServerFilter = keep is not null && ServerOptions.Any(o => o.Value == keep) ? keep : null;
        StatusOptions = Options.ForEnumWithAll<JobStatus>();
        TypeOptions = Options.ForEnumWithAll<BackupType>();
        OnPropertyChanged(nameof(StatusOptions));
        OnPropertyChanged(nameof(TypeOptions));
        _loadingOptions = false;

        var jobs = await Api.GetJobHistoryAsync(new JobQuery
        {
            ServerId = ServerFilter,
            Statuses = StatusFilter is { } st ? new[] { st } : null,
            FromUtc = FromDate is { } f ? new DateTimeOffset(f.Date) : null,
            ToUtc = ToDate is { } t ? new DateTimeOffset(t.Date.AddDays(1)) : null,
            Take = 2000,
        });
        var selectedId = Selected?.Id;
        _all = jobs.Select(j => new HistoryItem(j, _serverNames.TryGetValue(j.ServerId, out var n) ? n : Loc.T("Common.UnknownServer")))
            .OrderByDescending(j => j.Started).ToList();
        ApplyFilter();
        Selected = Items.FirstOrDefault(i => i.Id == selectedId);
    }

    protected override void ApplyFilter()
    {
        var q = SearchText.Trim();
        Items.Clear();
        foreach (var j in _all)
        {
            if (TypeFilter is { } t && j.BackupType != t) continue;
            if (q.Length > 0 && !j.DatabaseName.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                && !j.ServerName.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                && !j.PlanName.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                && !j.ShortId.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !(j.Error ?? "").Contains(q, StringComparison.CurrentCultureIgnoreCase)) continue;
            Items.Add(j);
        }
        Total = Items.Count;
        FailedCount = Items.Count(i => i.Status == JobStatus.Failed);
        SucceededCount = Items.Count(i => i.Status == JobStatus.Completed);
        IsEmpty = _all.Count == 0;
    }

    partial void OnSelectedChanged(HistoryItem? value)
    {
        Detail = null;
        Transfers.Clear();
        Log.Clear();
        if (value is not null) _ = LoadDetailAsync(value.Id);
    }

    private async Task LoadDetailAsync(Guid id)
    {
        IsLoadingDetail = true;
        try
        {
            var d = await Api.GetJobAsync(id);
            if (Selected?.Id != id || d is null) return;
            Detail = d;
            foreach (var t in d.Transfers) Transfers.Add(new TransferView(t));
            foreach (var e in d.Log.OrderBy(e => e.Id)) Log.Add(e);
        }
        catch (Exception ex) { UiLog.Warn($"History detail failed: {ex.Message}"); }
        finally { IsLoadingDetail = false; }
    }

    [RelayCommand]
    private void ClearFilters()
    {
        _loadingOptions = true;
        ServerFilter = null; StatusFilter = null; TypeFilter = null; FromDate = DateTime.Today.AddDays(-7); ToDate = null;
        _loadingOptions = false;
        SearchText = "";
        _ = RefreshAsync();
    }

    [RelayCommand]
    private async Task RetryAsync(HistoryItem? item)
    {
        item ??= Selected;
        if (item is null || !item.CanRetry) return;
        if (!await ConfirmAsync("History.RetryTitle", Loc.F("History.RetryBody", item.DatabaseName), confirmKey: "History.Retry")) return;
        if (await RunAsync(() => Api.RetryJobAsync(item.Id), "History.RetryQueued")) await RefreshAsync();
    }

    [RelayCommand]
    private void Restore(HistoryItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        var page = S.Navigation.NavigateTo<RestoreViewModel>();
        page.Prefill(item.Job.ServerId, item.DatabaseName, item.Job.CatalogBackupId);
    }

    [RelayCommand]
    private void CopyError(HistoryItem? item)
    {
        item ??= Selected;
        if (item?.Error is { } e)
        {
            try { System.Windows.Clipboard.SetText(e); S.Toasts.Info(Loc.T("Common.Copied")); }
            catch (Exception ex) { UiLog.Warn($"Clipboard failed: {ex.Message}"); }
        }
    }
}
