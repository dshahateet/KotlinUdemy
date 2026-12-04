using SkyNova.App.ViewModels.Wizards;

namespace SkyNova.App.ViewModels.Pages;

public sealed class DrRow(DrDatabaseStatus s)
{
    public DrDatabaseStatus Status => s;
    public string Database => s.DatabaseName;
    public string Server => s.ServerName;
    public DateTimeOffset? LastPoint => s.LastRecoverablePointUtc;
    public string Rpo => $"{Format.Duration(s.CurrentRpo)} / {Format.Duration(s.RpoTarget)}";
    public bool RpoMet => s.RpoMet;
    public string Rto => $"{Format.Duration(s.LastActualRestoreTime)} / {Format.Duration(s.RtoTarget)}";
    public bool? RtoMet => s.LastActualRestoreTime is { } a ? a <= s.RtoTarget : null;
    public bool ChainValid => s.ChainValid;
    public string? ChainDetail => s.ChainDetail;
    public int Copies => s.Copies;
    public int MediaTypes => s.MediaTypes;
    public bool Offsite => s.OffsiteCopy;
    public bool Immutable => s.OfflineOrImmutableCopy;
    public bool Tested => s.RestoreTested;
}

public sealed partial class RecoveryTestingViewModel : PageViewModel
{
    private RestoreTestConfig _config = new();

    public RecoveryTestingViewModel(AppServices services) : base(services)
    {
        Gateway.RestoreChanged += op => { if (op.IsRestoreTest && IsActive) _ = ReloadHistoryAsync(); };
    }

    public override string TitleKey => "Nav.RecoveryTesting";
    public override string Glyph => IconGlyph.RecoveryTest;

    // config
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private List<Option<Guid?>> _testServers = new();
    [ObservableProperty] private Guid? _testServerId;
    [ObservableProperty] private ScheduleRuleItem? _schedule;
    public ObservableCollection<Selectable<string>> Databases { get; } = new();
    [ObservableProperty] private bool _dropAfterTest = true;
    [ObservableProperty] private bool _runCheckDb = true;
    [ObservableProperty] private bool _noTestServer;
    [ObservableProperty] private string? _configError;

    // test now
    public ObservableCollection<CatalogItem> Candidates { get; } = new();
    [ObservableProperty] private CatalogItem? _candidate;

    // history + DR
    public ObservableCollection<RestoreOperation> History { get; } = new();
    public ObservableCollection<DrRow> DrRows { get; } = new();
    [ObservableProperty] private DrStatus? _dr;
    [ObservableProperty] private int _drScore;
    public ObservableCollection<string> RuleDetails { get; } = new();
    [ObservableProperty] private int _passedCount;
    [ObservableProperty] private int _failedCount;

    protected override async Task LoadAsync()
    {
        var cfgT = Api.GetRestoreTestConfigAsync();
        var serversT = Api.GetServersAsync();
        var dbT = Api.GetDatabasesAsync(null);
        var drT = Api.GetDisasterRecoveryStatusAsync();
        var catT = Api.QueryCatalogAsync(new CatalogQuery { BackupType = BackupType.Full, FromUtc = DateTimeOffset.UtcNow.AddDays(-60), Take = 300 });
        await Task.WhenAll(cfgT, serversT, dbT, drT, catT);
        _config = cfgT.Result;

        var testServers = serversT.Result.Where(s => s.Server.IsRestoreTestServer).ToList();
        NoTestServer = testServers.Count == 0;
        var opts = new List<Option<Guid?>> { new(null, Loc.T("RecoveryTest.PickServer")) };
        opts.AddRange(testServers.Select(s => new Option<Guid?>(s.Server.Id, Options.ServerName(s.Server))));
        TestServers = opts;
        TestServerId = opts.Any(o => o.Value == _config.TestServerId) ? _config.TestServerId : null;
        Enabled = _config.Enabled;
        DropAfterTest = _config.DropAfterTest;
        RunCheckDb = _config.RunCheckDb;
        Schedule = new ScheduleRuleItem(_config.Schedule, () => { });
        Databases.Clear();
        foreach (var name in dbT.Result.Where(d => !d.Info.IsSystem).Select(d => d.Info.Name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase))
            Databases.Add(new Selectable<string>(name, name, _config.Databases.Contains(name, StringComparer.OrdinalIgnoreCase)));

        Candidates.Clear();
        foreach (var r in catT.Result.Where(r => !r.IsDeleted).OrderByDescending(r => r.EndUtc)) Candidates.Add(new CatalogItem(r));
        Candidate ??= Candidates.FirstOrDefault();

        Dr = drT.Result;
        DrScore = drT.Result.CopiesRule321110Score;
        RuleDetails.Clear();
        foreach (var d in drT.Result.Rule32110Details) RuleDetails.Add(d);
        DrRows.Clear();
        foreach (var d in drT.Result.Databases.OrderBy(d => d.RpoMet).ThenBy(d => d.DatabaseName)) DrRows.Add(new DrRow(d));
        await ReloadHistoryAsync();
        IsEmpty = false;
    }

    private async Task ReloadHistoryAsync()
    {
        var hist = await Api.GetRestoreHistoryAsync(200);
        History.Clear();
        foreach (var h in hist.Where(h => h.IsRestoreTest).OrderByDescending(h => h.StartedUtc)) History.Add(h);
        PassedCount = History.Count(h => h.Status == JobStatus.Completed);
        FailedCount = History.Count(h => h.Status == JobStatus.Failed);
    }

    [RelayCommand]
    private async Task SaveConfigAsync()
    {
        ConfigError = null;
        if (Enabled && TestServerId is null) { ConfigError = Loc.T("RecoveryTest.Err.Server"); return; }
        ScheduleRule? rule = null; string? err = null;
        if (Schedule is null || !Schedule.TryBuild(out rule, out err) || rule is null) { ConfigError = err ?? Loc.T("Schedule.Invalid"); return; }
        var cfg = new RestoreTestConfig
        {
            Enabled = Enabled, TestServerId = TestServerId, Schedule = rule!,
            Databases = Databases.Where(d => d.IsSelected).Select(d => d.Value).ToList(),
            DropAfterTest = DropAfterTest, RunCheckDb = RunCheckDb,
        };
        await RunAsync(() => Api.SaveRestoreTestConfigAsync(cfg), "RecoveryTest.Saved");
    }

    [RelayCommand]
    private async Task TestNowAsync()
    {
        if (Candidate is null) return;
        if (TestServerId is null && NoTestServer) { await S.Dialogs.AlertAsync(Loc.T("RecoveryTest.NoServerTitle"), Loc.T("RecoveryTest.NoServerBody"), Tone.Warning); return; }
        if (!await ConfirmAsync("RecoveryTest.RunTitle", Loc.F("RecoveryTest.RunBody", Candidate.DatabaseName, Format.DateTime(Candidate.End)), confirmKey: "RecoveryTest.RunNow")) return;
        if (await RunAsync(() => Api.RunRestoreTestNowAsync(Candidate.Id), "RecoveryTest.Started")) await ReloadHistoryAsync();
    }
}
