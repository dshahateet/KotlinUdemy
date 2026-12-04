using SkyNova.App.ViewModels.Dialogs;

namespace SkyNova.App.ViewModels.Pages;

/// <summary>Per-database card of the Compression Center: original / SQL-compressed / final archive bars.</summary>
public sealed class CompressionCardItem
{
    public CompressionCardItem(CompressionStatRow row)
    {
        Row = row;
        Max = Math.Max(1, Math.Max(row.OriginalDatabaseBytes, Math.Max(row.NativeBackupBytes, row.FinalBytes)));
    }

    public CompressionStatRow Row { get; }
    public string Name => Row.DatabaseName;
    public string Server => Row.ServerName;
    public double Max { get; }
    public double Original => Row.OriginalDatabaseBytes;
    public double Native => Row.NativeBackupBytes;
    public double Final => Row.FinalBytes;
    public bool HasNative => Row.NativeBackupBytes > 0;
    public string OriginalText => Format.Bytes(Row.OriginalDatabaseBytes);
    public string NativeText => HasNative ? Format.Bytes(Row.NativeBackupBytes) : Format.Dash;
    public string FinalText => Row.FinalBytes > 0 ? Format.Bytes(Row.FinalBytes) : Format.Dash;
    public string SavedText => Loc.F("Compression.SavedPercent", Format.Percent(Row.TotalRatioPercent));
    public string Detail => Loc.F("Compression.CardDetail", Loc.Enum(Row.Format), Row.Level is null ? Format.Dash : Loc.Enum(Row.Level), Format.Relative(Row.LastBackupUtc));
}

/// <summary>A cataloged backup that has benchmark results.</summary>
public sealed record BenchmarkBackupOption(Guid BackupId, string Text);

public sealed partial class CompressionViewModel : PageViewModel
{
    private const int MaxCards = 30;
    private List<CompressionStatRow> _all = new();
    private List<BenchmarkResult> _benchmarks = new();
    private bool _serversLoaded;

    public CompressionViewModel(AppServices services) : base(services) { }

    public override string TitleKey => "Nav.Compression";
    public override bool SupportsSearch => true;

    [ObservableProperty] private CompressionSummary? _summary;
    [ObservableProperty] private List<Option<Guid?>> _serverOptions = new();
    [ObservableProperty] private Option<Guid?>? _selectedServer;
    [ObservableProperty] private string _cardsNote = "";
    [ObservableProperty] private List<BenchmarkBackupOption> _benchmarkBackups = new();
    [ObservableProperty] private BenchmarkBackupOption? _selectedBenchmarkBackup;
    [ObservableProperty] private List<BenchmarkResult> _benchmarkResults = new();
    [ObservableProperty] private List<NamedValue> _benchmarkSavings = new();
    [ObservableProperty] private List<NamedValue> _benchmarkSpeed = new();

    public ObservableCollection<CompressionStatRow> Rows { get; } = new();
    public ObservableCollection<CompressionCardItem> Cards { get; } = new();

    public string OriginalText => Format.Bytes(Summary?.TotalOriginalBytes);
    public string FinalText => Format.Bytes(Summary?.TotalFinalBytes);
    public string ReductionText => Summary is null ? Format.Dash : Format.Percent(Summary.ReductionPercent);
    public string SavedText => Format.Bytes(Summary?.TotalSavedBytes);
    public string NativeText => Format.Bytes(Summary?.TotalNativeBytes);
    public bool HasBenchmarks => BenchmarkBackups.Count > 0;

    partial void OnSelectedServerChanged(Option<Guid?>? value)
    {
        if (HasLoaded) _ = RefreshAsync();
    }

    partial void OnSelectedBenchmarkBackupChanged(BenchmarkBackupOption? value) => ApplyBenchmarkSelection();

    protected override async Task LoadAsync()
    {
        if (!_serversLoaded)
        {
            var servers = await Api.GetServersAsync();
            ServerOptions = Options.Servers(servers);
            _serversLoaded = true;
#pragma warning disable MVVMTK0034
            SetProperty(ref _selectedServer, ServerOptions[0], nameof(SelectedServer));
#pragma warning restore MVVMTK0034
        }
        var summary = await Api.GetCompressionSummaryAsync(SelectedServer?.Value);
        Summary = summary;
        _all = summary.Databases;
        ApplyFilter();
        OnPropertyChanged(nameof(OriginalText));
        OnPropertyChanged(nameof(FinalText));
        OnPropertyChanged(nameof(ReductionText));
        OnPropertyChanged(nameof(SavedText));
        OnPropertyChanged(nameof(NativeText));

        _benchmarks = await Api.GetBenchmarkResultsAsync(null);
        BenchmarkBackups = _benchmarks.GroupBy(b => b.BackupId)
            .Select(g => new BenchmarkBackupOption(g.Key, $"{g.First().DatabaseName} · {Format.DateTime(g.Max(x => x.CompletedUtc))} · {Format.Bytes(g.First().InputBytes)}"))
            .ToList();
        OnPropertyChanged(nameof(HasBenchmarks));
        if (SelectedBenchmarkBackup is null || BenchmarkBackups.All(b => b.BackupId != SelectedBenchmarkBackup.BackupId))
            SelectedBenchmarkBackup = BenchmarkBackups.FirstOrDefault();
        else ApplyBenchmarkSelection();
    }

    protected override void ApplyFilter()
    {
        var q = SearchText.Trim();
        var rows = _all.Where(r => q.Length == 0 || r.DatabaseName.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                                               || r.ServerName.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        Rows.Clear();
        foreach (var r in rows) Rows.Add(r);
        Cards.Clear();
        foreach (var r in rows.OrderByDescending(r => r.OriginalDatabaseBytes).Take(MaxCards)) Cards.Add(new CompressionCardItem(r));
        CardsNote = rows.Count > MaxCards ? Loc.F("Compression.CardsNote", MaxCards, rows.Count) : "";
        IsEmpty = _all.Count == 0;
    }

    private void ApplyBenchmarkSelection()
    {
        var id = SelectedBenchmarkBackup?.BackupId;
        var list = id is null ? new List<BenchmarkResult>() : _benchmarks.Where(b => b.BackupId == id).OrderBy(b => b.OutputBytes).ToList();
        BenchmarkResults = list;
        var ok = list.Where(b => string.IsNullOrEmpty(b.Error)).ToList();
        BenchmarkSavings = ok.Select(b => new NamedValue($"{Loc.Enum(b.Format)} · {Loc.Enum(b.Level)}", Math.Round(b.SavingsPercent, 1))).ToList();
        BenchmarkSpeed = ok.Select(b => new NamedValue($"{Loc.Enum(b.Format)} · {Loc.Enum(b.Level)}", Math.Round(b.MBps, 1))).ToList();
    }

    [RelayCommand]
    private async Task RunBenchmarkAsync()
    {
        var dlg = new BenchmarkDialogViewModel(S);
        await S.Dialogs.ShowAsync(dlg);
        if (dlg.CompletedAny) await RefreshAsync();
    }
}
