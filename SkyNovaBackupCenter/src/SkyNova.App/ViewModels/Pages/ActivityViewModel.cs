using System.Windows.Threading;

namespace SkyNova.App.ViewModels.Pages;

/// <summary>Live job row updated in place from progress events.</summary>
public sealed partial class LiveJobItem : ObservableObject
{
    public LiveJobItem(JobProgress p, string serverName) { ServerName = serverName; Update(p); }

    public Guid JobId { get; private set; }
    public string ServerName { get; }
    [ObservableProperty] private string _databaseName = "";
    [ObservableProperty] private string? _planName;
    [ObservableProperty] private BackupType _backupType;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StageText))] private JobStage _stage;
    [ObservableProperty] private JobStatus _status;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIndeterminate), nameof(PercentValue), nameof(PercentText))] private double? _percent;
    [ObservableProperty] private double? _bytesPerSecond;
    [ObservableProperty] private long? _originalBytes;
    [ObservableProperty] private long? _currentBytes;
    [ObservableProperty] private TimeSpan _elapsed;
    [ObservableProperty] private TimeSpan? _remaining;
    [ObservableProperty] private string? _destination;
    [ObservableProperty] private string? _message;
    [ObservableProperty] private bool _cancelRequested;

    public string StageText => Loc.Enum(Stage);
    public bool IsIndeterminate => Percent is null;
    public double PercentValue => Percent ?? 0;
    public string PercentText => Percent is { } p ? Format.Percent(p, 0) : Loc.T("Activity.Working");
    public string ShortId => JobId.ToString("N")[..8];
    public bool IsFinished => Status >= JobStatus.Completed;

    public void Update(JobProgress p)
    {
        JobId = p.JobId;
        DatabaseName = p.DatabaseName;
        PlanName = p.PlanName;
        BackupType = p.BackupType;
        Stage = p.Stage;
        Status = p.Status;
        Percent = p.Percent;
        BytesPerSecond = p.BytesPerSecond;
        OriginalBytes = p.OriginalBytes;
        CurrentBytes = p.CurrentBytes;
        Elapsed = p.Elapsed;
        Remaining = p.Remaining;
        Destination = p.Destination;
        Message = p.Message;
    }
}

public sealed partial class ActivityViewModel : PageViewModel
{
    private readonly DispatcherTimer _detailTimer;
    private Dictionary<Guid, string> _serverNames = new();

    public ActivityViewModel(AppServices services) : base(services)
    {
        Gateway.ProgressReceived += OnProgress;
        Gateway.JobChanged += OnJobChanged;
        _detailTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _detailTimer.Tick += async (_, _) => { if (IsActive && Selected is not null) await LoadDetailAsync(Selected.JobId, quiet: true); };
    }

    public override string TitleKey => "Nav.Activity";
    public override string Glyph => IconGlyph.Activity;

    public ObservableCollection<LiveJobItem> Jobs { get; } = new();
    public ObservableCollection<BackupJob> Recent { get; } = new();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelection))] private LiveJobItem? _selected;
    public bool HasSelection => Selected is not null;
    [ObservableProperty] private JobDetail? _detail;
    public ObservableCollection<JobLogEntry> Log { get; } = new();
    public ObservableCollection<TransferView> Transfers { get; } = new();
    [ObservableProperty] private int _runningCount;
    [ObservableProperty] private int _queuedCount;
    [ObservableProperty] private int _waitingCount;

    public override void OnNavigatedTo() { base.OnNavigatedTo(); _detailTimer.Start(); }
    public override void OnNavigatedFrom() { base.OnNavigatedFrom(); _detailTimer.Stop(); }

    protected override async Task LoadAsync()
    {
        var serversT = Api.GetServersAsync();
        var jobsT = Api.GetActiveJobsAsync();
        var recentT = Api.GetJobHistoryAsync(new JobQuery
        {
            Statuses = new[] { JobStatus.Completed, JobStatus.PartialSuccess, JobStatus.Failed, JobStatus.Cancelled, JobStatus.Skipped },
            FromUtc = DateTimeOffset.UtcNow.AddDays(-1), Take = 15,
        });
        await Task.WhenAll(serversT, jobsT, recentT);
        _serverNames = serversT.Result.ToDictionary(s => s.Server.Id, s => Options.ServerName(s.Server));
        var selectedId = Selected?.JobId;
        Jobs.Clear();
        foreach (var p in jobsT.Result.OrderBy(p => p.Status).ThenBy(p => p.DatabaseName)) Jobs.Add(new LiveJobItem(p, ServerName(p.ServerId)));
        Recent.Clear();
        foreach (var j in recentT.Result.OrderByDescending(j => j.FinishedUtc ?? j.CreatedUtc).Take(15)) Recent.Add(j);
        UpdateCounts();
        Selected = Jobs.FirstOrDefault(j => j.JobId == selectedId) ?? Jobs.FirstOrDefault();
        IsEmpty = false;
    }

    private string ServerName(Guid id) => _serverNames.TryGetValue(id, out var n) ? n : Loc.T("Common.UnknownServer");

    private void UpdateCounts()
    {
        RunningCount = Jobs.Count(j => j.Status == JobStatus.Running);
        QueuedCount = Jobs.Count(j => j.Status == JobStatus.Queued);
        WaitingCount = Jobs.Count(j => j.Status is JobStatus.WaitingForRetry or JobStatus.WaitingForDevice);
    }

    private void OnProgress(JobProgress p)
    {
        var item = Jobs.FirstOrDefault(j => j.JobId == p.JobId);
        if (item is null)
        {
            if (p.Status >= JobStatus.Completed) return;
            item = new LiveJobItem(p, ServerName(p.ServerId));
            Jobs.Add(item);
            Selected ??= item;
        }
        else item.Update(p);
        UpdateCounts();
    }

    private void OnJobChanged(BackupJob job)
    {
        if (job.Status < JobStatus.Completed) return;
        var item = Jobs.FirstOrDefault(j => j.JobId == job.Id);
        if (item is not null)
        {
            Jobs.Remove(item);
            if (Selected == item) Selected = Jobs.FirstOrDefault();
        }
        var existing = Recent.FirstOrDefault(r => r.Id == job.Id);
        if (existing is not null) Recent.Remove(existing);
        Recent.Insert(0, job);
        while (Recent.Count > 15) Recent.RemoveAt(Recent.Count - 1);
        UpdateCounts();
    }

    partial void OnSelectedChanged(LiveJobItem? value)
    {
        Detail = null;
        Log.Clear();
        Transfers.Clear();
        if (value is not null) _ = LoadDetailAsync(value.JobId, quiet: false);
    }

    private async Task LoadDetailAsync(Guid jobId, bool quiet)
    {
        try
        {
            var d = await Api.GetJobAsync(jobId);
            if (Selected?.JobId != jobId || d is null) return;
            Detail = d;
            var known = Log.Count == 0 ? 0 : Log[^1].Id;
            foreach (var e in d.Log.Where(e => e.Id > known).OrderBy(e => e.Id)) Log.Add(e);
            Transfers.Clear();
            foreach (var t in d.Transfers) Transfers.Add(new TransferView(t));
        }
        catch (Exception ex)
        {
            if (!quiet) UiLog.Warn($"Job detail failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task CancelJobAsync(LiveJobItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        if (!await ConfirmAsync("Activity.CancelTitle", Loc.F("Activity.CancelBody", item.DatabaseName), danger: true, confirmKey: "Activity.CancelJob")) return;
        if (await RunAsync(() => Api.CancelJobAsync(item.JobId), "Activity.CancelRequested")) item.CancelRequested = true;
    }

    [RelayCommand]
    private void OpenHistory(BackupJob? job)
    {
        var page = S.Navigation.NavigateTo<HistoryViewModel>();
        if (job is not null) page.SearchText = job.DatabaseName;
    }
}

/// <summary>Destination transfer row (shared by Activity and History).</summary>
public sealed class TransferView(JobTransfer t)
{
    public JobTransfer Transfer { get; } = t;
    public TransferStatus Status => t.Status;
    public DestinationRole Role => t.Role;
    public string Path => t.RemotePath ?? Format.Dash;
    public string Bytes => Format.Bytes(t.BytesTransferred);
    public int Attempt => t.Attempt;
    public string? Error => t.ErrorMessage;
    public string? Verification => t.VerificationDetail;
    public DateTimeOffset? Finished => t.FinishedUtc;
}
