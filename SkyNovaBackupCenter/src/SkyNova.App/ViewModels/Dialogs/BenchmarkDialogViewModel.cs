using SkyNova.Core.Abstractions;

namespace SkyNova.App.ViewModels.Dialogs;

public sealed record BackupOption(BackupRecord Record, string Text)
{
    public override string ToString() => Text;
}

/// <summary>Runs a compression benchmark on a cataloged backup and shows size vs. speed for each candidate.</summary>
public sealed partial class BenchmarkDialogViewModel : DialogViewModel
{
    private readonly AppServices _s;
    private CancellationTokenSource? _cts;

    public BenchmarkDialogViewModel(AppServices services)
    {
        _s = services;
        Title = Loc.T("Benchmark.Title");
        foreach (var level in Enum.GetValues<CompressionLevel>().Where(l => l != CompressionLevel.Automatic))
            Levels.Add(new Selectable<CompressionLevel>(level, Loc.Enum(level), level is CompressionLevel.Fast or CompressionLevel.Balanced or CompressionLevel.High));
    }

    public override double DialogWidth => 860;

    public ObservableCollection<BackupOption> Backups { get; } = new();
    public ObservableCollection<Selectable<ArchiveFormat>> Formats { get; } = new();
    public ObservableCollection<Selectable<CompressionLevel>> Levels { get; } = new();
    public ObservableCollection<BenchmarkResult> Results { get; } = new();

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RunCommand))] private BackupOption? _selectedBackup;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RunCommand))] private bool _isRunning;
    [ObservableProperty] private bool _isLoadingLists = true;
    [ObservableProperty] private string? _statusText;
    [ObservableProperty] private string? _problemText;
    [ObservableProperty] private List<NamedValue> _sizeChart = new();
    [ObservableProperty] private List<NamedValue> _speedChart = new();

    public bool CompletedAny { get; private set; }
    public bool HasResults => Results.Count > 0;

    public override async void OnOpened()
    {
        try
        {
            var backups = await _s.Gateway.Api.QueryCatalogAsync(new CatalogQuery { Take = 300 });
            foreach (var b in backups.OrderByDescending(b => b.EndUtc))
                Backups.Add(new BackupOption(b, $"{b.DatabaseName} · {b.ServerName} · {Loc.Enum(b.BackupType)} · {Format.DateTime(b.EndUtc)} · {Format.Bytes(b.BackupSizeBytes)}"));
            SelectedBackup = Backups.FirstOrDefault();

            var engines = await _s.Gateway.Api.GetAvailableCompressionEnginesAsync();
            foreach (var name in engines)
            {
                if (!Enum.TryParse<ArchiveFormat>(name, true, out var f) || f is ArchiveFormat.None or ArchiveFormat.NativeOnly or ArchiveFormat.Smart) continue;
                if (Formats.Any(x => x.Value == f)) continue;
                Formats.Add(new Selectable<ArchiveFormat>(f, Loc.Enum(f), true));
            }
            if (Formats.Count == 0) ProblemText = Loc.T("Benchmark.NoEngines");
            if (Backups.Count == 0) ProblemText = Loc.T("Benchmark.NoBackups");
        }
        catch (Exception ex)
        {
            ProblemText = Infrastructure.ErrorText.From(ex);
        }
        finally
        {
            IsLoadingLists = false;
        }
    }

    private bool CanRun() => !IsRunning && SelectedBackup is not null;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunAsync()
    {
        var candidates = (from f in Formats where f.IsSelected
                          from l in Levels where l.IsSelected
                          select new BenchmarkCandidate(f.Value, l.Value)).ToList();
        if (candidates.Count == 0) { ProblemText = Loc.T("Benchmark.PickCandidates"); return; }
        ProblemText = null;
        Results.Clear();
        OnPropertyChanged(nameof(HasResults));
        IsRunning = true;
        IsBusy = true;
        _cts = new CancellationTokenSource();
        try
        {
            var backupId = SelectedBackup!.Record.Id;
            var benchmarkId = await _s.Gateway.Api.RunBenchmarkAsync(new BenchmarkRequest { BackupId = backupId, Candidates = candidates });
            StatusText = Loc.F("Benchmark.Running", 0, candidates.Count);
            var deadline = DateTime.UtcNow.AddHours(2);
            while (!_cts.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), _cts.Token);
                var all = await _s.Gateway.Api.GetBenchmarkResultsAsync(backupId);
                var mine = all.Where(r => r.BenchmarkId == benchmarkId).ToList();
                if (mine.Count != Results.Count)
                {
                    Results.Clear();
                    foreach (var r in mine.OrderBy(r => r.OutputBytes)) Results.Add(r);
                    OnPropertyChanged(nameof(HasResults));
                    var ok = mine.Where(r => string.IsNullOrEmpty(r.Error)).ToList();
                    SizeChart = ok.Select(r => new NamedValue($"{Loc.Enum(r.Format)} · {Loc.Enum(r.Level)}", r.OutputBytes)).ToList();
                    SpeedChart = ok.Select(r => new NamedValue($"{Loc.Enum(r.Format)} · {Loc.Enum(r.Level)}", Math.Round(r.MBps, 1))).ToList();
                }
                StatusText = Loc.F("Benchmark.Running", mine.Count, candidates.Count);
                if (mine.Count >= candidates.Count) break;
            }
            CompletedAny = Results.Count > 0;
            StatusText = Results.Count >= candidates.Count ? Loc.T("Benchmark.Done") : Loc.T("Benchmark.Stopped");
        }
        catch (OperationCanceledException)
        {
            StatusText = Loc.T("Benchmark.Stopped");
            CompletedAny = Results.Count > 0;
        }
        catch (Exception ex)
        {
            ProblemText = Infrastructure.ErrorText.From(ex);
        }
        finally
        {
            IsRunning = false;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void StopWatching() => _cts?.Cancel();

    public override void Cancel()
    {
        _cts?.Cancel();
        IsBusy = false;
        base.Cancel();
    }
}
