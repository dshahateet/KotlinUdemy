using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace SkyNova.App.ViewModels.Pages;

public sealed record ThirdPartyComponent(string Name, string License, string Url);

public sealed partial class SettingsViewModel : PageViewModel
{
    private EngineSettings? _loaded;

    public SettingsViewModel(AppServices services) : base(services) { }

    public override string TitleKey => "Nav.Settings";
    public override string Glyph => IconGlyph.Settings;
    public override bool RequiresConnection => false;

    // ---- appearance / language (local) ----
    public List<Option<string>> Languages { get; } = LocalizationService.Languages.Select(l => new Option<string>(l.Code, l.NativeName)).ToList();
    public List<Option<string>> Themes { get; private set; } = new();
    [ObservableProperty] private string _language = "en";
    [ObservableProperty] private string _theme = "System";
    private bool _syncing;

    partial void OnLanguageChanged(string value)
    {
        if (_syncing || value == S.Localization.Language) return;
        S.Provider.GetRequiredService<ShellViewModel>().SetLanguage(value);
    }

    partial void OnThemeChanged(string value)
    {
        if (_syncing || value == S.Theme.ThemeSetting) return;
        S.Provider.GetRequiredService<ShellViewModel>().SetTheme(value);
    }

    // ---- engine (service) ----
    [ObservableProperty] private bool _engineAvailable;
    [ObservableProperty] private string? _engineError;
    [ObservableProperty] private string _stagingFolder = "";
    [ObservableProperty] private double _stagingLimitGb;
    [ObservableProperty] private double _stagingMinFreeGb;
    [ObservableProperty] private double _stagingSpaceFactor;
    [ObservableProperty] private int _maxConcurrentBackups;
    [ObservableProperty] private int _maxConcurrentBackupsPerServer;
    [ObservableProperty] private int _maxConcurrentCompressions;
    [ObservableProperty] private int _maxConcurrentTransfers;
    [ObservableProperty] private int _compressionThreads;
    [ObservableProperty] private int _compressionMaxMemoryMb;
    [ObservableProperty] private bool _lowPriorityCompression;
    [ObservableProperty] private int _globalBandwidthKBps;
    [ObservableProperty] private double _schedulerTickSeconds;
    [ObservableProperty] private double _healthProbeMinutes;
    [ObservableProperty] private double _discoveryMinutes;
    [ObservableProperty] private double _defaultRpoHours;
    [ObservableProperty] private double _defaultRtoHours;
    [ObservableProperty] private int _keepJobHistoryDays;
    [ObservableProperty] private bool _deleteStagedArtifacts;
    [ObservableProperty] private bool _keepLocalBak;
    [ObservableProperty] private string? _validationError;

    // ---- about ----
    public string Version => Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
                             ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? Format.Dash;
    public string Runtime => System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
    public string PreferencesPath => PreferencesService.FilePath;
    public string LogsPath => UiLog.Folder;
    public List<ThirdPartyComponent> Components { get; } = new()
    {
        new("CommunityToolkit.Mvvm", "MIT", "https://github.com/CommunityToolkit/dotnet"),
        new("Microsoft.Extensions.DependencyInjection", "MIT", "https://github.com/dotnet/runtime"),
        new("System.ServiceProcess.ServiceController", "MIT", "https://github.com/dotnet/runtime"),
    };
    public string? NoticesPath
    {
        get
        {
            var p = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.md");
            return File.Exists(p) ? p : null;
        }
    }
    public bool HasNotices => NoticesPath is not null;

    protected override async Task LoadAsync()
    {
        _syncing = true;
        Themes = ThemeService.Themes.Select(t => new Option<string>(t, Loc.T($"Theme.{t}"))).ToList();
        OnPropertyChanged(nameof(Themes));
        Language = S.Localization.Language;
        Theme = S.Theme.ThemeSetting;
        _syncing = false;

        EngineError = null;
        if (!Gateway.IsConnected) { EngineAvailable = false; EngineError = Loc.T("Settings.EngineOffline"); IsEmpty = false; return; }
        try
        {
            var e = await Api.GetEngineSettingsAsync();
            _loaded = e;
            StagingFolder = e.StagingFolder;
            StagingLimitGb = e.StagingLimitBytes / 1073741824.0;
            StagingMinFreeGb = e.StagingMinimumFreeBytes / 1073741824.0;
            StagingSpaceFactor = e.StagingSpaceFactor;
            MaxConcurrentBackups = e.MaxConcurrentBackups;
            MaxConcurrentBackupsPerServer = e.MaxConcurrentBackupsPerServer;
            MaxConcurrentCompressions = e.MaxConcurrentCompressions;
            MaxConcurrentTransfers = e.MaxConcurrentTransfers;
            CompressionThreads = e.CompressionThreads;
            CompressionMaxMemoryMb = e.CompressionMaxMemoryMb;
            LowPriorityCompression = e.LowPriorityCompression;
            GlobalBandwidthKBps = e.GlobalBandwidthKBps;
            SchedulerTickSeconds = e.SchedulerTick.TotalSeconds;
            HealthProbeMinutes = e.HealthProbeInterval.TotalMinutes;
            DiscoveryMinutes = e.DatabaseDiscoveryInterval.TotalMinutes;
            DefaultRpoHours = e.DefaultRpo.TotalHours;
            DefaultRtoHours = e.DefaultRto.TotalHours;
            KeepJobHistoryDays = e.KeepJobHistoryDays;
            DeleteStagedArtifacts = e.DeleteStagedArtifactsAfterSuccess;
            KeepLocalBak = e.KeepLocalBakAfterArchive;
            EngineAvailable = true;
        }
        catch (Exception ex)
        {
            EngineAvailable = false;
            EngineError = ErrorText.From(ErrorText.Unwrap(ex));
        }
        IsEmpty = false;
    }

    private string? Validate()
    {
        if (string.IsNullOrWhiteSpace(StagingFolder) || !Path.IsPathRooted(StagingFolder)) return Loc.T("Settings.Err.Staging");
        if (MaxConcurrentBackups is < 1 or > 64 || MaxConcurrentBackupsPerServer is < 1 or > 16 || MaxConcurrentCompressions is < 1 or > 32 || MaxConcurrentTransfers is < 1 or > 64)
            return Loc.T("Settings.Err.Concurrency");
        if (StagingSpaceFactor is < 1 or > 5) return Loc.F("Validation.Range", 1, 5);
        if (SchedulerTickSeconds is < 5 or > 600) return Loc.F("Validation.Range", 5, 600);
        if (DefaultRpoHours <= 0 || DefaultRtoHours <= 0 || HealthProbeMinutes <= 0 || DiscoveryMinutes <= 0) return Loc.T("Settings.Err.Positive");
        if (StagingLimitGb < 0 || StagingMinFreeGb < 0 || CompressionThreads < 0 || CompressionMaxMemoryMb < 0 || GlobalBandwidthKBps < 0 || KeepJobHistoryDays < 1)
            return Loc.T("Wizard.Err.Negative");
        return null;
    }

    [RelayCommand]
    private async Task SaveEngineAsync()
    {
        ValidationError = Validate();
        if (ValidationError is not null || _loaded is null) return;
        var e = System.Text.Json.JsonSerializer.Deserialize<EngineSettings>(System.Text.Json.JsonSerializer.Serialize(_loaded))!;
        e.StagingFolder = StagingFolder.Trim();
        e.StagingLimitBytes = (long)(StagingLimitGb * 1073741824.0);
        e.StagingMinimumFreeBytes = (long)(StagingMinFreeGb * 1073741824.0);
        e.StagingSpaceFactor = StagingSpaceFactor;
        e.MaxConcurrentBackups = MaxConcurrentBackups;
        e.MaxConcurrentBackupsPerServer = MaxConcurrentBackupsPerServer;
        e.MaxConcurrentCompressions = MaxConcurrentCompressions;
        e.MaxConcurrentTransfers = MaxConcurrentTransfers;
        e.CompressionThreads = CompressionThreads;
        e.CompressionMaxMemoryMb = CompressionMaxMemoryMb;
        e.LowPriorityCompression = LowPriorityCompression;
        e.GlobalBandwidthKBps = GlobalBandwidthKBps;
        e.SchedulerTick = TimeSpan.FromSeconds(SchedulerTickSeconds);
        e.HealthProbeInterval = TimeSpan.FromMinutes(HealthProbeMinutes);
        e.DatabaseDiscoveryInterval = TimeSpan.FromMinutes(DiscoveryMinutes);
        e.DefaultRpo = TimeSpan.FromHours(DefaultRpoHours);
        e.DefaultRto = TimeSpan.FromHours(DefaultRtoHours);
        e.KeepJobHistoryDays = KeepJobHistoryDays;
        e.DeleteStagedArtifactsAfterSuccess = DeleteStagedArtifacts;
        e.KeepLocalBakAfterArchive = KeepLocalBak;
        if (await RunAsync(() => Api.SaveEngineSettingsAsync(e), "Settings.Saved")) _loaded = e;
    }

    [RelayCommand]
    private void ReopenFirstRun() => S.Provider.GetRequiredService<ShellViewModel>().ShowFirstRun();

    [RelayCommand]
    private void OpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (!File.Exists(path)) Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex) { _ = S.Dialogs.ErrorAsync(ex); }
    }

    [RelayCommand]
    private void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true }); }
        catch (Exception ex) { _ = S.Dialogs.ErrorAsync(ex); }
    }
}
