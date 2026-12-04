using System.ComponentModel.DataAnnotations;
using SkyNova.Core.Abstractions;

namespace SkyNova.App.ViewModels.Dialogs;

public sealed record LabelValue(string Label, string Value);

/// <summary>Presentation of a <see cref="ConnectionTestResult"/>: snapshot facts on success, diagnosis + suggestions on failure.</summary>
public sealed class ConnectionTestResultView
{
    public ConnectionTestResultView(ConnectionTestResult r)
    {
        Success = r.Success;
        if (r.Snapshot is { } s)
        {
            Facts.Add(new(Loc.T("Servers.Status"), Loc.Enum(s.Status)));
            Facts.Add(new(Loc.T("Col.Version"), $"{s.ProductVersion} {s.ProductLevel}".Trim()));
            Facts.Add(new(Loc.T("Col.Edition"), s.Edition ?? Format.Dash));
            Facts.Add(new(Loc.T("Servers.Machine"), s.MachineName ?? Format.Dash));
            Facts.Add(new(Loc.T("Servers.ServiceAccount"), s.ServiceAccount ?? Format.Dash));
            Facts.Add(new(Loc.T("Col.Latency"), s.LatencyMs is { } l ? $"{l:N0} {Loc.T("Unit.Ms")}" : Format.Dash));
            Facts.Add(new(Loc.T("Col.Databases"), s.DatabaseCount.ToString(LocalizationService.CurrentCulture)));
            Facts.Add(new(Loc.T("Col.Compression"), Loc.T(s.SupportsNativeCompression ? "Common.Supported" : "Common.NotSupported")));
            Facts.Add(new(Loc.T("Col.Encryption"), Loc.T(s.SupportsBackupEncryption ? "Common.Supported" : "Common.NotSupported")));
            Facts.Add(new(Loc.T("Servers.SysAdmin"), Loc.T(s.IsSysAdmin ? "Common.Yes" : "Common.No")));
            Facts.Add(new(Loc.T("Servers.BackupPermission"), Loc.T(s.HasBackupPermission ? "Common.Yes" : "Common.No")));
            Facts.Add(new(Loc.T("Servers.ViewServerState"), Loc.T(s.HasViewServerState ? "Common.Yes" : "Common.No")));
            if (!string.IsNullOrWhiteSpace(s.DefaultBackupCompression)) Facts.Add(new(Loc.T("Servers.DefaultCompression"), s.DefaultBackupCompression!));
            if (!string.IsNullOrWhiteSpace(s.LastError)) Facts.Add(new(Loc.T("Common.Error"), s.LastError!));
        }
        if (r.Diagnosis is { } d)
        {
            Category = d.Category;
            Message = d.Message;
            Technical = d.TechnicalDetail;
            Suggestions = d.Suggestions.ToList();
        }
    }

    public bool Success { get; }
    public List<LabelValue> Facts { get; } = new();
    public string? Category { get; }
    public string? Message { get; }
    public string? Technical { get; }
    public List<string> Suggestions { get; } = new();
    public bool HasDiagnosis => !string.IsNullOrEmpty(Message) || Suggestions.Count > 0;
    public string Headline => Success ? Loc.T("Servers.TestSucceeded") : Loc.T("Servers.TestFailed");
}

public sealed partial class ConnectionTestDialogViewModel : DialogViewModel
{
    public ConnectionTestDialogViewModel(string serverName, ConnectionTestResultView result)
    {
        Title = Loc.F("Servers.TestTitle", serverName);
        Result = result;
    }

    public ConnectionTestResultView Result { get; }
    public override Tone DialogTone => Result.Success ? Tone.Success : Tone.Danger;
    public override double DialogWidth => 620;

    [RelayCommand]
    private void Close() => Close(true);
}

/// <summary>All fields of <see cref="SqlServerRegistration"/> with validation. Shared by the editor dialog and the first-run wizard.</summary>
public sealed partial class ServerFormViewModel : ObservableValidator
{
    private readonly AppServices _s;
    private readonly SqlServerRegistration _original;

    public ServerFormViewModel(AppServices services, SqlServerRegistration? existing)
    {
        _s = services;
        IsNew = existing is null;
        _original = existing ?? new SqlServerRegistration();
        var r = _original;
        _displayName = r.DisplayName;
        _serverName = r.ServerName;
        _ipAddress = r.IpAddress;
        _instanceName = r.InstanceName;
        _portText = r.Port?.ToString(CultureInfo.InvariantCulture) ?? "";
        _authMode = r.AuthMode;
        _username = r.Username;
        _connectionTimeout = r.ConnectionTimeoutSeconds;
        _encrypt = r.Encrypt;
        _trustServerCertificate = r.TrustServerCertificate;
        _hostNameInCertificate = r.HostNameInCertificate;
        _enabled = r.Enabled;
        _group = r.Group;
        _notes = r.Notes;
        _stagingMode = r.StagingMode;
        _serverBackupFolder = r.ServerBackupFolder;
        _centerAccessFolder = r.CenterAccessFolder;
        _shareUsername = r.ShareUsername;
        _isRestoreTestServer = r.IsRestoreTestServer;
        _restoreTestDataFolder = r.RestoreTestDataFolder;
        _restoreTestLogFolder = r.RestoreTestLogFolder;
        HasStoredPassword = !string.IsNullOrEmpty(r.PasswordSecretRef);
        HasStoredSharePassword = !string.IsNullOrEmpty(r.ShareCredentialSecretRef);
    }

    public bool IsNew { get; }
    public bool HasStoredPassword { get; }
    public bool HasStoredSharePassword { get; }
    public Guid Id => _original.Id;

    public List<Option<SqlAuthMode>> AuthModes { get; } = Options.ForEnum<SqlAuthMode>();
    public List<Option<SqlEncryptMode>> EncryptModes { get; } = Options.ForEnum<SqlEncryptMode>();
    public List<Option<StagingMode>> StagingModes { get; } = Options.ForEnum<StagingMode>();

    [ObservableProperty, NotifyDataErrorInfo, LocRequired("Validation.DisplayNameRequired")]
    private string _displayName;

    [ObservableProperty, NotifyDataErrorInfo, CustomValidation(typeof(ServerFormViewModel), nameof(ValidateHost))]
    private string _serverName;

    [ObservableProperty] private string? _ipAddress;
    [ObservableProperty] private string? _instanceName;

    [ObservableProperty, NotifyDataErrorInfo, CustomValidation(typeof(ServerFormViewModel), nameof(ValidatePort))]
    private string _portText;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSqlAuth))] private SqlAuthMode _authMode;
    [ObservableProperty] private string? _username;
    /// <summary>Null = unchanged (keeps the stored password).</summary>
    [ObservableProperty] private string? _password;

    [ObservableProperty, NotifyDataErrorInfo, LocRange(1, 600)] private int _connectionTimeout;
    [ObservableProperty] private SqlEncryptMode _encrypt;
    [ObservableProperty] private bool _trustServerCertificate;
    [ObservableProperty] private string? _hostNameInCertificate;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string? _group;
    [ObservableProperty] private string? _notes;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsCenterFolder), nameof(StagingHelp))] private StagingMode _stagingMode;
    [ObservableProperty] private string? _serverBackupFolder;
    [ObservableProperty] private string? _centerAccessFolder;
    [ObservableProperty] private string? _shareUsername;
    [ObservableProperty] private string? _sharePassword;
    [ObservableProperty] private bool _isRestoreTestServer;
    [ObservableProperty] private string? _restoreTestDataFolder;
    [ObservableProperty] private string? _restoreTestLogFolder;

    [ObservableProperty] private bool _isTesting;
    [ObservableProperty] private ConnectionTestResultView? _testResult;

    public bool IsSqlAuth => AuthMode == SqlAuthMode.SqlServer;
    public bool NeedsCenterFolder => StagingMode == StagingMode.ServerLocalFolderWithShare;
    public string StagingHelp => Loc.T($"Servers.StagingHelp.{StagingMode}");

    // Validation messages are resource keys; the view localizes them.
    public static ValidationResult? ValidateHost(string? value, ValidationContext ctx)
    {
        var vm = (ServerFormViewModel)ctx.ObjectInstance;
        return string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(vm.IpAddress)
            ? new ValidationResult(Loc.T("Validation.HostRequired")) : ValidationResult.Success;
    }

    public static ValidationResult? ValidatePort(string? value, ValidationContext ctx)
    {
        if (string.IsNullOrWhiteSpace(value)) return ValidationResult.Success;
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536
            ? ValidationResult.Success : new ValidationResult(Loc.T("Validation.Port"));
    }

    public List<string> Validate()
    {
        ValidateAllProperties();
        var errors = GetErrors().Select(e => e.ErrorMessage ?? "").Where(e => e.Length > 0).ToList();
        if (IsSqlAuth && string.IsNullOrWhiteSpace(Username)) errors.Add(Loc.T("Validation.UsernameRequired"));
        if (IsSqlAuth && IsNew && string.IsNullOrEmpty(Password)) errors.Add(Loc.T("Validation.PasswordRequired"));
        if (StagingMode != StagingMode.SameMachine && string.IsNullOrWhiteSpace(ServerBackupFolder)) errors.Add(Loc.T("Validation.ServerBackupFolder"));
        if (NeedsCenterFolder && string.IsNullOrWhiteSpace(CenterAccessFolder)) errors.Add(Loc.T("Validation.CenterAccessFolder"));
        return errors.Distinct().ToList();
    }

    public ServerEdit BuildEdit()
    {
        var r = new SqlServerRegistration
        {
            Id = _original.Id,
            CreatedUtc = _original.CreatedUtc,
            ModifiedUtc = DateTimeOffset.UtcNow,
            PasswordSecretRef = _original.PasswordSecretRef,
            ShareCredentialSecretRef = _original.ShareCredentialSecretRef,
            CommandTimeoutSeconds = _original.CommandTimeoutSeconds,
            DisplayName = DisplayName.Trim(),
            ServerName = (ServerName ?? "").Trim(),
            IpAddress = Blank(IpAddress),
            InstanceName = Blank(InstanceName),
            Port = int.TryParse(PortText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null,
            AuthMode = AuthMode,
            Username = IsSqlAuth ? Blank(Username) : null,
            ConnectionTimeoutSeconds = ConnectionTimeout,
            Encrypt = Encrypt,
            TrustServerCertificate = TrustServerCertificate,
            HostNameInCertificate = Blank(HostNameInCertificate),
            Enabled = Enabled,
            Group = Blank(Group),
            Notes = Blank(Notes),
            StagingMode = StagingMode,
            ServerBackupFolder = Blank(ServerBackupFolder),
            CenterAccessFolder = StagingMode == StagingMode.DirectUncShare ? Blank(ServerBackupFolder) : Blank(CenterAccessFolder),
            ShareUsername = Blank(ShareUsername),
            IsRestoreTestServer = IsRestoreTestServer,
            RestoreTestDataFolder = Blank(RestoreTestDataFolder),
            RestoreTestLogFolder = Blank(RestoreTestLogFolder),
        };
        return new ServerEdit { Server = r, Password = IsSqlAuth ? Password : null, SharePassword = SharePassword };
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    [RelayCommand]
    public async Task TestAsync()
    {
        var errors = Validate();
        if (errors.Count > 0)
        {
            await _s.Dialogs.AlertAsync(Loc.T("Validation.Title"), Loc.T("Validation.FixErrors"), Tone.Warning, errors);
            return;
        }
        IsTesting = true;
        TestResult = null;
        try
        {
            var r = await _s.Gateway.Api.TestServerAsync(BuildEdit());
            TestResult = new ConnectionTestResultView(r);
        }
        catch (Exception ex)
        {
            await _s.Dialogs.ErrorAsync(ex);
        }
        finally
        {
            IsTesting = false;
        }
    }

    public async Task<SqlServerRegistration?> SaveAsync()
    {
        var errors = Validate();
        if (errors.Count > 0)
        {
            await _s.Dialogs.AlertAsync(Loc.T("Validation.Title"), Loc.T("Validation.FixErrors"), Tone.Warning, errors);
            return null;
        }
        if (TrustServerCertificate && !await _s.Dialogs.ConfirmAsync(Loc.T("Servers.TrustCertTitle"), Loc.T("Servers.TrustCertWarning"), Loc.T("Common.Continue")))
            return null;
        return await _s.Gateway.Api.SaveServerAsync(BuildEdit());
    }
}

public sealed partial class ServerEditorDialogViewModel : DialogViewModel
{
    private readonly AppServices _s;

    public ServerEditorDialogViewModel(AppServices services, SqlServerRegistration? existing)
    {
        _s = services;
        Form = new ServerFormViewModel(services, existing);
        Title = Loc.T(existing is null ? "Servers.AddTitle" : "Servers.EditTitle");
    }

    public ServerFormViewModel Form { get; }
    public override double DialogWidth => 820;
    public SqlServerRegistration? Saved { get; private set; }

    [RelayCommand]
    private async Task SaveAsync()
    {
        IsBusy = true;
        try
        {
            Saved = await Form.SaveAsync();
            if (Saved is null) return;
            _s.Toasts.Success(Loc.T("Servers.Saved"), Saved.DisplayName);
            Close(true);
        }
        catch (Exception ex)
        {
            await _s.Dialogs.ErrorAsync(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
