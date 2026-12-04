namespace SkyNova.App.Services;

/// <summary>Bundle of the shell services every page view-model needs.</summary>
public sealed class AppServices(
    ServiceGateway gateway, NavigationService navigation, DialogService dialogs, ToastService toasts,
    LocalizationService localization, ThemeService theme, PreferencesService preferences, IServiceProvider provider)
{
    public ServiceGateway Gateway { get; } = gateway;
    public NavigationService Navigation { get; } = navigation;
    public DialogService Dialogs { get; } = dialogs;
    public ToastService Toasts { get; } = toasts;
    public LocalizationService Localization { get; } = localization;
    public ThemeService Theme { get; } = theme;
    public PreferencesService Preferences { get; } = preferences;
    public IServiceProvider Provider { get; } = provider;
}
