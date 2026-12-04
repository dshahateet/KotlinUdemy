using SkyNova.App.ViewModels.Dialogs;

namespace SkyNova.App.ViewModels.Pages;

public sealed class ServerItem(ServerRow row)
{
    public ServerRow Row { get; } = row;
    public SqlServerRegistration Server => Row.Server;
    public ServerSnapshot? Snapshot => Row.Snapshot;
    public string Name => Options.ServerName(Server);
    public string Address => Server.DataSource;
    public object Status => !Server.Enabled ? ServerStatus.Disabled : Snapshot?.Status ?? ServerStatus.Unknown;
    public string Version => Snapshot?.ProductVersion is null ? Format.Dash : $"{Snapshot.ProductVersion} {Snapshot.ProductLevel}".Trim();
    public string Edition => Snapshot?.Edition ?? Format.Dash;
    public double? LatencyMs => Snapshot?.LatencyMs;
    public string Latency => Snapshot?.LatencyMs is { } l ? $"{l.ToString("N0", LocalizationService.CurrentCulture)} {Loc.T("Unit.Ms")}" : Format.Dash;
    public DateTimeOffset? LastConnection => Snapshot?.LastSuccessfulConnectionUtc;
    public int DatabaseCount => Snapshot?.DatabaseCount ?? 0;
    public int SelectedDatabases => Row.SelectedDatabases;
    public bool? Compression => Snapshot?.SupportsNativeCompression;
    public bool? Encryption => Snapshot?.SupportsBackupEncryption;
    public string CompressionText => Compression is null ? Format.Dash : Loc.T(Compression.Value ? "Common.Supported" : "Common.NotSupported");
    public string EncryptionText => Encryption is null ? Format.Dash : Loc.T(Encryption.Value ? "Common.Supported" : "Common.NotSupported");
    public string? LastError => Snapshot?.LastError;
    public string Group => Server.Group ?? "";
    public bool IsRestoreTestServer => Server.IsRestoreTestServer;
}

public sealed partial class ServersViewModel : PageViewModel
{
    private List<ServerItem> _all = new();

    public ServersViewModel(AppServices services) : base(services) { }

    public override string TitleKey => "Nav.Servers";
    public override bool SupportsSearch => true;
    public override IRelayCommand? NewItemCommand => AddCommand;

    public ObservableCollection<ServerItem> Items { get; } = new();
    [ObservableProperty] private ServerItem? _selected;

    protected override async Task LoadAsync()
    {
        var rows = await Api.GetServersAsync();
        _all = rows.Select(r => new ServerItem(r)).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        ApplyFilter();
    }

    protected override void ApplyFilter()
    {
        var q = SearchText.Trim();
        Items.Clear();
        foreach (var i in _all.Where(i => q.Length == 0 || i.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                                          || i.Address.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                                          || i.Group.Contains(q, StringComparison.CurrentCultureIgnoreCase)))
            Items.Add(i);
        IsEmpty = _all.Count == 0;
    }

    [RelayCommand]
    private async Task AddAsync()
    {
        var dlg = new ServerEditorDialogViewModel(S, null);
        if (await S.Dialogs.ShowAsync(dlg)) await RefreshAsync();
    }

    [RelayCommand]
    private async Task EditAsync(ServerItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        var dlg = new ServerEditorDialogViewModel(S, item.Server);
        if (await S.Dialogs.ShowAsync(dlg)) await RefreshAsync();
    }

    [RelayCommand]
    private async Task DeleteAsync(ServerItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        if (!await ConfirmAsync("Servers.DeleteTitle", Loc.F("Servers.DeleteBody", item.Name), danger: true, typed: item.Name, confirmKey: "Common.Delete")) return;
        if (await RunAsync(() => Api.DeleteServerAsync(item.Server.Id), "Servers.Deleted")) await RefreshAsync();
    }

    [RelayCommand]
    private async Task TestAsync(ServerItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        ConnectionTestResultView? view = null;
        await RunAsync(async () =>
        {
            var r = await Api.TestServerAsync(new ServerEdit { Server = item.Server, Password = null });
            view = new ConnectionTestResultView(r);
        });
        if (view is not null) await S.Dialogs.ShowAsync(new ConnectionTestDialogViewModel(item.Name, view));
    }

    [RelayCommand]
    private async Task RefreshDatabasesAsync(ServerItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        await RunAsync(async () =>
        {
            var dbs = await Api.RefreshDatabasesAsync(item.Server.Id);
            S.Toasts.Success(Loc.T("Servers.DatabasesRefreshed"), Loc.F("Servers.DatabasesFound", dbs.Count, item.Name));
        });
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task TestStagingAsync(ServerItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        List<PlanCheck>? checks = null;
        await RunAsync(async () => checks = await Api.TestServerStagingAsync(item.Server.Id));
        if (checks is not null) await S.Dialogs.ShowAsync(ChecksDialogViewModel.FromChecks(Loc.F("Servers.StagingTitle", item.Name), checks));
    }

    [RelayCommand]
    private void ShowDatabases(ServerItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        var page = S.Navigation.NavigateTo<DatabasesViewModel>();
        page.FilterServer(item.Server.Id);
    }
}
