using System.Windows.Threading;

namespace SkyNova.App.ViewModels.Pages;

public sealed record KpiItem(string Caption, string Value, string? SubText, string Glyph, Tone Tone);

/// <summary>Dashboard: KPI tiles, health gauges, charts and databases at risk. Auto-refreshes every 30 s and on job events.</summary>
public sealed partial class OverviewViewModel : PageViewModel
{
    private readonly DispatcherTimer _timer;
    private DateTime _lastEventRefresh = DateTime.MinValue;

    public OverviewViewModel(AppServices services) : base(services)
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _timer.Tick += async (_, _) => { if (IsActive) await RefreshAsync(); };
        Gateway.JobChanged += job =>
        {
            if (!IsActive || job.Status is JobStatus.Running or JobStatus.Queued) return;
            if ((DateTime.UtcNow - _lastEventRefresh).TotalSeconds < 5) return;
            _lastEventRefresh = DateTime.UtcNow;
            _ = RefreshAsync();
        };
    }

    public override string TitleKey => "Nav.Overview";

    [ObservableProperty] private DashboardData? _data;
    [ObservableProperty] private DateTimeOffset? _updatedUtc;

    public ObservableCollection<KpiItem> Kpis { get; } = new();

    public double StorageUsedPercent => Data is null || Data.TotalStorageUsedBytes + Data.TotalStorageAvailableBytes <= 0
        ? 0 : 100.0 * Data.TotalStorageUsedBytes / (Data.TotalStorageUsedBytes + Data.TotalStorageAvailableBytes);
    public string StorageText => Data is null ? Format.Dash : Loc.F("Overview.StorageUsedOf", Format.Bytes(Data.TotalStorageUsedBytes), Format.Bytes(Data.TotalStorageUsedBytes + Data.TotalStorageAvailableBytes));
    public bool HasAtRisk => Data?.DatabasesAtRisk.Count > 0;
    public string UpdatedText => UpdatedUtc is null ? "" : Loc.F("Overview.Updated", Format.Time(UpdatedUtc));

    public override void OnNavigatedTo()
    {
        base.OnNavigatedTo();
        _timer.Start();
    }

    public override void OnNavigatedFrom()
    {
        base.OnNavigatedFrom();
        _timer.Stop();
    }

    protected override async Task LoadAsync()
    {
        var d = await Api.GetDashboardAsync();
        Data = d;
        UpdatedUtc = DateTimeOffset.UtcNow;
        BuildKpis(d);
        OnPropertyChanged(nameof(StorageUsedPercent));
        OnPropertyChanged(nameof(StorageText));
        OnPropertyChanged(nameof(HasAtRisk));
        OnPropertyChanged(nameof(UpdatedText));
    }

    private void BuildKpis(DashboardData d)
    {
        Kpis.Clear();
        void Add(string key, string value, string? sub, string glyph, Tone tone) => Kpis.Add(new KpiItem(Loc.T(key), value, sub, glyph, tone));
        Add("Kpi.TotalServers", Format.Number(d.TotalServers), null, IconGlyph.Server, Tone.Neutral);
        Add("Kpi.OnlineServers", Format.Number(d.OnlineServers), null, IconGlyph.Completed, d.OnlineServers > 0 ? Tone.Success : Tone.Neutral);
        Add("Kpi.OfflineServers", Format.Number(d.OfflineServers), null, IconGlyph.Error, d.OfflineServers > 0 ? Tone.Danger : Tone.Neutral);
        Add("Kpi.TotalDatabases", Format.Number(d.TotalDatabases), null, IconGlyph.Database, Tone.Neutral);
        Add("Kpi.ProtectedDatabases", Format.Number(d.ProtectedDatabases), null, IconGlyph.Shield, d.ProtectedDatabases > 0 ? Tone.Success : Tone.Neutral);
        Add("Kpi.UnprotectedDatabases", Format.Number(d.UnprotectedDatabases), null, IconGlyph.Warning, d.UnprotectedDatabases > 0 ? Tone.Danger : Tone.Neutral);
        Add("Kpi.Successful24h", Format.Number(d.SuccessfulBackups24h), null, IconGlyph.Completed, Tone.Success);
        Add("Kpi.Failed24h", Format.Number(d.FailedBackups24h), null, IconGlyph.Error, d.FailedBackups24h > 0 ? Tone.Danger : Tone.Neutral);
        Add("Kpi.Partial24h", Format.Number(d.PartialBackups24h), null, IconGlyph.Warning, d.PartialBackups24h > 0 ? Tone.Warning : Tone.Neutral);
        Add("Kpi.RunningJobs", Format.Number(d.RunningJobs), null, IconGlyph.Sync, d.RunningJobs > 0 ? Tone.Info : Tone.Neutral);
        Add("Kpi.PendingJobs", Format.Number(d.PendingJobs), null, IconGlyph.Clock, Tone.Neutral);
        Add("Kpi.LastSuccessful", Format.Relative(d.LastSuccessfulBackupUtc), Format.DateTime(d.LastSuccessfulBackupUtc), IconGlyph.History, d.LastSuccessfulBackupUtc is null ? Tone.Warning : Tone.Success);
        Add("Kpi.NextScheduled", Format.Relative(d.NextScheduledBackupUtc), Format.DateTime(d.NextScheduledBackupUtc), IconGlyph.Calendar, Tone.Info);
        Add("Kpi.TotalOriginal", Format.Bytes(d.TotalOriginalBytes), null, IconGlyph.Database, Tone.Neutral);
        Add("Kpi.TotalCompressed", Format.Bytes(d.TotalCompressedBytes), null, IconGlyph.Compression, Tone.Info);
        Add("Kpi.TotalSaved", Format.Bytes(d.TotalSavedBytes), null, IconGlyph.Download, Tone.Success);
        Add("Kpi.AvgCompression", Format.Percent(d.AverageCompressionPercent), null, IconGlyph.Compression, Tone.Success);
        Add("Kpi.StorageUsed", Format.Bytes(d.TotalStorageUsedBytes), null, IconGlyph.Storage, Tone.Neutral);
        Add("Kpi.StorageAvailable", Format.Bytes(d.TotalStorageAvailableBytes), null, IconGlyph.Storage, Tone.Neutral);
        Add("Kpi.ServiceStatus", string.IsNullOrWhiteSpace(d.ServiceStatus) ? Format.Dash : d.ServiceStatus, null, IconGlyph.System, Tone.Info);
    }

    [RelayCommand]
    private void OpenDatabase(DatabaseRow? row)
    {
        if (row is null) return;
        var page = S.Navigation.NavigateTo<DatabasesViewModel>();
        page.SearchText = row.Info.Name;
    }

    [RelayCommand]
    private void GoTo(string? target)
    {
        switch (target)
        {
            case "activity": S.Navigation.NavigateTo<ActivityViewModel>(); break;
            case "history": S.Navigation.NavigateTo<HistoryViewModel>(); break;
            case "compression": S.Navigation.NavigateTo<CompressionViewModel>(); break;
            case "databases": S.Navigation.NavigateTo<DatabasesViewModel>(); break;
            case "storage": S.Navigation.NavigateTo<DestinationsViewModel>(); break;
        }
    }
}
