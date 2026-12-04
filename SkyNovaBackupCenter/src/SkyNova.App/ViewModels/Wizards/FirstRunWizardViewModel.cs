using Microsoft.Extensions.DependencyInjection;
using SkyNova.App.ViewModels.Dialogs;
using SkyNova.App.ViewModels.Pages;

namespace SkyNova.App.ViewModels.Wizards;

/// <summary>
/// 17-step guided setup shown on first start (and from Settings). Every step talks to the real service; optional steps can be
/// skipped. The test backup only runs after the operator ticks an explicit approval box.
/// </summary>
public sealed partial class FirstRunWizardViewModel : ObservableObject
{
    private static readonly string[] StepKeys =
    {
        "FirstRun.Step.Welcome", "FirstRun.Step.Service", "FirstRun.Step.Role", "FirstRun.Step.Server", "FirstRun.Step.Discover",
        "FirstRun.Step.Staging", "FirstRun.Step.Engine", "FirstRun.Step.Destination", "FirstRun.Step.Cloud", "FirstRun.Step.Encryption",
        "FirstRun.Step.Notifications", "FirstRun.Step.Plan", "FirstRun.Step.Retention", "FirstRun.Step.RecoveryTest", "FirstRun.Step.TestBackup",
        "FirstRun.Step.Monitor", "FirstRun.Step.Finish",
    };

    private readonly AppServices _s;

    public FirstRunWizardViewModel(AppServices services)
    {
        _s = services;
        Steps = StepKeys.Select((k, i) => new WizardStep(i, k)).ToList();
        Steps[0].IsCurrent = true;
        Languages = LocalizationService.Languages.Select(l => new Option<string>(l.Code, l.NativeName)).ToList();
        Themes = ThemeService.Themes.Select(t => new Option<string>(t, Loc.T($"Theme.{t}"))).ToList();
        _language = _s.Localization.Language;
        _theme = _s.Theme.ThemeSetting;
        _s.Gateway.ProgressReceived += OnProgress;
        _s.Gateway.JobChanged += OnJobChanged;
        _s.Gateway.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ServiceGateway.IsConnected)) OnPropertyChanged(nameof(IsConnected)); };
    }

    public event Action? Closed;

    public ServiceGateway Gateway => _s.Gateway;
    public List<WizardStep> Steps { get; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CurrentStep), nameof(IsFirst), nameof(IsLast), nameof(StepCounter), nameof(IsOptional))]
    private int _stepIndex;
    [ObservableProperty] private string? _stepError;
    [ObservableProperty] private bool _isBusy;
    public WizardStep CurrentStep => Steps[StepIndex];
    public bool IsFirst => StepIndex == 0;
    public bool IsLast => StepIndex == Steps.Count - 1;
    public string StepCounter => Loc.F("Wizard.StepOf", StepIndex + 1, Steps.Count);
    public bool IsOptional => StepIndex is 5 or 6 or 7 or 8 or 9 or 10 or 11 or 13 or 14 or 15;
    public bool IsConnected => _s.Gateway.IsConnected;

    partial void OnStepIndexChanged(int value)
    {
        foreach (var s in Steps) s.IsCurrent = s.Index == value;
        StepError = null;
        _ = EnterStepAsync(value);
    }

    private async Task EnterStepAsync(int index)
    {
        try
        {
            switch (index)
            {
                case 2: await LoadRoleAsync(); break;
                case 3: case 4: case 14: await LoadServersAsync(); break;
                case 6: await LoadEngineAsync(); break;
                case 7: case 11: await LoadCountsAsync(); break;
            }
        }
        catch (Exception ex) { StepError = ErrorText.From(ErrorText.Unwrap(ex)); }
    }

    [RelayCommand]
    private void Next()
    {
        StepError = Validate(StepIndex);
        if (StepError is not null) return;
        Steps[StepIndex].IsDone = true;
        if (!IsLast) StepIndex++;
    }

    [RelayCommand]
    private void Skip()
    {
        if (!IsOptional) return;
        if (!IsLast) StepIndex++;
    }

    [RelayCommand]
    private void Back() { if (!IsFirst) StepIndex--; }

    [RelayCommand]
    private void GoToStep(WizardStep? step)
    {
        if (step is null) return;
        if (step.Index <= StepIndex || Steps.Take(step.Index).All(s => s.IsDone || s.Index >= 5)) StepIndex = step.Index;
    }

    private string? Validate(int index) => index switch
    {
        1 when !IsConnected => Loc.T("FirstRun.Err.Service"),
        3 when Servers.Count == 0 => Loc.T("FirstRun.Err.Server"),
        14 when TestJobId is null && TestRequested => Loc.T("FirstRun.Err.TestPending"),
        _ => null,
    };

    // ---- 1 welcome ----
    public List<Option<string>> Languages { get; }
    public List<Option<string>> Themes { get; }
    [ObservableProperty] private string _language;
    [ObservableProperty] private string _theme;
    partial void OnLanguageChanged(string value) { if (value != _s.Localization.Language) _s.Provider.GetRequiredService<ShellViewModel>().SetLanguage(value); }
    partial void OnThemeChanged(string value) { if (value != _s.Theme.ThemeSetting) _s.Provider.GetRequiredService<ShellViewModel>().SetTheme(value); }

    // ---- 2 service ----
    [RelayCommand]
    private async Task RetryConnectAsync()
    {
        IsBusy = true;
        try { await _s.Gateway.ConnectAsync(); OnPropertyChanged(nameof(IsConnected)); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void OpenServiceManagement()
    {
        _s.Navigation.NavigateTo<ServiceManagementViewModel>();
        Close(completed: false);
    }

    // ---- 3 role ----
    [ObservableProperty] private string? _roleText;
    [ObservableProperty] private string? _roleHint;
    [ObservableProperty] private bool _isAdmin;
    private async Task LoadRoleAsync()
    {
        var me = await _s.Gateway.Api.WhoAmIAsync();
        RoleText = $"{me.AccountName} · {Loc.Enum(me.Role)}";
        RoleHint = Loc.T($"Role.Hint.{me.Role}");
        IsAdmin = me.Role == UserRole.Administrator;
    }

    // ---- 4/5 servers & databases ----
    public ObservableCollection<ServerRow> Servers { get; } = new();
    public ObservableCollection<DatabaseRow> Databases { get; } = new();
    [ObservableProperty] private ServerRow? _selectedServer;

    private async Task LoadServersAsync()
    {
        var list = await _s.Gateway.Api.GetServersAsync();
        var keep = SelectedServer?.Server.Id;
        Servers.Clear();
        foreach (var s in list) Servers.Add(s);
        SelectedServer = Servers.FirstOrDefault(s => s.Server.Id == keep) ?? Servers.FirstOrDefault();
        if (StepIndex is 4 or 14 && SelectedServer is not null) await LoadDatabasesAsync(false);
    }

    partial void OnSelectedServerChanged(ServerRow? value) { if (StepIndex is 4 or 14 && value is not null) _ = LoadDatabasesAsync(false); }

    [RelayCommand]
    private async Task AddServerAsync()
    {
        var dlg = new ServerEditorDialogViewModel(_s, null);
        if (await _s.Dialogs.ShowAsync(dlg))
        {
            await LoadServersAsync();
            if (dlg.Saved is { } saved) SelectedServer = Servers.FirstOrDefault(s => s.Server.Id == saved.Id) ?? SelectedServer;
        }
    }

    [RelayCommand]
    private Task DiscoverAsync() => LoadDatabasesAsync(true);

    private async Task LoadDatabasesAsync(bool refresh)
    {
        if (SelectedServer is null) return;
        IsBusy = true;
        StepError = null;
        try
        {
            var list = refresh ? await _s.Gateway.Api.RefreshDatabasesAsync(SelectedServer.Server.Id) : await _s.Gateway.Api.GetDatabasesAsync(SelectedServer.Server.Id);
            Databases.Clear();
            foreach (var d in list.OrderBy(d => d.Info.IsSystem).ThenBy(d => d.Info.Name, StringComparer.CurrentCultureIgnoreCase)) Databases.Add(d);
            TestDatabase ??= Databases.FirstOrDefault(d => !d.Info.IsSystem);
        }
        catch (Exception ex) { StepError = ErrorText.From(ErrorText.Unwrap(ex)); }
        finally { IsBusy = false; }
    }

    // ---- 6 staging ----
    public ObservableCollection<CheckItem> StagingChecks { get; } = new();
    [RelayCommand]
    private async Task TestStagingAsync()
    {
        if (SelectedServer is null) { StepError = Loc.T("FirstRun.Err.Server"); return; }
        IsBusy = true;
        StagingChecks.Clear();
        try
        {
            foreach (var c in await _s.Gateway.Api.TestServerStagingAsync(SelectedServer.Server.Id)) StagingChecks.Add(CheckItem.From(c));
        }
        catch (Exception ex) { StepError = ErrorText.From(ErrorText.Unwrap(ex)); }
        finally { IsBusy = false; }
    }

    // ---- 7 engine ----
    private EngineSettings? _engine;
    [ObservableProperty] private string _stagingFolder = "";
    [ObservableProperty] private int _maxConcurrentBackups;
    private async Task LoadEngineAsync()
    {
        _engine = await _s.Gateway.Api.GetEngineSettingsAsync();
        StagingFolder = _engine.StagingFolder;
        MaxConcurrentBackups = _engine.MaxConcurrentBackups;
    }

    [RelayCommand]
    private async Task SaveEngineAsync()
    {
        if (_engine is null) return;
        if (string.IsNullOrWhiteSpace(StagingFolder) || !Path.IsPathRooted(StagingFolder)) { StepError = Loc.T("Settings.Err.Staging"); return; }
        _engine.StagingFolder = StagingFolder.Trim();
        _engine.MaxConcurrentBackups = Math.Clamp(MaxConcurrentBackups, 1, 64);
        IsBusy = true;
        try { await _s.Gateway.Api.SaveEngineSettingsAsync(_engine); _s.Toasts.Success(Loc.T("Settings.Saved")); }
        catch (Exception ex) { StepError = ErrorText.From(ErrorText.Unwrap(ex)); }
        finally { IsBusy = false; }
    }

    // ---- 8..12 open the regular editors ----
    [ObservableProperty] private int _destinationCount;
    [ObservableProperty] private int _planCount;
    [ObservableProperty] private int _accountCount;
    [ObservableProperty] private int _channelCount;
    [ObservableProperty] private int _keyCount;

    private async Task LoadCountsAsync()
    {
        DestinationCount = (await _s.Gateway.Api.GetDestinationsAsync()).Count;
        PlanCount = (await _s.Gateway.Api.GetPlansAsync()).Count;
        AccountCount = (await _s.Gateway.Api.GetCloudAccountsAsync()).Count;
        ChannelCount = (await _s.Gateway.Api.GetNotificationChannelsAsync()).Count;
    }

    [RelayCommand]
    private async Task AddDestinationAsync()
    {
        var accounts = await _s.Gateway.Api.GetCloudAccountsAsync();
        var dlg = new DestinationEditorViewModel(_s, null, accounts);
        _ = dlg.LoadUsbAsync();
        if (await _s.Dialogs.ShowAsync(dlg)) await LoadCountsAsync();
    }

    [RelayCommand]
    private async Task AddCloudAccountAsync()
    {
        if (await _s.Dialogs.ShowAsync(new CloudAccountDialogViewModel(_s, null))) await LoadCountsAsync();
    }

    [RelayCommand]
    private async Task CreateKeyAsync()
    {
        var dlg = new TextInputDialogViewModel(Loc.T("Security.CreateKeyTitle"), Loc.T("Security.KeyName"), $"key-{DateTime.Now:yyyyMMdd}", Loc.T("Security.CreateKeyHint"));
        if (!await _s.Dialogs.ShowAsync(dlg) || string.IsNullOrWhiteSpace(dlg.Text)) return;
        try
        {
            await _s.Gateway.Api.CreateEncryptionKeyAsync(dlg.Text.Trim());
            KeyCount++;
            _s.Toasts.Success(Loc.T("Security.KeyCreated"));
        }
        catch (Exception ex) { await _s.Dialogs.ErrorAsync(ex); }
    }

    [RelayCommand]
    private async Task ExportKitAsync()
    {
        var save = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("Security.ExportKit"), FileName = $"SkyNova-RecoveryKit-{DateTime.Now:yyyyMMdd}.snkit",
            Filter = Loc.T("Security.KitFilter") + "|*.snkit", DefaultExt = ".snkit",
        };
        if (save.ShowDialog() != true) return;
        var pass = new PassphraseDialogViewModel(Loc.T("Security.ExportKit"), Loc.T("Security.KitPassphraseHint"), requireConfirmation: true);
        if (!await _s.Dialogs.ShowAsync(pass)) return;
        var phrase = pass.Passphrase ?? "";
        pass.Passphrase = "";
        try { await _s.Gateway.Api.ExportRecoveryKitAsync(save.FileName, phrase); _s.Toasts.Success(Loc.T("Security.KitExported")); }
        catch (Exception ex) { await _s.Dialogs.ErrorAsync(ex); }
    }

    [RelayCommand]
    private async Task AddChannelAsync()
    {
        if (await _s.Dialogs.ShowAsync(new ChannelEditorViewModel(_s, null))) await LoadCountsAsync();
    }

    [RelayCommand]
    private async Task CreatePlanAsync()
    {
        var wizard = _s.Provider.GetRequiredService<PlanWizardViewModel>();
        var init = wizard.InitializeAsync(null);
        var show = _s.Dialogs.ShowAsync(wizard);
        await init;
        if (await show) await LoadCountsAsync();
    }

    [RelayCommand]
    private void OpenRecoveryTesting()
    {
        _s.Navigation.NavigateTo<RecoveryTestingViewModel>();
        Close(completed: true);
    }

    // ---- 15/16 test backup ----
    [ObservableProperty] private DatabaseRow? _testDatabase;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RunTestBackupCommand))] private bool _testApproved;
    [ObservableProperty] private bool _testRequested;
    [ObservableProperty] private Guid? _testJobId;
    [ObservableProperty] private LiveJobItem? _testProgress;
    [ObservableProperty] private BackupJob? _testResult;

    private bool CanRunTest() => TestApproved && TestDatabase is not null && TestJobId is null;

    [RelayCommand(CanExecute = nameof(CanRunTest))]
    private async Task RunTestBackupAsync()
    {
        if (TestDatabase is null || SelectedServer is null) return;
        IsBusy = true;
        TestRequested = true;
        try
        {
            TestJobId = await _s.Gateway.Api.BackupNowAsync(new BackupNowRequest
            {
                ServerId = TestDatabase.Info.ServerId, DatabaseName = TestDatabase.Info.Name,
                BackupType = BackupType.Full, CopyOnly = true, Confirmed = true,
            });
            _s.Toasts.Info(Loc.T("BackupNow.Started"), TestDatabase.Info.Name);
            StepIndex = 15;
        }
        catch (Exception ex) { StepError = ErrorText.From(ErrorText.Unwrap(ex)); TestRequested = false; }
        finally { IsBusy = false; RunTestBackupCommand.NotifyCanExecuteChanged(); }
    }

    private void OnProgress(JobProgress p)
    {
        if (p.JobId != TestJobId) return;
        if (TestProgress is null) TestProgress = new LiveJobItem(p, SelectedServer is null ? "" : Options.ServerName(SelectedServer.Server));
        else TestProgress.Update(p);
    }

    private void OnJobChanged(BackupJob job)
    {
        if (job.Id != TestJobId || job.Status < JobStatus.Completed) return;
        TestResult = job;
    }

    // ---- 17 finish ----
    [RelayCommand]
    private void Finish() => Close(completed: true);

    [RelayCommand]
    private async Task CloseWizardAsync()
    {
        if (!await _s.Dialogs.ConfirmAsync(Loc.T("FirstRun.CloseTitle"), Loc.T("FirstRun.CloseBody"), Loc.T("FirstRun.CloseConfirm"))) return;
        Close(completed: true);
    }

    private void Close(bool completed)
    {
        if (completed) _s.Preferences.Update(p => p.FirstRunCompleted = true);
        _s.Gateway.ProgressReceived -= OnProgress;
        _s.Gateway.JobChanged -= OnJobChanged;
        Closed?.Invoke();
        if (completed) _ = _s.Navigation.Current?.RefreshAsync();
    }
}
