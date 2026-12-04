namespace SkyNova.App.ViewModels.Pages;

public sealed class DiagnosticGroup(string area, List<DiagnosticCheck> checks)
{
    public string Area { get; } = area;
    public List<DiagnosticCheck> Checks { get; } = checks;
    public int Failed => Checks.Count(c => !c.Passed);
    public Tone Tone => Checks.Any(c => !c.Passed && c.Severity == Severity.Error) ? Tone.Danger
        : Checks.Any(c => !c.Passed) ? Tone.Warning : Tone.Success;
    public string Summary => Failed == 0 ? Loc.T("Diag.AllPassed") : Loc.F("Diag.FailedCount", Failed, Checks.Count);
}

public sealed partial class DiagnosticsViewModel : PageViewModel
{
    public DiagnosticsViewModel(AppServices services) : base(services) { }

    public override string TitleKey => "Nav.Diagnostics";
    public override string Glyph => IconGlyph.Diagnostics;
    protected override bool ReloadOnNavigate => false;

    public ObservableCollection<DiagnosticGroup> Groups { get; } = new();
    [ObservableProperty] private DateTimeOffset? _lastRun;
    [ObservableProperty] private int _passed;
    [ObservableProperty] private int _warnings;
    [ObservableProperty] private int _errors;
    [ObservableProperty] private ServiceStatusInfo? _status;
    [ObservableProperty] private bool _onlyProblems;
    private List<DiagnosticCheck> _all = new();

    partial void OnOnlyProblemsChanged(bool value) => Group();

    protected override async Task LoadAsync()
    {
        Status = await Api.GetServiceStatusAsync();
        IsEmpty = false;
    }

    [RelayCommand]
    private async Task RunChecksAsync()
    {
        IsBusy = true;
        try
        {
            _all = await Api.RunDiagnosticsAsync();
            LastRun = DateTimeOffset.UtcNow;
            Passed = _all.Count(c => c.Passed);
            Warnings = _all.Count(c => !c.Passed && c.Severity <= Severity.Warning);
            Errors = _all.Count(c => !c.Passed && c.Severity == Severity.Error);
            Group();
            Status = await Api.GetServiceStatusAsync();
        }
        catch (Exception ex) { await S.Dialogs.ErrorAsync(ex); }
        finally { IsBusy = false; }
    }

    private void Group()
    {
        Groups.Clear();
        foreach (var g in _all.Where(c => !OnlyProblems || !c.Passed).GroupBy(c => c.Area).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
            Groups.Add(new DiagnosticGroup(g.Key, g.OrderBy(c => c.Passed).ThenByDescending(c => c.Severity).ToList()));
    }

    [RelayCommand]
    private async Task ExportPackageAsync()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = Loc.T("Diag.PickFolder") };
        if (dlg.ShowDialog() != true) return;
        string? path = null;
        if (await RunAsync(async () => path = await Api.ExportDiagnosticPackageAsync(dlg.FolderName)) && path is not null)
        {
            S.Toasts.Success(Loc.T("Diag.Exported"), path);
            await S.Dialogs.AlertAsync(Loc.T("Diag.Exported"), Loc.F("Diag.ExportedBody", path), Tone.Success);
        }
    }

    [RelayCommand]
    private void OpenUiLogs()
    {
        try
        {
            Directory.CreateDirectory(UiLog.Folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = UiLog.Folder, UseShellExecute = true });
        }
        catch (Exception ex) { _ = S.Dialogs.ErrorAsync(ex); }
    }
}
