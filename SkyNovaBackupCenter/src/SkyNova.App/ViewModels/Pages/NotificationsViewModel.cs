using SkyNova.App.ViewModels.Dialogs;

namespace SkyNova.App.ViewModels.Pages;

public sealed class FeedItem(NotificationMessage m)
{
    public NotificationMessage Message { get; } = m;
    public Severity Severity => m.Severity;
    public string Title => m.Title;
    public string Body => m.Body;
    public string EventText => Loc.Enum(m.Event);
    public NotificationEvent Event => m.Event;
    public DateTimeOffset? When => m.WhenUtc;
    public string Context => string.Join(" · ", new[] { m.ServerName, m.DatabaseName }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public bool HasContext => Context.Length > 0;
}

public sealed class ChannelItem(NotificationChannel c)
{
    public NotificationChannel Channel { get; } = c;
    public Guid Id => c.Id;
    public string Name => c.Name;
    public NotificationChannelKind Kind => c.Kind;
    public bool Enabled => c.Enabled;
    public string Events => c.Events.Count == 0 ? Loc.T("Notify.NoEvents") : Loc.F("Notify.EventCount", c.Events.Count);
    public string Target => c.Kind switch
    {
        NotificationChannelKind.Email => c.Settings.GetValueOrDefault("to") ?? Format.Dash,
        NotificationChannelKind.Telegram => c.Settings.GetValueOrDefault("chatId") ?? c.Settings.GetValueOrDefault("chat_id") ?? Format.Dash,
        NotificationChannelKind.Webhook => c.Settings.GetValueOrDefault("url") ?? Format.Dash,
        NotificationChannelKind.Teams => Loc.T("Notify.StoredSecurely"),
        _ => Loc.T("Notify.ThisComputer"),
    };
}

public sealed partial class NotificationsViewModel : PageViewModel
{
    public NotificationsViewModel(AppServices services) : base(services)
    {
        Gateway.NotificationReceived += m =>
        {
            Feed.Insert(0, new FeedItem(m));
            while (Feed.Count > 200) Feed.RemoveAt(Feed.Count - 1);
            UnreadSinceVisit++;
        };
    }

    public override string TitleKey => "Nav.Notifications";
    public override string Glyph => IconGlyph.Bell;
    public override IRelayCommand? NewItemCommand => AddChannelCommand;

    public ObservableCollection<FeedItem> Feed { get; } = new();
    public ObservableCollection<ChannelItem> Channels { get; } = new();
    [ObservableProperty] private ChannelItem? _selectedChannel;
    public List<Option<Severity?>> SeverityOptions { get; private set; } = Options.ForEnumWithAll<Severity>();
    [ObservableProperty] private Severity? _severityFilter;
    [ObservableProperty] private int _unreadSinceVisit;
    private List<FeedItem> _feedAll = new();

    partial void OnSeverityFilterChanged(Severity? value) => ApplyFeed();

    public override void OnNavigatedTo() { base.OnNavigatedTo(); UnreadSinceVisit = 0; }

    protected override async Task LoadAsync()
    {
        var feedT = Api.GetRecentNotificationsAsync(200);
        var chT = Api.GetNotificationChannelsAsync();
        await Task.WhenAll(feedT, chT);
        SeverityOptions = Options.ForEnumWithAll<Severity>();
        OnPropertyChanged(nameof(SeverityOptions));
        _feedAll = feedT.Result.OrderByDescending(m => m.WhenUtc).Select(m => new FeedItem(m)).ToList();
        ApplyFeed();
        Channels.Clear();
        foreach (var c in chT.Result.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)) Channels.Add(new ChannelItem(c));
        IsEmpty = false;
    }

    private void ApplyFeed()
    {
        Feed.Clear();
        foreach (var f in _feedAll.Where(f => SeverityFilter is null || f.Severity == SeverityFilter)) Feed.Add(f);
    }

    [RelayCommand]
    private async Task AddChannelAsync()
    {
        var dlg = new ChannelEditorViewModel(S, null);
        if (await S.Dialogs.ShowAsync(dlg)) await RefreshAsync();
    }

    [RelayCommand]
    private async Task EditChannelAsync(ChannelItem? item)
    {
        item ??= SelectedChannel;
        if (item is null) return;
        var dlg = new ChannelEditorViewModel(S, item.Channel);
        if (await S.Dialogs.ShowAsync(dlg)) await RefreshAsync();
    }

    [RelayCommand]
    private async Task DeleteChannelAsync(ChannelItem? item)
    {
        item ??= SelectedChannel;
        if (item is null) return;
        if (!await ConfirmAsync("Notify.DeleteTitle", Loc.F("Notify.DeleteBody", item.Name), danger: true, typed: item.Name, confirmKey: "Common.Delete")) return;
        if (await RunAsync(() => Api.DeleteNotificationChannelAsync(item.Id), "Notify.Deleted")) await RefreshAsync();
    }

    [RelayCommand]
    private async Task TestChannelAsync(ChannelItem? item)
    {
        item ??= SelectedChannel;
        if (item is null) return;
        PlanCheck? r = null;
        await RunAsync(async () => r = await Api.TestNotificationChannelAsync(item.Id));
        if (r is not null) await S.Dialogs.ShowAsync(ChecksDialogViewModel.FromChecks(Loc.F("Notify.TestTitle", item.Name), new[] { r }));
    }

    [RelayCommand]
    private void ClearFeedFilter() => SeverityFilter = null;
}

public sealed partial class SettingField(string key, string labelKey, string? value, bool ltr = true, string? placeholder = null, IReadOnlyList<string>? choices = null) : ObservableObject
{
    public string Key { get; } = key;
    public string Label => Loc.T(labelKey);
    public bool Ltr { get; } = ltr;
    public string? Placeholder { get; } = placeholder;
    public IReadOnlyList<string>? Choices { get; } = choices;
    public bool HasChoices => Choices is { Count: > 0 };
    public bool IsText => !HasChoices;
    [ObservableProperty] private string? _value = value;
}

/// <summary>Notification channel editor. The secret is sent only through the dedicated parameter and never displayed back.</summary>
public sealed partial class ChannelEditorViewModel : DialogViewModel
{
    private readonly AppServices _s;
    private readonly NotificationChannel _original;

    public ChannelEditorViewModel(AppServices s, NotificationChannel? existing)
    {
        _s = s;
        IsNew = existing is null;
        _original = existing ?? new NotificationChannel { Events = new() { NotificationEvent.BackupFailed, NotificationEvent.ServiceStopped, NotificationEvent.RpoExceeded } };
        Title = IsNew ? Loc.T("Notify.AddTitle") : Loc.F("Notify.EditTitle", _original.Name);
        Kinds = Options.ForEnum<NotificationChannelKind>();
        _name = _original.Name;
        _kind = _original.Kind;
        _enabled = _original.Enabled;
        HasStoredSecret = !string.IsNullOrEmpty(_original.SecretRef);
        Events = Enum.GetValues<NotificationEvent>().Select(e => new Selectable<NotificationEvent>(e, Loc.Enum(e), _original.Events.Contains(e))).ToList();
        BuildFields();
    }

    public override double DialogWidth => 720;
    public bool IsNew { get; }
    public bool HasStoredSecret { get; }
    public List<Option<NotificationChannelKind>> Kinds { get; }
    public List<Selectable<NotificationEvent>> Events { get; }
    public ObservableCollection<SettingField> Fields { get; } = new();
    [ObservableProperty] private string _name;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SecretLabel), nameof(UsesSecret), nameof(SecretRequired), nameof(KindHint))] private NotificationChannelKind _kind;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string? _secret;
    [ObservableProperty] private string? _error;

    public bool UsesSecret => Kind != NotificationChannelKind.WindowsToast;
    public bool SecretRequired => Kind is NotificationChannelKind.Telegram or NotificationChannelKind.Teams && !(HasStoredSecret && Kind == _original.Kind);
    public string SecretLabel => Loc.T($"Notify.Secret.{Kind}");
    public string KindHint => Loc.T($"Notify.KindHint.{Kind}");

    partial void OnKindChanged(NotificationChannelKind value) => BuildFields();

    private void BuildFields()
    {
        string? V(string k) => _original.Settings.TryGetValue(k, out var v) ? v : null;
        Fields.Clear();
        switch (Kind)
        {
            case NotificationChannelKind.Email:
                Fields.Add(new SettingField("host", "Notify.Field.Host", V("host"), placeholder: "smtp.example.com"));
                Fields.Add(new SettingField("port", "Notify.Field.Port", V("port"), placeholder: "587"));
                Fields.Add(new SettingField("security", "Notify.Field.Security", V("security") ?? "auto", choices: new[] { "auto", "starttls", "sslonconnect", "starttlswhenavailable", "none" }));
                Fields.Add(new SettingField("username", "Notify.Field.Username", V("username")));
                Fields.Add(new SettingField("from", "Notify.Field.From", V("from"), placeholder: "backup@example.com"));
                Fields.Add(new SettingField("to", "Notify.Field.To", V("to"), placeholder: "dba@example.com; ops@example.com"));
                Fields.Add(new SettingField("subjectPrefix", "Notify.Field.SubjectPrefix", V("subjectPrefix"), ltr: false, placeholder: "[SkyNova]"));
                Fields.Add(new SettingField("timeoutSeconds", "Notify.Field.Timeout", V("timeoutSeconds"), placeholder: "30"));
                break;
            case NotificationChannelKind.Telegram:
                Fields.Add(new SettingField("chatId", "Notify.Field.ChatId", V("chatId") ?? V("chat_id"), placeholder: "-1001234567890"));
                Fields.Add(new SettingField("apiBaseUrl", "Notify.Field.ApiBaseUrl", V("apiBaseUrl"), placeholder: "https://api.telegram.org"));
                break;
            case NotificationChannelKind.Webhook:
                Fields.Add(new SettingField("url", "Notify.Field.Url", V("url"), placeholder: "https://hooks.example.com/skynova"));
                Fields.Add(new SettingField("method", "Notify.Field.Method", V("method") ?? "POST", choices: new[] { "POST", "PUT", "PATCH" }));
                break;
        }
    }

    private string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) return Loc.T("Notify.Err.Name");
        string? F(string k) => Fields.FirstOrDefault(f => f.Key == k)?.Value?.Trim();
        switch (Kind)
        {
            case NotificationChannelKind.Email:
                if (string.IsNullOrEmpty(F("host")) || string.IsNullOrEmpty(F("from")) || string.IsNullOrEmpty(F("to"))) return Loc.T("Notify.Err.Email");
                if (!string.IsNullOrEmpty(F("port")) && !(int.TryParse(F("port"), out var p) && p is > 0 and < 65536)) return Loc.T("Validation.Port");
                if (!string.IsNullOrEmpty(F("username")) && string.IsNullOrEmpty(Secret) && !HasStoredSecret) return Loc.T("Notify.Err.Password");
                break;
            case NotificationChannelKind.Telegram:
                if (string.IsNullOrEmpty(F("chatId"))) return Loc.T("Notify.Err.ChatId");
                break;
            case NotificationChannelKind.Webhook:
                if (!Uri.TryCreate(F("url"), UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http")) return Loc.T("Notify.Err.Url");
                break;
        }
        if (SecretRequired && string.IsNullOrWhiteSpace(Secret)) return Loc.T("Notify.Err.Secret");
        if (!Events.Any(e => e.IsSelected)) return Loc.T("Notify.Err.Events");
        return null;
    }

    [RelayCommand]
    private void SelectAllEvents() { foreach (var e in Events) e.IsSelected = true; }

    [RelayCommand]
    private void SelectFailureEvents()
    {
        foreach (var e in Events)
            e.IsSelected = e.Value is not (NotificationEvent.BackupSucceeded or NotificationEvent.DailySummary or NotificationEvent.WeeklySummary);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        Error = Validate();
        if (Error is not null) return;
        IsBusy = true;
        try
        {
            var ch = new NotificationChannel
            {
                Id = _original.Id, Name = Name.Trim(), Kind = Kind, Enabled = Enabled, SecretRef = Kind == _original.Kind ? _original.SecretRef : null,
                Events = Events.Where(e => e.IsSelected).Select(e => e.Value).ToList(),
                Settings = Fields.Where(f => !string.IsNullOrWhiteSpace(f.Value)).ToDictionary(f => f.Key, f => f.Value!.Trim()),
            };
            await _s.Gateway.Api.SaveNotificationChannelAsync(ch, string.IsNullOrWhiteSpace(Secret) ? null : Secret);
            Secret = null;
            _s.Toasts.Success(Loc.T("Notify.Saved"), ch.Name);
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
