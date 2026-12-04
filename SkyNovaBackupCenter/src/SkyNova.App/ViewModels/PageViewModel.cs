using System.ComponentModel;
using SkyNova.App.ViewModels.Pages;

namespace SkyNova.App.ViewModels;

/// <summary>
/// Base for every page: loading / empty / error / disconnected states, refresh, search and safe command execution.
/// Pages are singletons so they keep their state across navigation.
/// </summary>
public abstract partial class PageViewModel : ObservableObject
{
    protected PageViewModel(AppServices services)
    {
        S = services;
        S.Gateway.PropertyChanged += OnGatewayPropertyChanged;
        S.Gateway.Connected += () => { if (IsActive) _ = RefreshAsync(); };
    }

    protected AppServices S { get; }
    public ServiceGateway Gateway => S.Gateway;
    protected IBackupCenterApi Api => S.Gateway.Api;

    /// <summary>Resource key of the page title.</summary>
    public abstract string TitleKey { get; }
    public virtual string Glyph => IconGlyph.Home;
    public virtual bool RequiresConnection => true;
    public virtual bool SupportsSearch => false;
    /// <summary>Command bound to Ctrl+N (null when the page has nothing to create).</summary>
    public virtual IRelayCommand? NewItemCommand => null;
    /// <summary>Pages whose data changes frequently reload every time they are shown.</summary>
    protected virtual bool ReloadOnNavigate => true;

    public bool IsActive { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsInitialLoading))] private bool _isLoading;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsInitialLoading))] private bool _hasLoaded;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))] private string? _errorMessage;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _searchText = "";

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);
    public bool IsInitialLoading => IsLoading && !HasLoaded;
    public bool ShowDisconnected => RequiresConnection && !Gateway.IsConnected;

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    protected virtual void ApplyFilter() { }

    public virtual void OnNavigatedTo()
    {
        IsActive = true;
        if (!HasLoaded || ReloadOnNavigate) _ = RefreshAsync();
    }

    public virtual void OnNavigatedFrom() => IsActive = false;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (RequiresConnection && !Gateway.IsConnected) return;
        if (IsLoading) return;
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            await LoadAsync();
            HasLoaded = true;
        }
        catch (Exception ex)
        {
            ex = ErrorText.Unwrap(ex);
            UiLog.Error($"{GetType().Name}: load failed", ex);
            ErrorMessage = ErrorText.From(ex);
        }
        finally
        {
            IsLoading = false;
        }
    }

    protected abstract Task LoadAsync();

    [RelayCommand]
    private async Task RetryConnectAsync()
    {
        if (await Gateway.ConnectAsync()) await RefreshAsync();
        else S.Toasts.Warning(Loc.T("Service.NotConnectedTitle"), Gateway.LastConnectionError);
    }

    [RelayCommand]
    private void OpenServiceManagement() => S.Navigation.NavigateTo<ServiceManagementViewModel>();

    /// <summary>Runs an action, shows the real error in a dialog on failure and an optional success toast.</summary>
    protected async Task<bool> RunAsync(Func<Task> action, string? successKey = null, string? errorContextKey = null)
    {
        IsBusy = true;
        try
        {
            await action();
            if (successKey is not null) S.Toasts.Success(Loc.T(successKey));
            return true;
        }
        catch (Exception ex)
        {
            await S.Dialogs.ErrorAsync(ex, errorContextKey is null ? null : Loc.T(errorContextKey));
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    protected Task<bool> ConfirmAsync(string titleKey, string message, bool danger = false, string? typed = null, string? confirmKey = null)
        => S.Dialogs.ConfirmAsync(Loc.T(titleKey), message, confirmKey is null ? null : Loc.T(confirmKey), danger, typed);

    private void OnGatewayPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ServiceGateway.IsConnected)) OnPropertyChanged(nameof(ShowDisconnected));
    }
}
