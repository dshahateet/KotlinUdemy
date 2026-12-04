using Microsoft.Extensions.DependencyInjection;
using SkyNova.App.ViewModels.Pages;
using SkyNova.App.ViewModels.Wizards;

namespace SkyNova.App.ViewModels;

public sealed record NavDefinition(string TitleKey, string Glyph, Type PageType, string? SectionKey = null);

public sealed partial class NavItem(NavDefinition definition, int index) : ObservableObject
{
    public NavDefinition Definition { get; } = definition;
    public int Index { get; } = index;
    public string TitleKey => Definition.TitleKey;
    public string Glyph => Definition.Glyph;
    public string? SectionKey => Definition.SectionKey;
    public bool HasSection => SectionKey is not null;
    public string Title => Loc.T(TitleKey);
    public string SectionTitle => SectionKey is null ? "" : Loc.T(SectionKey);
    public string ToolTipText => Index < 9 ? $"{Title}  ({Shortcut})" : Title;
    public void RefreshText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(SectionTitle));
        OnPropertyChanged(nameof(ToolTipText));
    }
    public string Shortcut => Index < 9 ? $"Ctrl+{Index + 1}" : "";
    [ObservableProperty] private bool _isSelected;
}

/// <summary>Main window view-model: sidebar navigation, top bar (search, connection, user, theme, language), shortcuts, toasts.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    public static readonly IReadOnlyList<NavDefinition> NavDefinitions = new NavDefinition[]
    {
        new("Nav.Overview", IconGlyph.Home, typeof(OverviewViewModel), "Nav.Section.Monitor"),
        new("Nav.Servers", IconGlyph.Server, typeof(ServersViewModel), "Nav.Section.Protect"),
        new("Nav.Databases", IconGlyph.Database, typeof(DatabasesViewModel)),
        new("Nav.Plans", IconGlyph.Plan, typeof(PlansViewModel)),
        new("Nav.Calendar", IconGlyph.Calendar, typeof(CalendarViewModel)),
        new("Nav.Storage", IconGlyph.Storage, typeof(DestinationsViewModel)),
        new("Nav.Compression", IconGlyph.Compression, typeof(CompressionViewModel)),
        new("Nav.Activity", IconGlyph.Activity, typeof(ActivityViewModel), "Nav.Section.Operate"),
        new("Nav.History", IconGlyph.History, typeof(HistoryViewModel)),
        new("Nav.Restore", IconGlyph.Restore, typeof(RestoreViewModel), "Nav.Section.Recover"),
        new("Nav.RecoveryTesting", IconGlyph.RecoveryTest, typeof(RecoveryTestingViewModel)),
        new("Nav.Reports", IconGlyph.Report, typeof(ReportsViewModel), "Nav.Section.Manage"),
        new("Nav.Notifications", IconGlyph.Bell, typeof(NotificationsViewModel)),
        new("Nav.Diagnostics", IconGlyph.Diagnostics, typeof(DiagnosticsViewModel)),
        new("Nav.Security", IconGlyph.Lock, typeof(SecurityViewModel)),
        new("Nav.Service", IconGlyph.System, typeof(ServiceManagementViewModel)),
        new("Nav.Settings", IconGlyph.Settings, typeof(SettingsViewModel)),
    };

    private readonly IServiceProvider _provider;

    public ShellViewModel(AppServices services)
    {
        S = services;
        _provider = services.Provider;
        NavItems = NavDefinitions.Select((d, i) => new NavItem(d, i)).ToList();
        Navigation.Navigated += OnNavigated;
        Navigation.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NavigationService.Current)) { OnPropertyChanged(nameof(PageTitleKey)); OnPropertyChanged(nameof(PageTitle)); }
        };
        S.Gateway.NotificationReceived += OnServiceNotification;
        S.Gateway.Connected += () => S.Toasts.Success(Loc.T("Service.ConnectedToast"), S.Gateway.Caller?.AccountName);
        S.Gateway.Disconnected += () => S.Toasts.Warning(Loc.T("Service.DisconnectedToast"), Loc.T("Service.Reconnecting"));
        S.Gateway.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ServiceGateway.Caller) or nameof(ServiceGateway.IsConnected)) OnPropertyChanged(nameof(UserRoleText));
        };
        S.Localization.LanguageChanged += (_, _) => OnLanguageChanged();
        S.Theme.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ThemeService.IsDark)) Navigation.ReloadView(); };
        _isSidebarCollapsed = S.Preferences.Current.SidebarCollapsed;
        UiWatchdog.CurrentPage = () => Navigation.Current?.GetType().Name;
    }

    public AppServices S { get; }
    public NavigationService Navigation => S.Navigation;
    public ServiceGateway Gateway => S.Gateway;
    public DialogService Dialogs => S.Dialogs;
    public ToastService Toasts => S.Toasts;
    public LocalizationService Localization => S.Localization;
    public ThemeService Theme => S.Theme;
    public IReadOnlyList<NavItem> NavItems { get; }

    public string PageTitleKey => Navigation.Current?.TitleKey ?? "App.Name";
    public string PageTitle => Loc.T(PageTitleKey);
    public string UserRoleText => Gateway.Caller is { } c ? Loc.Enum(c.Role) : Loc.T("Common.Unknown");

    [ObservableProperty] private bool _isSidebarCollapsed;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool _isSearchOpen;
    [ObservableProperty] private FirstRunWizardViewModel? _firstRun;

    public ObservableCollection<NavItem> SearchSuggestions { get; } = new();

    public void Start(bool showFirstRun)
    {
        Navigation.NavigateTo<OverviewViewModel>();
        if (showFirstRun) ShowFirstRun();
    }

    public void ShowFirstRun()
    {
        var wizard = _provider.GetRequiredService<FirstRunWizardViewModel>();
        wizard.Closed += () => FirstRun = null;
        FirstRun = wizard;
    }

    partial void OnIsSidebarCollapsedChanged(bool value) => S.Preferences.Update(p => p.SidebarCollapsed = value);

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    [RelayCommand]
    private void Navigate(NavItem? item)
    {
        if (item is null) return;
        var page = (PageViewModel)_provider.GetRequiredService(item.Definition.PageType);
        Navigation.NavigateTo(page);
    }

    [RelayCommand]
    private void NavigateIndex(string? index)
    {
        if (FirstRun is not null || Dialogs.HasDialog) return;
        if (int.TryParse(index, out var i) && i >= 1 && i <= NavItems.Count) Navigate(NavItems[i - 1]);
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (Navigation.Current is { } page) await page.RefreshAsync();
    }

    [RelayCommand]
    private void NewItem()
    {
        if (Dialogs.HasDialog || FirstRun is not null) return;
        if (Navigation.Current?.NewItemCommand is { } cmd && cmd.CanExecute(null)) cmd.Execute(null);
    }

    [RelayCommand]
    private void BackupNow()
    {
        if (Dialogs.HasDialog || FirstRun is not null) return;
        if (Navigation.Current is DatabasesViewModel db)
        {
            if (db.BackupNowCommand.CanExecute(db.Selected)) db.BackupNowCommand.Execute(db.Selected);
            else S.Toasts.Info(Loc.T("Databases.SelectFirst"));
        }
        else Navigation.NavigateTo<DatabasesViewModel>();
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        S.Theme.Toggle();
        S.Preferences.Update(p => p.Theme = S.Theme.ThemeSetting);
    }

    [RelayCommand]
    private void ToggleLanguage()
    {
        var next = S.Localization.Language == "ar" ? "en" : "ar";
        SetLanguage(next);
    }

    public void SetLanguage(string code)
    {
        S.Localization.Apply(code);
        S.Preferences.Update(p => p.Language = code);
    }

    public void SetTheme(string theme)
    {
        S.Theme.Apply(theme);
        S.Preferences.Update(p => p.Theme = theme);
    }

    private void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(UserRoleText));
        OnPropertyChanged(nameof(PageTitle));
        foreach (var item in NavItems) item.RefreshText();
        Navigation.ReloadView();
        if (Navigation.Current is { HasLoaded: true } page) _ = page.RefreshAsync();
    }

    partial void OnSearchTextChanged(string value)
    {
        SearchSuggestions.Clear();
        var text = value?.Trim() ?? "";
        if (Navigation.Current is { SupportsSearch: true } page) page.SearchText = text;
        if (text.Length == 0) { IsSearchOpen = false; return; }
        foreach (var item in NavItems.Where(n => Loc.T(n.TitleKey).Contains(text, StringComparison.CurrentCultureIgnoreCase)))
            SearchSuggestions.Add(item);
        IsSearchOpen = SearchSuggestions.Count > 0;
    }

    [RelayCommand]
    private void SubmitSearch()
    {
        if (SearchSuggestions.Count > 0 && Navigation.Current is not { SupportsSearch: true })
        {
            var target = SearchSuggestions[0];
            SearchText = "";
            Navigate(target);
        }
        IsSearchOpen = false;
    }

    [RelayCommand]
    private void PickSuggestion(NavItem? item)
    {
        if (item is null) return;
        SearchText = "";
        IsSearchOpen = false;
        Navigate(item);
    }

    private void OnNavigated(PageViewModel page)
    {
        foreach (var item in NavItems) item.IsSelected = item.Definition.PageType == page.GetType();
        // Carry the global search box into pages that filter; otherwise clear it.
        if (page.SupportsSearch) page.SearchText = SearchText;
        else if (SearchText.Length > 0 && !IsSearchOpen) SearchText = "";
    }

    private void OnServiceNotification(NotificationMessage n)
    {
        var body = n.Body;
        if (!string.IsNullOrEmpty(n.DatabaseName)) body = $"{n.ServerName} / {n.DatabaseName}\n{body}";
        S.Toasts.Show(n.Title, body, n.Severity);
    }
}
