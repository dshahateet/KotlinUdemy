using SkyNova.App.ViewModels.Dialogs;

namespace SkyNova.App.ViewModels.Pages;

public sealed partial class SecurityViewModel : PageViewModel
{
    public SecurityViewModel(AppServices services) : base(services) { }

    public override string TitleKey => "Nav.Security";
    public override string Glyph => IconGlyph.Lock;

    public ObservableCollection<AppUser> Users { get; } = new();
    [ObservableProperty] private AppUser? _selectedUser;
    public ObservableCollection<AuditEntry> Audit { get; } = new();
    public ObservableCollection<EncryptionKeyInfo> Keys { get; } = new();
    [ObservableProperty] private DateTime? _auditFrom = DateTime.Today.AddDays(-7);
    [ObservableProperty] private DateTime? _auditTo;
    [ObservableProperty] private string _auditSearch = "";
    [ObservableProperty] private string? _chainStatus;
    [ObservableProperty] private Tone _chainTone = Tone.Neutral;
    [ObservableProperty] private bool _isAdmin;
    [ObservableProperty] private string? _accessMessage;
    private List<AuditEntry> _auditAll = new();

    partial void OnAuditSearchChanged(string value) => FilterAudit();

    protected override async Task LoadAsync()
    {
        IsAdmin = Gateway.IsAdministrator;
        if (!IsAdmin)
        {
            AccessMessage = Loc.F("Error.Permission", Loc.Enum(UserRole.Administrator));
            IsEmpty = false;
            return;
        }
        AccessMessage = null;
        var usersT = Api.GetUsersAsync();
        var keysT = Api.GetEncryptionKeysAsync();
        await Task.WhenAll(usersT, keysT);
        Users.Clear();
        foreach (var u in usersT.Result.OrderByDescending(u => u.Role).ThenBy(u => u.AccountName, StringComparer.CurrentCultureIgnoreCase)) Users.Add(u);
        Keys.Clear();
        foreach (var k in keysT.Result.OrderByDescending(k => k.CreatedUtc)) Keys.Add(k);
        await LoadAuditAsync();
        IsEmpty = false;
    }

    private async Task LoadAuditAsync()
    {
        _auditAll = await Api.GetAuditAsync(
            AuditFrom is { } f ? new DateTimeOffset(f.Date) : null,
            AuditTo is { } t ? new DateTimeOffset(t.Date.AddDays(1)) : null, 2000);
        FilterAudit();
    }

    private void FilterAudit()
    {
        var q = AuditSearch.Trim();
        Audit.Clear();
        foreach (var a in _auditAll.OrderByDescending(a => a.Id).Where(a => q.Length == 0
                     || a.User.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                     || a.Action.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                     || (a.Target ?? "").Contains(q, StringComparison.CurrentCultureIgnoreCase)
                     || (a.Detail ?? "").Contains(q, StringComparison.CurrentCultureIgnoreCase)))
            Audit.Add(a);
    }

    [RelayCommand]
    private async Task ReloadAuditAsync()
    {
        try { await LoadAuditAsync(); } catch (Exception ex) { await S.Dialogs.ErrorAsync(ex); }
    }

    [RelayCommand]
    private async Task AddUserAsync()
    {
        var dlg = new UserEditorViewModel(null);
        if (!await S.Dialogs.ShowAsync(dlg)) return;
        if (await RunAsync(() => Api.SaveUserAsync(dlg.Build()), "Security.UserSaved")) await RefreshAsync();
    }

    [RelayCommand]
    private async Task EditUserAsync(AppUser? user)
    {
        user ??= SelectedUser;
        if (user is null) return;
        var dlg = new UserEditorViewModel(user);
        if (!await S.Dialogs.ShowAsync(dlg)) return;
        if (await RunAsync(() => Api.SaveUserAsync(dlg.Build()), "Security.UserSaved")) await RefreshAsync();
    }

    [RelayCommand]
    private async Task DeleteUserAsync(AppUser? user)
    {
        user ??= SelectedUser;
        if (user is null) return;
        if (string.Equals(user.AccountName, Gateway.Caller?.AccountName, StringComparison.OrdinalIgnoreCase))
        {
            await S.Dialogs.AlertAsync(Loc.T("Security.SelfDeleteTitle"), Loc.T("Security.SelfDeleteBody"), Tone.Warning);
            return;
        }
        if (!await ConfirmAsync("Security.DeleteUserTitle", Loc.F("Security.DeleteUserBody", user.AccountName), danger: true, typed: user.AccountName, confirmKey: "Common.Delete")) return;
        if (await RunAsync(() => Api.DeleteUserAsync(user.AccountName), "Security.UserDeleted")) await RefreshAsync();
    }

    [RelayCommand]
    private async Task VerifyChainAsync()
    {
        long? broken = null;
        if (!await RunAsync(async () => broken = await Api.VerifyAuditChainAsync())) return;
        if (broken is null) { ChainStatus = Loc.T("Security.ChainIntact"); ChainTone = Tone.Success; }
        else { ChainStatus = Loc.F("Security.ChainBroken", broken); ChainTone = Tone.Danger; }
    }

    [RelayCommand]
    private async Task CreateKeyAsync()
    {
        var dlg = new TextInputDialogViewModel(Loc.T("Security.CreateKeyTitle"), Loc.T("Security.KeyName"), $"key-{DateTime.Now:yyyyMMdd}", Loc.T("Security.CreateKeyHint"));
        if (!await S.Dialogs.ShowAsync(dlg) || string.IsNullOrWhiteSpace(dlg.Text)) return;
        if (await RunAsync(() => Api.CreateEncryptionKeyAsync(dlg.Text.Trim()), "Security.KeyCreated"))
        {
            await RefreshAsync();
            await S.Dialogs.AlertAsync(Loc.T("Security.KitReminderTitle"), Loc.T("Security.KitReminderBody"), Tone.Warning);
        }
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
        if (!await S.Dialogs.ShowAsync(pass)) return;
        var phrase = pass.Passphrase ?? "";
        pass.Passphrase = "";
        if (await RunAsync(() => Api.ExportRecoveryKitAsync(save.FileName, phrase), "Security.KitExported")) await RefreshAsync();
    }

    [RelayCommand]
    private async Task ImportKitAsync()
    {
        var open = new Microsoft.Win32.OpenFileDialog { Title = Loc.T("Security.ImportKit"), Filter = Loc.T("Security.KitFilter") + "|*.snkit|*.*|*.*" };
        if (open.ShowDialog() != true) return;
        var pass = new PassphraseDialogViewModel(Loc.T("Security.ImportKit"), Loc.T("Security.KitImportHint"), requireConfirmation: false);
        if (!await S.Dialogs.ShowAsync(pass)) return;
        var phrase = pass.Passphrase ?? "";
        pass.Passphrase = "";
        int count = 0;
        if (await RunAsync(async () => count = await Api.ImportRecoveryKitAsync(open.FileName, phrase)))
        {
            S.Toasts.Success(Loc.T("Security.KitImported"), Loc.F("Security.KeysImported", count));
            await RefreshAsync();
        }
    }

    [RelayCommand]
    private async Task ExportConfigAsync()
    {
        var save = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("Security.ExportConfig"), FileName = $"SkyNova-Configuration-{DateTime.Now:yyyyMMdd}.sncfg",
            Filter = Loc.T("Security.ConfigFilter") + "|*.sncfg", DefaultExt = ".sncfg",
        };
        if (save.ShowDialog() != true) return;
        var pass = new PassphraseDialogViewModel(Loc.T("Security.ExportConfig"), Loc.T("Security.ConfigPassphraseHint"), requireConfirmation: true);
        if (!await S.Dialogs.ShowAsync(pass)) return;
        var phrase = pass.Passphrase ?? "";
        pass.Passphrase = "";
        await RunAsync(() => Api.ExportConfigurationAsync(save.FileName, phrase), "Security.ConfigExported");
    }

    [RelayCommand]
    private async Task ImportConfigAsync()
    {
        var open = new Microsoft.Win32.OpenFileDialog { Title = Loc.T("Security.ImportConfig"), Filter = Loc.T("Security.ConfigFilter") + "|*.sncfg|*.*|*.*" };
        if (open.ShowDialog() != true) return;
        var confirmWord = Loc.T("Security.ImportConfirmWord");
        if (!await ConfirmAsync("Security.ImportConfig", Loc.T("Security.ImportConfigBody"), danger: true, typed: confirmWord, confirmKey: "Security.ImportConfig")) return;
        var pass = new PassphraseDialogViewModel(Loc.T("Security.ImportConfig"), Loc.T("Security.ConfigImportHint"), requireConfirmation: false);
        if (!await S.Dialogs.ShowAsync(pass)) return;
        var phrase = pass.Passphrase ?? "";
        pass.Passphrase = "";
        if (await RunAsync(() => Api.ImportConfigurationAsync(open.FileName, phrase), "Security.ConfigImported")) await RefreshAsync();
    }
}

public sealed partial class UserEditorViewModel : DialogViewModel
{
    private readonly AppUser? _existing;

    public UserEditorViewModel(AppUser? existing)
    {
        _existing = existing;
        IsNew = existing is null;
        Title = IsNew ? Loc.T("Security.AddUser") : Loc.F("Security.EditUser", existing!.AccountName);
        _accountName = existing?.AccountName ?? "";
        _role = existing?.Role ?? UserRole.ReadOnlyViewer;
        _isGroup = existing?.AccountName.StartsWith("group:", StringComparison.OrdinalIgnoreCase) ?? false;
        if (_isGroup) _accountName = _accountName["group:".Length..];
        Roles = Options.ForEnum<UserRole>();
    }

    public bool IsNew { get; }
    public List<Option<UserRole>> Roles { get; }
    [ObservableProperty] private string _accountName;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RoleHint))] private UserRole _role;
    [ObservableProperty] private bool _isGroup;
    [ObservableProperty] private string? _error;
    public string RoleHint => Loc.T($"Role.Hint.{Role}");

    public AppUser Build() => new()
    {
        AccountName = (IsGroup ? "group:" : "") + AccountName.Trim(),
        Role = Role,
        CreatedUtc = _existing?.CreatedUtc ?? DateTimeOffset.UtcNow,
    };

    [RelayCommand]
    private void Confirm()
    {
        var name = AccountName.Trim();
        if (name.Length == 0) { Error = Loc.T("Security.Err.Account"); return; }
        if (!IsGroup && !name.Contains('\\') && !name.Contains('@')) { Error = Loc.T("Security.Err.AccountFormat"); return; }
        Close(true);
    }
}
