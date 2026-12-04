using SkyNova.App.ViewModels.Dialogs;
using SkyNova.Core.Naming;
using NamingTemplate = SkyNova.Core.Naming.FileNameTemplate;

using Fmt = SkyNova.App.Infrastructure.Format;

namespace SkyNova.App.ViewModels.Wizards;

public sealed record PlanPreset(string Key, string Title, string Description);

/// <summary>
/// 14-step plan editor. Every value maps 1:1 to <see cref="BackupPlan"/>; nothing is invented client side.
/// Shown as a large in-window dialog.
/// </summary>
public sealed partial class PlanWizardViewModel : DialogViewModel
{
    private static readonly string[] StepKeys =
    {
        "Wizard.Step.General", "Wizard.Step.Servers", "Wizard.Step.Databases", "Wizard.Step.Schedules", "Wizard.Step.Compression",
        "Wizard.Step.Encryption", "Wizard.Step.Destinations", "Wizard.Step.Transfer", "Wizard.Step.Retention", "Wizard.Step.Verification",
        "Wizard.Step.Notifications", "Wizard.Step.Naming", "Wizard.Step.Advanced", "Wizard.Step.Review",
    };

    private readonly AppServices _s;
    private BackupPlan _plan = new();
    private bool _isNew = true;

    public PlanWizardViewModel(AppServices services)
    {
        _s = services;
        Steps = StepKeys.Select((k, i) => new WizardStep(i, k)).ToList();
        Presets = new()
        {
            new("daily", Loc.T("Preset.DailyFull"), Loc.T("Preset.DailyFullHint")),
            new("fdl", Loc.T("Preset.FullDiffLog"), Loc.T("Preset.FullDiffLogHint")),
            new("weekly", Loc.T("Preset.WeeklyFullDailyDiff"), Loc.T("Preset.WeeklyFullDailyDiffHint")),
            new("hourly", Loc.T("Preset.HourlyCopy"), Loc.T("Preset.HourlyCopyHint")),
        };
        Tokens = TemplateEngine.Tokens.Select(t => new Option<string>(t, "{" + t + "}")).ToList();
        Formats = Options.ForEnum<ArchiveFormat>(ArchiveFormat.None);
        Levels = Options.ForEnum<CompressionLevel>();
        TransferModes = Options.ForEnum<TransferMode>();
        MissedPolicies = Options.ForEnum<MissedRunPolicy>();
        TimeZones = TimeZoneInfo.GetSystemTimeZones().Select(z => new Option<string>(z.Id, z.DisplayName)).ToList();
        Title = Loc.T("Plans.NewPlan");
    }

    public override double DialogWidth => 1040;
    public Guid? SavedPlanId { get; private set; }

    // ---------- navigation ----------
    public List<WizardStep> Steps { get; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsFirst), nameof(IsLast), nameof(CurrentStep), nameof(StepCounter))]
    private int _stepIndex;
    [ObservableProperty] private string? _stepError;
    [ObservableProperty] private bool _isLoadingData = true;
    [ObservableProperty] private string? _loadError;
    public WizardStep CurrentStep => Steps[StepIndex];
    public bool IsFirst => StepIndex == 0;
    public bool IsLast => StepIndex == Steps.Count - 1;
    public string StepCounter => Loc.F("Wizard.StepOf", StepIndex + 1, Steps.Count);

    partial void OnStepIndexChanged(int value)
    {
        foreach (var s in Steps) { s.IsCurrent = s.Index == value; }
        StepError = null;
        if (value == Steps.Count - 1) _ = RefreshReviewAsync();
        if (value == 8) RetentionPreview.Clear();
    }

    [RelayCommand]
    private void Next()
    {
        StepError = ValidateStep(StepIndex);
        if (StepError is not null) return;
        Steps[StepIndex].IsDone = true;
        if (!IsLast) StepIndex++;
    }

    [RelayCommand]
    private void Back()
    {
        if (!IsFirst) StepIndex--;
    }

    [RelayCommand]
    private void GoToStep(WizardStep? step)
    {
        if (step is null || step.Index == StepIndex) return;
        if (step.Index > StepIndex)
        {
            for (var i = StepIndex; i < step.Index; i++)
            {
                var err = ValidateStep(i);
                if (err is not null) { StepIndex = i; StepError = err; return; }
                Steps[i].IsDone = true;
            }
        }
        StepIndex = step.Index;
    }

    // ---------- step 1: general ----------
    public List<PlanPreset> Presets { get; }
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string? _description;
    [ObservableProperty] private int _priority = 5;
    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private bool _isNewPlan = true;

    [RelayCommand]
    private void ApplyPreset(PlanPreset? preset)
    {
        if (preset is null) return;
        Schedules.Clear();
        ScheduleRule R(ScheduleKind k, BackupType t, bool copyOnly, params TimeOnly[] times) =>
            new() { Kind = k, BackupType = t, CopyOnly = copyOnly, TimesOfDay = times.ToList() };
        switch (preset.Key)
        {
            case "daily":
                AddRule(R(ScheduleKind.Daily, BackupType.Full, true, new TimeOnly(1, 0)));
                break;
            case "fdl":
                var weekly = R(ScheduleKind.Weekly, BackupType.Full, false, new TimeOnly(1, 0));
                weekly.DaysOfWeek.Add(DayOfWeek.Friday);
                AddRule(weekly);
                var diff = R(ScheduleKind.Daily, BackupType.Differential, false, new TimeOnly(1, 0));
                diff.DaysOfWeek.AddRange(Enum.GetValues<DayOfWeek>().Where(d => d != DayOfWeek.Friday));
                AddRule(diff);
                AddRule(new ScheduleRule { Kind = ScheduleKind.EveryMinutes, BackupType = BackupType.Log, CopyOnly = false, Interval = 30, TimesOfDay = new() });
                break;
            case "weekly":
                var wf = R(ScheduleKind.Weekly, BackupType.Full, false, new TimeOnly(2, 0)); // differential base must be a non-copy-only full
                wf.DaysOfWeek.Add(DayOfWeek.Friday);
                AddRule(wf);
                var dd = R(ScheduleKind.Daily, BackupType.Differential, false, new TimeOnly(2, 0));
                dd.DaysOfWeek.AddRange(Enum.GetValues<DayOfWeek>().Where(d => d != DayOfWeek.Friday));
                AddRule(dd);
                break;
            case "hourly":
                AddRule(new ScheduleRule { Kind = ScheduleKind.EveryHours, BackupType = BackupType.Full, CopyOnly = true, Interval = 4, TimesOfDay = new() });
                break;
        }
        if (string.IsNullOrWhiteSpace(Name)) Name = preset.Title;
        _s.Toasts.Info(Loc.T("Preset.Applied"), preset.Title);
    }

    // ---------- step 2/3: servers & databases ----------
    public ObservableCollection<PlanServerItem> Servers { get; } = new();
    public IEnumerable<PlanServerItem> SelectedServers => Servers.Where(s => s.IsSelected);
    [ObservableProperty] private int _databaseCount;

    private void OnTargetsChanged()
    {
        DatabaseCount = Servers.Sum(s => s.EffectiveCount);
        OnPropertyChanged(nameof(SelectedServers));
    }

    // ---------- step 4: schedules ----------
    public ObservableCollection<ScheduleRuleItem> Schedules { get; } = new();
    [ObservableProperty] private bool _chainImpactAcknowledged;
    [ObservableProperty] private bool _requiresChainAck;
    public ObservableCollection<ScheduleOccurrence> SchedulePreview { get; } = new();
    [ObservableProperty] private bool _isPreviewing;

    private void AddRule(ScheduleRule rule) => Schedules.Add(new ScheduleRuleItem(rule, OnSchedulesChanged));

    private void OnSchedulesChanged()
    {
        RequiresChainAck = Schedules.Any(s => s.AffectsChains);
    }

    [RelayCommand]
    private void AddSchedule() { AddRule(new ScheduleRule()); OnSchedulesChanged(); }

    [RelayCommand]
    private void RemoveSchedule(ScheduleRuleItem? item)
    {
        if (item is null) return;
        Schedules.Remove(item);
        OnSchedulesChanged();
    }

    [RelayCommand]
    private async Task PreviewScheduleAsync()
    {
        var err = ValidateStep(3);
        if (err is not null) { StepError = err; return; }
        IsPreviewing = true;
        try
        {
            var list = await _s.Gateway.Api.PreviewScheduleAsync(Build(), 20);
            SchedulePreview.Clear();
            foreach (var o in list) SchedulePreview.Add(o);
        }
        catch (Exception ex) { StepError = ErrorText.From(ErrorText.Unwrap(ex)); }
        finally { IsPreviewing = false; }
    }

    // ---------- step 5: compression ----------
    public List<Option<ArchiveFormat>> Formats { get; private set; }
    public List<Option<CompressionLevel>> Levels { get; }
    [ObservableProperty] private bool _useNativeCompression = true;
    [ObservableProperty] private ArchiveFormat _format = ArchiveFormat.Smart;
    [ObservableProperty] private CompressionLevel _level = CompressionLevel.Automatic;
    [ObservableProperty] private double _minimumAdditionalSavings = 5;
    [ObservableProperty] private int _maxThreads;
    [ObservableProperty] private int _maxMemoryMb;
    [ObservableProperty] private bool _lowPriority = true;
    [ObservableProperty] private int _maxTransferSize;
    public string FormatHint => Loc.T($"Format.Hint.{Format}");
    partial void OnFormatChanged(ArchiveFormat value) { OnPropertyChanged(nameof(FormatHint)); OnPropertyChanged(nameof(NamingPreview)); }

    // ---------- step 6: encryption ----------
    [ObservableProperty] private bool _encryptArchive;
    [ObservableProperty] private List<Option<string?>> _keyOptions = new();
    [ObservableProperty] private string? _keyId;
    [ObservableProperty] private bool _keysUnavailable;
    [ObservableProperty] private string? _sqlCertificateName;
    [ObservableProperty] private string _sqlAlgorithm = "AES_256";
    public List<string> SqlAlgorithms { get; } = new() { "AES_128", "AES_192", "AES_256", "TRIPLE_DES_3KEY" };

    // ---------- step 7: destinations ----------
    public ObservableCollection<PlanDestinationItem> Destinations { get; } = new();
    private void OnDestinationsChanged() { }

    // ---------- step 8: transfer & retry ----------
    public List<Option<TransferMode>> TransferModes { get; }
    [ObservableProperty] private TransferMode _transferMode = TransferMode.Parallel;
    [ObservableProperty] private int _retryAttempts = 4;
    [ObservableProperty] private double _retryInitialMinutes = 1;
    [ObservableProperty] private double _retryBackoff = 2;
    [ObservableProperty] private double _retryMaxMinutes = 30;

    // ---------- step 9: retention ----------
    [ObservableProperty] private bool _retentionEnabled;
    [ObservableProperty] private int? _keepLastCount;
    [ObservableProperty] private int? _keepLastDays;
    [ObservableProperty] private int? _keepDaily;
    [ObservableProperty] private int? _keepWeekly;
    [ObservableProperty] private int? _keepMonthly;
    [ObservableProperty] private int? _keepYearly;
    [ObservableProperty] private double? _minimumFreeGb;
    [ObservableProperty] private bool _retentionReviewed;
    [ObservableProperty] private string? _retentionApprovedText;
    public ObservableCollection<RetentionPreviewRow> RetentionPreview { get; } = new();
    [ObservableProperty] private string? _retentionSummary;
    [ObservableProperty] private bool _retentionPreviewLoaded;
    partial void OnRetentionEnabledChanged(bool value) { RetentionReviewed = false; RetentionPreviewLoaded = false; }

    [RelayCommand]
    private async Task PreviewRetentionAsync()
    {
        IsBusy = true;
        try
        {
            var rows = await _s.Gateway.Api.PreviewRetentionAsync(Build());
            RetentionPreview.Clear();
            foreach (var r in rows.OrderBy(r => r.Keep).ThenByDescending(r => r.EndUtc)) RetentionPreview.Add(r);
            var del = rows.Where(r => !r.Keep).ToList();
            RetentionSummary = Loc.F("Retention.PreviewSummary", rows.Count - del.Count, del.Count, Fmt.Bytes(del.Sum(r => r.SizeBytes)));
            RetentionPreviewLoaded = true;
        }
        catch (Exception ex) { StepError = ErrorText.From(ErrorText.Unwrap(ex)); }
        finally { IsBusy = false; }
    }

    // ---------- step 10: verification ----------
    [ObservableProperty] private bool _backupWithChecksum = true;
    [ObservableProperty] private bool _restoreVerifyOnly = true;
    [ObservableProperty] private bool _verifyArchive = true;
    [ObservableProperty] private bool _verifyDestinations = true;
    [ObservableProperty] private bool _downloadVerifyCloud;

    // ---------- step 11: notifications ----------
    [ObservableProperty] private bool _notifyOnSuccess;
    [ObservableProperty] private bool _notifyOnFailure = true;
    [ObservableProperty] private bool _notifyOnPartial = true;
    public ObservableCollection<Selectable<Guid>> Channels { get; } = new();

    // ---------- step 12: naming ----------
    public List<Option<string>> Tokens { get; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NamingPreview), nameof(NamingError))] private string _fileNameTemplate = NamingTemplate.Default;
    public string NamingPreview => NamingTemplate.Preview(FileNameTemplate, "RIVAGE_JOR_LIVE", Format == ArchiveFormat.Smart ? ArchiveFormat.SevenZip : Format);
    public string? NamingError
    {
        get
        {
            var unknown = TemplateEngine.FindUnknownTokens(FileNameTemplate ?? "");
            return unknown.Count == 0 ? null : Loc.F("Naming.UnknownTokens", string.Join(", ", unknown.Select(t => "{" + t + "}")));
        }
    }

    [RelayCommand]
    private void InsertToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        var t = FileNameTemplate ?? "";
        FileNameTemplate = t.Length == 0 || t.EndsWith('_') || t.EndsWith('-') ? t + "{" + token + "}" : t + "_{" + token + "}";
    }

    [RelayCommand]
    private void ResetTemplate() => FileNameTemplate = NamingTemplate.Default;

    // ---------- step 13: advanced ----------
    public List<Option<MissedRunPolicy>> MissedPolicies { get; }
    public List<Option<string>> TimeZones { get; }
    [ObservableProperty] private string _timeZoneId = TimeZoneInfo.Local.Id;
    [ObservableProperty] private MissedRunPolicy _missedRunPolicy = MissedRunPolicy.RunOnceIfWithin;
    [ObservableProperty] private double _missedRunGraceHours = 6;
    [ObservableProperty] private bool _useMaintenanceWindow;
    [ObservableProperty] private string _windowStart = "22:00";
    [ObservableProperty] private string _windowEnd = "06:00";
    public List<Selectable<DayOfWeek>> WindowDays { get; } = Enum.GetValues<DayOfWeek>().Select(d => new Selectable<DayOfWeek>(d, ScheduleText.Day(d))).ToList();
    [ObservableProperty] private bool _useRpoOverride;
    [ObservableProperty] private double _rpoOverrideHours = 24;

    // ---------- step 14: review ----------
    public ObservableCollection<LabelValue> ReviewItems { get; } = new();
    public ObservableCollection<CheckItem> TestResults { get; } = new();
    [ObservableProperty] private bool _isTesting;
    [ObservableProperty] private bool _hasTested;

    private async Task RefreshReviewAsync()
    {
        ReviewItems.Clear();
        var p = Build();
        void Add(string key, string value) => ReviewItems.Add(new LabelValue(Loc.T(key), value));
        Add("Plans.Name", p.Name);
        Add("Wizard.Step.Servers", string.Join(", ", SelectedServers.Select(s => s.Name)));
        Add("Wizard.Review.Databases", Fmt.Number(DatabaseCount));
        Add("Wizard.Step.Schedules", string.Join("\n", p.Schedules.Select(ScheduleText.Describe)));
        Add("Wizard.Step.Compression", $"{Loc.Enum(p.Compression.Format)} · {Loc.Enum(p.Compression.Level)}" + (p.Compression.UseNativeCompression ? " · " + Loc.T("Compression.NativeOn") : ""));
        Add("Wizard.Step.Encryption", p.Encryption.EncryptArchive ? Loc.T("Common.Enabled") : Loc.T("Common.Disabled"));
        Add("Wizard.Step.Destinations", string.Join(", ", Destinations.Where(d => d.IsSelected).Select(d => $"{d.Name} ({Loc.Enum(d.Role)})")));
        Add("Wizard.Step.Transfer", $"{Loc.Enum(p.TransferMode)} · " + Loc.F("Wizard.Review.Retries", p.Retry.MaxAttempts));
        Add("Wizard.Step.Retention", p.Retention.Enabled ? DescribeRetention(p.Retention) : Loc.T("Retention.KeepAll"));
        Add("Wizard.Step.Naming", NamingPreview);
        Add("Advanced.Rpo", p.RpoOverride is { } rpo ? Fmt.Duration(rpo) : Loc.T("Advanced.RpoDefault"));
        Add("Advanced.MissedRun", Loc.Enum(p.MissedRunPolicy));
        if (RequiresChainAck) Add("Wizard.Review.ChainImpact", Loc.T(ChainImpactAcknowledged ? "Wizard.Review.Acknowledged" : "Wizard.Review.NotAcknowledged"));
        await Task.CompletedTask;
    }

    private static string DescribeRetention(RetentionPolicy r)
    {
        var parts = new List<string>();
        if (r.KeepLastCount is > 0) parts.Add(Loc.F("Retention.LastCount", r.KeepLastCount));
        if (r.KeepLastDays is > 0) parts.Add(Loc.F("Retention.LastDays", r.KeepLastDays));
        if (r.KeepDaily is > 0) parts.Add(Loc.F("Retention.Daily", r.KeepDaily));
        if (r.KeepWeekly is > 0) parts.Add(Loc.F("Retention.Weekly", r.KeepWeekly));
        if (r.KeepMonthly is > 0) parts.Add(Loc.F("Retention.Monthly", r.KeepMonthly));
        if (r.KeepYearly is > 0) parts.Add(Loc.F("Retention.Yearly", r.KeepYearly));
        return string.Join(" · ", parts);
    }

    [RelayCommand]
    private async Task TestPlanAsync()
    {
        IsTesting = true;
        TestResults.Clear();
        try
        {
            var checks = await _s.Gateway.Api.TestPlanAsync(Build());
            foreach (var c in checks) TestResults.Add(CheckItem.From(c));
            HasTested = true;
        }
        catch (Exception ex) { await _s.Dialogs.ErrorAsync(ex); }
        finally { IsTesting = false; }
    }

    // ---------- load / build / save ----------
    public async Task InitializeAsync(BackupPlan? existing, bool clone = false)
    {
        _isNew = existing is null || clone;
        IsNewPlan = _isNew;
        _plan = existing is null ? new BackupPlan() : Clone(existing);
        if (clone) { _plan.Id = Guid.NewGuid(); _plan.Name = Loc.F("Plans.CopyOf", existing!.Name); }
        Title = _isNew ? Loc.T("Plans.NewPlan") : Loc.F("Plans.EditPlan", _plan.Name);
        LoadFromPlan(_plan);
        Steps[0].IsCurrent = true;
        await LoadDataAsync();
    }

    private static BackupPlan Clone(BackupPlan p) =>
        System.Text.Json.JsonSerializer.Deserialize<BackupPlan>(System.Text.Json.JsonSerializer.Serialize(p))!;

    private void LoadFromPlan(BackupPlan p)
    {
        Name = p.Name; Description = p.Description; Priority = p.Priority; Enabled = p.Enabled;
        Schedules.Clear();
        foreach (var r in p.Schedules) AddRule(r);
        ChainImpactAcknowledged = p.ChainImpactAcknowledged;
        OnSchedulesChanged();
        var c = p.Compression;
        UseNativeCompression = c.UseNativeCompression; Format = c.Format; Level = c.Level; MinimumAdditionalSavings = c.MinimumAdditionalSavingsPercent;
        MaxThreads = c.MaxThreads; MaxMemoryMb = c.MaxMemoryMb; LowPriority = c.LowPriority; MaxTransferSize = c.MaxTransferSize;
        EncryptArchive = p.Encryption.EncryptArchive; KeyId = p.Encryption.KeyId; SqlCertificateName = p.Encryption.SqlServerCertificateName;
        SqlAlgorithm = p.Encryption.SqlServerAlgorithm;
        TransferMode = p.TransferMode;
        RetryAttempts = p.Retry.MaxAttempts; RetryInitialMinutes = p.Retry.InitialDelay.TotalMinutes; RetryBackoff = p.Retry.BackoffFactor; RetryMaxMinutes = p.Retry.MaxDelay.TotalMinutes;
        var r0 = p.Retention;
        RetentionEnabled = r0.Enabled; KeepLastCount = r0.KeepLastCount; KeepLastDays = r0.KeepLastDays; KeepDaily = r0.KeepDaily;
        KeepWeekly = r0.KeepWeekly; KeepMonthly = r0.KeepMonthly; KeepYearly = r0.KeepYearly;
        MinimumFreeGb = r0.MinimumFreeBytes is { } mf ? mf / 1073741824.0 : null;
        RetentionApprovedText = r0.ApprovedUtc is { } at ? Loc.F("Retention.ApprovedBy", r0.ApprovedBy ?? Fmt.Dash, Fmt.DateTime(at)) : null;
        var v = p.Verification;
        BackupWithChecksum = v.BackupWithChecksum; RestoreVerifyOnly = v.RestoreVerifyOnly; VerifyArchive = v.VerifyArchiveByDecompression;
        VerifyDestinations = v.VerifyDestinations; DownloadVerifyCloud = v.DownloadVerifyCloudWithoutChecksum;
        NotifyOnSuccess = p.Notifications.NotifyOnSuccess; NotifyOnFailure = p.Notifications.NotifyOnFailure; NotifyOnPartial = p.Notifications.NotifyOnPartialSuccess;
        FileNameTemplate = p.FileNameTemplate;
        TimeZoneId = p.TimeZoneId; MissedRunPolicy = p.MissedRunPolicy; MissedRunGraceHours = p.MissedRunGrace.TotalHours;
        UseMaintenanceWindow = p.MaintenanceWindow is not null;
        if (p.MaintenanceWindow is { } mw)
        {
            WindowStart = mw.Start.ToString("HH:mm", CultureInfo.InvariantCulture);
            WindowEnd = mw.End.ToString("HH:mm", CultureInfo.InvariantCulture);
            foreach (var d in WindowDays) d.IsSelected = mw.Days.Contains(d.Value);
        }
        UseRpoOverride = p.RpoOverride is not null;
        RpoOverrideHours = p.RpoOverride?.TotalHours ?? 24;
    }

    private async Task LoadDataAsync()
    {
        IsLoadingData = true;
        LoadError = null;
        try
        {
            var api = _s.Gateway.Api;
            var serversT = api.GetServersAsync();
            var dbsT = api.GetDatabasesAsync(null);
            var destT = api.GetDestinationsAsync();
            var chT = api.GetNotificationChannelsAsync();
            var engT = api.GetAvailableCompressionEnginesAsync();
            await Task.WhenAll(serversT, dbsT, destT, chT, engT);

            Servers.Clear();
            foreach (var s in serversT.Result.OrderBy(s => Options.ServerName(s.Server), StringComparer.CurrentCultureIgnoreCase))
            {
                var target = _plan.Targets.FirstOrDefault(t => t.ServerId == s.Server.Id);
                Servers.Add(new PlanServerItem(s, dbsT.Result.Where(d => d.Info.ServerId == s.Server.Id), target, OnTargetsChanged));
            }
            OnTargetsChanged();

            Destinations.Clear();
            foreach (var d in destT.Result.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
                Destinations.Add(new PlanDestinationItem(d, _plan.Destinations.FirstOrDefault(x => x.DestinationId == d.Id), OnDestinationsChanged));

            Channels.Clear();
            foreach (var c in chT.Result)
                Channels.Add(new Selectable<Guid>(c.Id, $"{c.Name} ({Loc.Enum(c.Kind)})", _plan.Notifications.ChannelIds.Contains(c.Id)));

            var available = engT.Result.Select(e => Enum.TryParse<ArchiveFormat>(e, true, out var f) ? f : (ArchiveFormat?)null)
                .Where(f => f is not null).Select(f => f!.Value).ToHashSet();
            if (available.Count > 0)
            {
                available.Add(ArchiveFormat.NativeOnly);
                available.Add(ArchiveFormat.Smart);
                available.Add(Format);
                Formats = Options.ForEnum<ArchiveFormat>(ArchiveFormat.None).Where(o => available.Contains(o.Value)).ToList();
                OnPropertyChanged(nameof(Formats));
            }

            try
            {
                var keys = await api.GetEncryptionKeysAsync();
                var opts = new List<Option<string?>> { new(null, Loc.T("Encryption.DefaultKey")) };
                opts.AddRange(keys.Select(k => new Option<string?>(k.KeyId, $"{k.Name} · {k.Fingerprint}")));
                KeyOptions = opts;
                KeysUnavailable = false;
            }
            catch (Exception)
            {
                // Listing keys requires Administrator; the plan still keeps its configured key id.
                var opts = new List<Option<string?>> { new(null, Loc.T("Encryption.DefaultKey")) };
                if (KeyId is not null) opts.Add(new Option<string?>(KeyId, KeyId));
                KeyOptions = opts;
                KeysUnavailable = true;
            }
        }
        catch (Exception ex)
        {
            LoadError = ErrorText.From(ErrorText.Unwrap(ex));
        }
        finally
        {
            IsLoadingData = false;
        }
    }

    [RelayCommand]
    private Task ReloadData() => LoadDataAsync();

    private string? ValidateStep(int index)
    {
        switch (index)
        {
            case 0:
                if (string.IsNullOrWhiteSpace(Name)) return Loc.T("Wizard.Err.Name");
                if (Priority is < 1 or > 10) return Loc.F("Validation.Range", 1, 10);
                break;
            case 1:
                if (!SelectedServers.Any()) return Loc.T("Wizard.Err.Server");
                break;
            case 2:
                if (DatabaseCount == 0 && SelectedServers.All(s => !s.AllUserDatabases || !s.AutoIncludeNew)) return Loc.T("Wizard.Err.Databases");
                break;
            case 3:
                if (Schedules.Count == 0) return Loc.T("Wizard.Err.Schedule");
                foreach (var s in Schedules)
                    if (!s.TryBuild(out _, out var err)) return err;
                if (RequiresChainAck && !ChainImpactAcknowledged) return Loc.T("Wizard.Err.ChainAck");
                break;
            case 4:
                if (MinimumAdditionalSavings is < 0 or > 100) return Loc.F("Validation.Range", 0, 100);
                if (MaxThreads < 0 || MaxMemoryMb < 0) return Loc.T("Wizard.Err.Negative");
                break;
            case 6:
                if (!Destinations.Any(d => d.IsSelected)) return Loc.T("Wizard.Err.Destination");
                if (Destinations.Count(d => d.IsSelected && d.IsPrimary) > 1) return Loc.T("Wizard.Err.OnePrimary");
                if (!Destinations.Any(d => d.IsSelected && d.Role == DestinationRole.Required)) return Loc.T("Wizard.Err.RequiredDestination");
                break;
            case 7:
                if (RetryAttempts is < 1 or > 20) return Loc.F("Validation.Range", 1, 20);
                if (RetryInitialMinutes <= 0 || RetryMaxMinutes < RetryInitialMinutes || RetryBackoff < 1) return Loc.T("Wizard.Err.Retry");
                break;
            case 8:
                if (RetentionEnabled)
                {
                    if (!BuildRetention().HasAnyRule) return Loc.T("Wizard.Err.RetentionRule");
                    if (!RetentionPreviewLoaded) return Loc.T("Wizard.Err.RetentionPreview");
                    if (!RetentionReviewed) return Loc.T("Wizard.Err.RetentionReview");
                }
                break;
            case 11:
                if (string.IsNullOrWhiteSpace(FileNameTemplate)) return Loc.T("Wizard.Err.Template");
                if (NamingError is { } ne) return ne;
                break;
            case 12:
                if (UseMaintenanceWindow && (!TimeOnly.TryParse(WindowStart, CultureInfo.InvariantCulture, out _) || !TimeOnly.TryParse(WindowEnd, CultureInfo.InvariantCulture, out _)))
                    return Loc.T("Wizard.Err.Window");
                if (UseRpoOverride && RpoOverrideHours is <= 0 or > 8760) return Loc.F("Validation.Range", 0.25, 8760);
                if (MissedRunGraceHours < 0) return Loc.T("Wizard.Err.Negative");
                break;
        }
        return null;
    }

    private RetentionPolicy BuildRetention() => new()
    {
        Enabled = RetentionEnabled,
        KeepLastCount = KeepLastCount is > 0 ? KeepLastCount : null,
        KeepLastDays = KeepLastDays is > 0 ? KeepLastDays : null,
        KeepDaily = KeepDaily is > 0 ? KeepDaily : null,
        KeepWeekly = KeepWeekly is > 0 ? KeepWeekly : null,
        KeepMonthly = KeepMonthly is > 0 ? KeepMonthly : null,
        KeepYearly = KeepYearly is > 0 ? KeepYearly : null,
        MinimumFreeBytes = MinimumFreeGb is > 0 ? (long)(MinimumFreeGb.Value * 1073741824.0) : null,
        ApprovedUtc = _plan.Retention.ApprovedUtc,
        ApprovedBy = _plan.Retention.ApprovedBy,
    };

    /// <summary>Builds the plan from the editor state (does not validate).</summary>
    public BackupPlan Build()
    {
        var p = Clone(_plan);
        p.Name = Name.Trim();
        p.Description = string.IsNullOrWhiteSpace(Description) ? null : Description.Trim();
        p.Priority = Priority;
        p.Enabled = Enabled;
        p.Targets = SelectedServers.Select(s => s.Build()).ToList();
        p.Schedules = Schedules.Select(s => s.TryBuild(out var r, out _) ? r! : null).Where(r => r is not null).Select(r => r!).ToList();
        p.ChainImpactAcknowledged = RequiresChainAck && ChainImpactAcknowledged;
        p.Compression = new CompressionSettings
        {
            UseNativeCompression = UseNativeCompression, Format = Format, Level = Level, MinimumAdditionalSavingsPercent = MinimumAdditionalSavings,
            MaxThreads = MaxThreads, MaxMemoryMb = MaxMemoryMb, LowPriority = LowPriority, MaxTransferSize = MaxTransferSize,
        };
        p.Encryption = new EncryptionSettings
        {
            EncryptArchive = EncryptArchive, KeyId = EncryptArchive ? KeyId : null,
            SqlServerCertificateName = string.IsNullOrWhiteSpace(SqlCertificateName) ? null : SqlCertificateName.Trim(), SqlServerAlgorithm = SqlAlgorithm,
        };
        p.Destinations = Destinations.Where(d => d.IsSelected).Select(d => new PlanDestination
        {
            DestinationId = d.Id, Role = d.Role, IsPrimary = d.IsPrimary,
            RetentionOverride = _plan.Destinations.FirstOrDefault(x => x.DestinationId == d.Id)?.RetentionOverride,
        }).ToList();
        p.TransferMode = TransferMode;
        p.Retry = new RetryPolicy
        {
            MaxAttempts = RetryAttempts, InitialDelay = TimeSpan.FromMinutes(RetryInitialMinutes), BackoffFactor = RetryBackoff,
            MaxDelay = TimeSpan.FromMinutes(RetryMaxMinutes),
        };
        p.Retention = BuildRetention();
        p.Verification = new VerificationSettings
        {
            BackupWithChecksum = BackupWithChecksum, RestoreVerifyOnly = RestoreVerifyOnly, VerifyArchiveByDecompression = VerifyArchive,
            VerifyDestinations = VerifyDestinations, DownloadVerifyCloudWithoutChecksum = DownloadVerifyCloud,
        };
        p.Notifications = new NotificationSettings
        {
            NotifyOnSuccess = NotifyOnSuccess, NotifyOnFailure = NotifyOnFailure, NotifyOnPartialSuccess = NotifyOnPartial,
            ChannelIds = Channels.Where(c => c.IsSelected).Select(c => c.Value).ToList(),
        };
        p.FileNameTemplate = string.IsNullOrWhiteSpace(FileNameTemplate) ? NamingTemplate.Default : FileNameTemplate.Trim();
        p.TimeZoneId = TimeZoneId;
        p.MissedRunPolicy = MissedRunPolicy;
        p.MissedRunGrace = TimeSpan.FromHours(Math.Max(0, MissedRunGraceHours));
        p.MaintenanceWindow = UseMaintenanceWindow
                              && TimeOnly.TryParse(WindowStart, CultureInfo.InvariantCulture, out var ws)
                              && TimeOnly.TryParse(WindowEnd, CultureInfo.InvariantCulture, out var we)
            ? new MaintenanceWindow { Start = ws, End = we, Days = WindowDays.Where(d => d.IsSelected).Select(d => d.Value).ToList() }
            : null;
        p.RpoOverride = UseRpoOverride ? TimeSpan.FromHours(RpoOverrideHours) : null;
        p.ModifiedUtc = DateTimeOffset.UtcNow;
        return p;
    }

    private bool CanSave() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        for (var i = 0; i < Steps.Count - 1; i++)
        {
            var err = ValidateStep(i);
            if (err is not null) { StepIndex = i; StepError = err; return; }
        }
        IsBusy = true;
        try
        {
            var plan = Build();
            var saved = await _s.Gateway.Api.SavePlanAsync(plan);
            SavedPlanId = saved.Id;
            if (plan.Retention.Enabled && RetentionReviewed)
            {
                try { await _s.Gateway.Api.ApproveRetentionAsync(saved.Id); }
                catch (Exception ex) { _s.Toasts.Warning(Loc.T("Retention.ApprovalPending"), ErrorText.From(ErrorText.Unwrap(ex))); }
            }
            _s.Toasts.Success(Loc.T("Plans.Saved"), saved.Name);
            IsBusy = false;
            Close(true);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            await _s.Dialogs.ErrorAsync(ex, Loc.T("Plans.SaveFailed"));
        }
    }
}
