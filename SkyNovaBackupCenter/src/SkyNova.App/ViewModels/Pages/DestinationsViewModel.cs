using SkyNova.App.ViewModels.Dialogs;
using SkyNova.Core.Naming;

namespace SkyNova.App.ViewModels.Pages;

public sealed partial class DestinationItem : ObservableObject
{
    public DestinationItem(StorageDestination d, string? accountName)
    {
        Destination = d;
        AccountName = accountName;
    }

    public StorageDestination Destination { get; }
    public Guid Id => Destination.Id;
    public string Name => Destination.Name;
    public DestinationKind Kind => Destination.Kind;
    public string? AccountName { get; }
    public bool Enabled => Destination.Enabled;
    public string Location => Destination.Kind switch
    {
        DestinationKind.GoogleDrive or DestinationKind.OneDrive => $"{AccountName ?? Format.Dash} · {Destination.RemoteFolderPath ?? "/"}",
        DestinationKind.Usb => $"{Destination.VolumeLabel ?? Destination.VolumeId ?? Format.Dash} · {Destination.RootPath ?? ""}",
        _ => Destination.RootPath ?? Format.Dash,
    };
    public string Flags
    {
        get
        {
            var f = new List<string>();
            if (Destination.ImmutableStorage) f.Add(Loc.T("Destinations.Immutable"));
            if (Destination.OfflineRotation) f.Add(Loc.T("Destinations.Offline"));
            if (Destination.MaxBandwidthKBps > 0) f.Add(Format.Speed(Destination.MaxBandwidthKBps * 1024.0));
            if (!Destination.Enabled) f.Add(Loc.T("Common.Disabled"));
            return string.Join(" · ", f);
        }
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(SpaceText), nameof(UsedPercent), nameof(HasSpace), nameof(SpaceTone))] private StorageSpaceInfo? _space;
    [ObservableProperty] private bool _isLoadingSpace = true;
    public bool HasSpace => Space is { Available: true, TotalBytes: > 0 };
    public double UsedPercent => Space is { TotalBytes: > 0 } s ? 100.0 * ((s.TotalBytes ?? 0) - (s.FreeBytes ?? 0)) / s.TotalBytes!.Value : 0;
    public Tone SpaceTone => !HasSpace ? Tone.Neutral : Space!.FreeBytes < Destination.MinimumFreeBytes ? Tone.Danger : UsedPercent > 85 ? Tone.Warning : Tone.Success;
    public string SpaceText => Space switch
    {
        null => Format.Dash,
        { Available: false } s => s.Detail ?? Loc.T("Destinations.Unavailable"),
        { TotalBytes: > 0 } s => Loc.F("Storage.SpaceFormat", Format.Bytes(s.FreeBytes ?? 0), Format.Bytes(s.TotalBytes ?? 0)),
        { UsedBytes: { } u } => Loc.F("Destinations.UsedOnly", Format.Bytes(u)),
        _ => Format.Dash,
    };
}

public sealed partial class DestinationsViewModel : PageViewModel
{
    private List<CloudAccount> _accounts = new();

    public DestinationsViewModel(AppServices services) : base(services) { }

    public override string TitleKey => "Nav.Storage";
    public override string Glyph => IconGlyph.Storage;
    public override bool SupportsSearch => true;
    public override IRelayCommand? NewItemCommand => AddCommand;

    private List<DestinationItem> _all = new();
    public ObservableCollection<DestinationItem> Items { get; } = new();
    public ObservableCollection<CloudAccount> Accounts { get; } = new();
    [ObservableProperty] private DestinationItem? _selected;
    [ObservableProperty] private CloudAccount? _selectedAccount;

    protected override async Task LoadAsync()
    {
        var destT = Api.GetDestinationsAsync();
        var accT = Api.GetCloudAccountsAsync();
        await Task.WhenAll(destT, accT);
        _accounts = accT.Result;
        Accounts.Clear();
        foreach (var a in _accounts.OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)) Accounts.Add(a);
        var names = _accounts.ToDictionary(a => a.Id, a => a.DisplayName);
        _all = destT.Result.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(d => new DestinationItem(d, d.CloudAccountId is { } id && names.TryGetValue(id, out var n) ? n : null)).ToList();
        ApplyFilter();
        foreach (var item in _all) _ = LoadSpaceAsync(item);
    }

    private async Task LoadSpaceAsync(DestinationItem item)
    {
        try { item.Space = await Api.GetDestinationSpaceAsync(item.Id); }
        catch (Exception ex) { item.Space = new StorageSpaceInfo { Available = false, Detail = ErrorText.From(ErrorText.Unwrap(ex)) }; }
        finally { item.IsLoadingSpace = false; }
    }

    protected override void ApplyFilter()
    {
        var q = SearchText.Trim();
        Items.Clear();
        foreach (var d in _all.Where(d => q.Length == 0 || d.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                                          || d.Location.Contains(q, StringComparison.CurrentCultureIgnoreCase)))
            Items.Add(d);
        IsEmpty = _all.Count == 0 && Accounts.Count == 0;
    }

    [RelayCommand]
    private async Task AddAsync()
    {
        var dlg = new DestinationEditorViewModel(S, null, _accounts);
        _ = dlg.LoadUsbAsync();
        if (await S.Dialogs.ShowAsync(dlg)) await RefreshAsync();
    }

    [RelayCommand]
    private async Task EditAsync(DestinationItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        var dlg = new DestinationEditorViewModel(S, item.Destination, _accounts);
        _ = dlg.LoadUsbAsync();
        if (await S.Dialogs.ShowAsync(dlg)) await RefreshAsync();
    }

    [RelayCommand]
    private async Task DeleteAsync(DestinationItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        if (!await ConfirmAsync("Destinations.DeleteTitle", Loc.F("Destinations.DeleteBody", item.Name), danger: true, typed: item.Name, confirmKey: "Common.Delete")) return;
        if (await RunAsync(() => Api.DeleteDestinationAsync(item.Id), "Destinations.Deleted")) await RefreshAsync();
    }

    [RelayCommand]
    private async Task TestAsync(DestinationItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        ProviderCheckResult? r = null;
        await RunAsync(async () => r = await Api.TestDestinationAsync(new DestinationEdit { Destination = item.Destination }));
        if (r is not null) await S.Dialogs.ShowAsync(ChecksDialogViewModel.FromProvider(Loc.F("Destinations.TestTitle", item.Name), r));
        _ = LoadSpaceAsync(item);
    }

    [RelayCommand]
    private async Task AddAccountAsync()
    {
        var dlg = new CloudAccountDialogViewModel(S, null);
        if (await S.Dialogs.ShowAsync(dlg)) await RefreshAsync();
    }

    [RelayCommand]
    private async Task ReconnectAccountAsync(CloudAccount? account)
    {
        account ??= SelectedAccount;
        if (account is null) return;
        var dlg = new CloudAccountDialogViewModel(S, account);
        if (await S.Dialogs.ShowAsync(dlg)) await RefreshAsync();
    }

    [RelayCommand]
    private async Task DeleteAccountAsync(CloudAccount? account)
    {
        account ??= SelectedAccount;
        if (account is null) return;
        var used = _all.Where(d => d.Destination.CloudAccountId == account.Id).Select(d => d.Name).ToList();
        if (used.Count > 0)
        {
            await S.Dialogs.AlertAsync(Loc.T("Accounts.InUseTitle"), Loc.F("Accounts.InUseBody", account.DisplayName), Tone.Warning, used);
            return;
        }
        if (!await ConfirmAsync("Accounts.DeleteTitle", Loc.F("Accounts.DeleteBody", account.DisplayName), danger: true, typed: account.DisplayName, confirmKey: "Common.Delete")) return;
        if (await RunAsync(() => Api.DeleteCloudAccountAsync(account.Id), "Accounts.Deleted")) await RefreshAsync();
    }
}

/// <summary>Add / edit a storage destination. Fields shown depend on the kind.</summary>
public sealed partial class DestinationEditorViewModel : DialogViewModel
{
    private readonly AppServices _s;
    private readonly StorageDestination _original;

    public DestinationEditorViewModel(AppServices s, StorageDestination? existing, IEnumerable<CloudAccount> accounts)
    {
        _s = s;
        IsNew = existing is null;
        _original = existing ?? new StorageDestination();
        Title = IsNew ? Loc.T("Destinations.AddTitle") : Loc.F("Destinations.EditTitle", _original.Name);
        AllAccounts = accounts.ToList();
        Kinds = Options.ForEnum<DestinationKind>();
        _name = _original.Name;
        _kind = _original.Kind;
        _enabled = _original.Enabled;
        _rootPath = _original.RootPath;
        _networkUsername = _original.NetworkUsername;
        _cloudAccountId = _original.CloudAccountId;
        _remoteFolderId = _original.RemoteFolderId;
        _remoteFolderPath = _original.RemoteFolderPath;
        _folderTemplate = _original.FolderTemplate;
        _minimumFreeGb = _original.MinimumFreeBytes / 1073741824.0;
        _maxBandwidthKBps = _original.MaxBandwidthKBps;
        _immutableStorage = _original.ImmutableStorage;
        _offlineRotation = _original.OfflineRotation;
        _volumeId = _original.VolumeId;
        _volumeLabel = _original.VolumeLabel;
        UpdateAccounts();
    }

    public override double DialogWidth => 760;
    public bool IsNew { get; }
    public List<Option<DestinationKind>> Kinds { get; }
    private List<CloudAccount> AllAccounts { get; }

    [ObservableProperty] private string _name;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsFolderKind), nameof(IsNetwork), nameof(IsUsb), nameof(IsCloud), nameof(KindHint))] private DestinationKind _kind;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string? _rootPath;
    [ObservableProperty] private string? _networkUsername;
    [ObservableProperty] private string? _password;
    [ObservableProperty] private Guid? _cloudAccountId;
    [ObservableProperty] private string? _remoteFolderId;
    [ObservableProperty] private string? _remoteFolderPath;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TemplatePreview), nameof(TemplateError))] private string _folderTemplate;
    [ObservableProperty] private double _minimumFreeGb;
    [ObservableProperty] private int _maxBandwidthKBps;
    [ObservableProperty] private bool _immutableStorage;
    [ObservableProperty] private bool _offlineRotation;
    [ObservableProperty] private string? _volumeId;
    [ObservableProperty] private string? _volumeLabel;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private List<Option<Guid?>> _accountOptions = new();
    public ObservableCollection<UsbVolume> UsbVolumes { get; } = new();
    [ObservableProperty] private UsbVolume? _selectedUsb;
    [ObservableProperty] private bool _isTesting;

    public bool IsFolderKind => Kind is DestinationKind.Local or DestinationKind.Network or DestinationKind.Usb;
    public bool IsNetwork => Kind == DestinationKind.Network;
    public bool IsUsb => Kind == DestinationKind.Usb;
    public bool IsCloud => Kind is DestinationKind.GoogleDrive or DestinationKind.OneDrive;
    public string KindHint => Loc.T($"Destinations.KindHint.{Kind}");
    public List<Option<string>> Tokens { get; } = TemplateEngine.Tokens.Select(t => new Option<string>(t, "{" + t + "}")).ToList();

    public string TemplatePreview
    {
        get
        {
            var ctx = new NamingContext("Jordan-Server", "MSSQLSERVER", "RIVAGE_JOR_LIVE", DateTimeOffset.Now, BackupType.Full, true, true, "a1b2c3d4");
            return Core.Naming.FolderTemplate.Render(FolderTemplate ?? "", ctx) + "/";
        }
    }

    public string? TemplateError
    {
        get
        {
            var unknown = TemplateEngine.FindUnknownTokens(FolderTemplate ?? "");
            return unknown.Count == 0 ? null : Loc.F("Naming.UnknownTokens", string.Join(", ", unknown.Select(t => "{" + t + "}")));
        }
    }

    partial void OnKindChanged(DestinationKind value)
    {
        UpdateAccounts();
        if (value == DestinationKind.Usb && UsbVolumes.Count == 0) _ = LoadUsbAsync();
    }

    partial void OnSelectedUsbChanged(UsbVolume? value)
    {
        if (value is null) return;
        VolumeId = value.VolumeId;
        VolumeLabel = value.Label;
    }

    private void UpdateAccounts()
    {
        var provider = Kind;
        var opts = new List<Option<Guid?>> { new(null, Loc.T("Destinations.PickAccount")) };
        opts.AddRange(AllAccounts.Where(a => a.Provider == provider).Select(a => new Option<Guid?>(a.Id, $"{a.DisplayName}{(a.AccountEmail is null ? "" : " · " + a.AccountEmail)}")));
        AccountOptions = opts;
        if (CloudAccountId is { } id && !opts.Any(o => o.Value == id)) CloudAccountId = null;
    }

    public async Task LoadUsbAsync()
    {
        try
        {
            var vols = await _s.Gateway.Api.GetUsbVolumesAsync();
            UsbVolumes.Clear();
            foreach (var v in vols) UsbVolumes.Add(v);
            SelectedUsb = UsbVolumes.FirstOrDefault(v => v.VolumeId == VolumeId);
        }
        catch (Exception ex) { UiLog.Warn($"USB list failed: {ex.Message}"); }
    }

    [RelayCommand] private Task RefreshUsb() => LoadUsbAsync();

    [RelayCommand]
    private void BrowseFolder()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = Loc.T("Destinations.PickFolder") };
        if (!string.IsNullOrWhiteSpace(RootPath) && Directory.Exists(RootPath)) dlg.InitialDirectory = RootPath;
        if (dlg.ShowDialog() == true) RootPath = dlg.FolderName;
    }

    [RelayCommand]
    private async Task BrowseCloudAsync()
    {
        if (CloudAccountId is not { } accountId) { Error = Loc.T("Destinations.PickAccountFirst"); return; }
        var dlg = new CloudFolderPickerViewModel(_s, accountId);
        _ = dlg.LoadAsync(null, null);
        if (await _s.Dialogs.ShowAsync(dlg) && dlg.Chosen is { } f)
        {
            RemoteFolderId = f.Id;
            RemoteFolderPath = f.Path;
        }
    }

    [RelayCommand]
    private void InsertToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        var t = FolderTemplate ?? "";
        FolderTemplate = t.Length == 0 || t.EndsWith('/') ? t + "{" + token + "}" : t + "/{" + token + "}";
    }

    [RelayCommand] private void ResetTemplate() => FolderTemplate = Core.Naming.FolderTemplate.Default;

    private string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) return Loc.T("Destinations.Err.Name");
        if (TemplateError is { } te) return te;
        switch (Kind)
        {
            case DestinationKind.Local:
                if (string.IsNullOrWhiteSpace(RootPath) || !Path.IsPathRooted(RootPath)) return Loc.T("Destinations.Err.LocalPath");
                break;
            case DestinationKind.Network:
                if (string.IsNullOrWhiteSpace(RootPath) || !RootPath.StartsWith(@"\\", StringComparison.Ordinal)) return Loc.T("Destinations.Err.Unc");
                break;
            case DestinationKind.Usb:
                if (string.IsNullOrWhiteSpace(VolumeId)) return Loc.T("Destinations.Err.Usb");
                break;
            default:
                if (CloudAccountId is null) return Loc.T("Destinations.PickAccountFirst");
                break;
        }
        if (MinimumFreeGb < 0 || MaxBandwidthKBps < 0) return Loc.T("Wizard.Err.Negative");
        return null;
    }

    private DestinationEdit Build()
    {
        var d = System.Text.Json.JsonSerializer.Deserialize<StorageDestination>(System.Text.Json.JsonSerializer.Serialize(_original))!;
        d.Name = Name.Trim();
        d.Kind = Kind;
        d.Enabled = Enabled;
        d.RootPath = IsCloud ? null : RootPath?.Trim();
        d.NetworkUsername = IsNetwork ? NetworkUsername?.Trim() : null;
        d.VolumeId = IsUsb ? VolumeId : null;
        d.VolumeLabel = IsUsb ? VolumeLabel : null;
        d.CloudAccountId = IsCloud ? CloudAccountId : null;
        d.RemoteFolderId = IsCloud ? RemoteFolderId : null;
        d.RemoteFolderPath = IsCloud ? RemoteFolderPath : null;
        d.FolderTemplate = string.IsNullOrWhiteSpace(FolderTemplate) ? Core.Naming.FolderTemplate.Default : FolderTemplate.Trim();
        d.MinimumFreeBytes = (long)(MinimumFreeGb * 1073741824.0);
        d.MaxBandwidthKBps = MaxBandwidthKBps;
        d.ImmutableStorage = ImmutableStorage;
        d.OfflineRotation = OfflineRotation;
        d.ModifiedUtc = DateTimeOffset.UtcNow;
        return new DestinationEdit { Destination = d, Password = IsNetwork && !string.IsNullOrEmpty(Password) ? Password : null };
    }

    [RelayCommand]
    private async Task TestAsync()
    {
        Error = Validate();
        if (Error is not null) return;
        IsTesting = true;
        try
        {
            var r = await _s.Gateway.Api.TestDestinationAsync(Build());
            await _s.Dialogs.ShowAsync(ChecksDialogViewModel.FromProvider(Loc.F("Destinations.TestTitle", Name), r));
        }
        catch (Exception ex) { await _s.Dialogs.ErrorAsync(ex); }
        finally { IsTesting = false; }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        Error = Validate();
        if (Error is not null) return;
        IsBusy = true;
        try
        {
            await _s.Gateway.Api.SaveDestinationAsync(Build());
            _s.Toasts.Success(Loc.T("Destinations.Saved"), Name);
            IsBusy = false;
            Close(true);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            await _s.Dialogs.ErrorAsync(ex);
        }
    }
}

/// <summary>Browses folders of a connected cloud account.</summary>
public sealed partial class CloudFolderPickerViewModel : DialogViewModel
{
    private readonly AppServices _s;
    private readonly Guid _accountId;
    private readonly Stack<CloudFolder?> _history = new();
    private CloudFolder? _current;

    public CloudFolderPickerViewModel(AppServices s, Guid accountId)
    {
        _s = s;
        _accountId = accountId;
        Title = Loc.T("CloudPicker.Title");
    }

    public override double DialogWidth => 560;
    public ObservableCollection<CloudFolder> Folders { get; } = new();
    [ObservableProperty] private CloudFolder? _selected;
    [ObservableProperty] private string _currentPath = "/";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _canGoUp;
    public CloudFolder? Chosen { get; private set; }

    public async Task LoadAsync(CloudFolder? folder, CloudFolder? from)
    {
        IsLoading = true;
        Error = null;
        try
        {
            var list = await _s.Gateway.Api.BrowseCloudFoldersAsync(_accountId, folder?.Id);
            Folders.Clear();
            foreach (var f in list.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)) Folders.Add(f);
            _current = folder;
            CurrentPath = folder?.Path ?? "/";
            CanGoUp = folder is not null;
        }
        catch (Exception ex) { Error = ErrorText.From(ErrorText.Unwrap(ex)); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    private async Task OpenAsync(CloudFolder? folder)
    {
        folder ??= Selected;
        if (folder is null) return;
        _history.Push(_current);
        await LoadAsync(folder, _current);
    }

    [RelayCommand]
    private async Task UpAsync()
    {
        var parent = _history.Count > 0 ? _history.Pop() : null;
        await LoadAsync(parent, null);
    }

    [RelayCommand]
    private void ChooseCurrent()
    {
        Chosen = Selected ?? _current ?? new CloudFolder { Id = "root", Name = "/", Path = "/" };
        Close(true);
    }
}

/// <summary>Connects a Google Drive / OneDrive account through the in-app PKCE OAuth flow.</summary>
public sealed partial class CloudAccountDialogViewModel : DialogViewModel
{
    private readonly AppServices _s;
    private readonly CloudAccount? _existing;
    private CancellationTokenSource? _cts;

    public CloudAccountDialogViewModel(AppServices s, CloudAccount? existing)
    {
        _s = s;
        _existing = existing;
        Title = existing is null ? Loc.T("Accounts.AddTitle") : Loc.F("Accounts.ReconnectTitle", existing.DisplayName);
        Providers = Options.ForEnum<DestinationKind>(DestinationKind.Local, DestinationKind.Network, DestinationKind.Usb);
        _provider = existing?.Provider ?? DestinationKind.GoogleDrive;
        _displayName = existing?.DisplayName ?? "";
        _clientId = existing?.ClientId ?? "";
        _tenant = existing?.Tenant;
        IsExisting = existing is not null;
    }

    public override double DialogWidth => 620;
    public bool IsExisting { get; }
    public List<Option<DestinationKind>> Providers { get; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsGoogle), nameof(IsMicrosoft), nameof(ProviderHint))] private DestinationKind _provider;
    [ObservableProperty] private string _displayName;
    [ObservableProperty] private string _clientId;
    [ObservableProperty] private string? _clientSecret;
    [ObservableProperty] private string? _tenant;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isAuthorizing;
    public bool IsGoogle => Provider == DestinationKind.GoogleDrive;
    public bool IsMicrosoft => Provider == DestinationKind.OneDrive;
    public string ProviderHint => Loc.T(IsGoogle ? "Accounts.GoogleHint" : "Accounts.MicrosoftHint");

    public override void Cancel()
    {
        _cts?.Cancel();
        if (IsBusy && !IsAuthorizing) return;
        Close(false);
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        Error = null;
        if (string.IsNullOrWhiteSpace(DisplayName)) { Error = Loc.T("Accounts.Err.Name"); return; }
        if (string.IsNullOrWhiteSpace(ClientId)) { Error = Loc.T("OAuth.ClientIdRequired"); return; }
        IsBusy = true;
        IsAuthorizing = true;
        Status = Loc.T("Accounts.WaitingForBrowser");
        _cts = new CancellationTokenSource();
        try
        {
            var oauth = (OAuthService)_s.Provider.GetService(typeof(OAuthService))!;
            var result = IsGoogle
                ? await oauth.AuthorizeGoogleAsync(ClientId.Trim(), string.IsNullOrWhiteSpace(ClientSecret) ? null : ClientSecret.Trim(), _cts.Token)
                : await oauth.AuthorizeMicrosoftAsync(ClientId.Trim(), string.IsNullOrWhiteSpace(Tenant) ? null : Tenant.Trim(), _cts.Token);
            IsAuthorizing = false;
            Status = Loc.T("Accounts.Saving");
            var account = _existing is null ? new CloudAccount() :
                System.Text.Json.JsonSerializer.Deserialize<CloudAccount>(System.Text.Json.JsonSerializer.Serialize(_existing))!;
            account.Provider = Provider;
            account.DisplayName = DisplayName.Trim();
            account.ClientId = ClientId.Trim();
            account.Tenant = IsMicrosoft ? (string.IsNullOrWhiteSpace(Tenant) ? null : Tenant.Trim()) : null;
            account.AccountEmail = result.Email ?? account.AccountEmail;
            await _s.Gateway.Api.SaveCloudAccountAsync(new CloudAccountEdit
            {
                Account = account,
                RefreshToken = result.RefreshToken,
                ClientSecret = IsGoogle && !string.IsNullOrWhiteSpace(ClientSecret) ? ClientSecret.Trim() : null,
            });
            _s.Toasts.Success(Loc.T("Accounts.Connected"), result.Email ?? account.DisplayName);
            IsBusy = false;
            Close(true);
        }
        catch (OperationCanceledException)
        {
            Status = null;
            Error = Loc.T("Accounts.Cancelled");
        }
        catch (Exception ex)
        {
            Status = null;
            Error = ErrorText.From(ErrorText.Unwrap(ex));
        }
        finally
        {
            IsBusy = false;
            IsAuthorizing = false;
            _cts?.Dispose();
            _cts = null;
        }
    }
}
