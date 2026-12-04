using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkyNova.Core.Abstractions;
using SkyNova.Notifications.Dispatching;
using SkyNova.Notifications.Senders;

namespace SkyNova.Notifications;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers all notification senders, <see cref="DesktopNotificationRelay"/>, the named HttpClient and
    /// <see cref="NotificationDispatcher"/> (also as <see cref="INotificationDispatcher"/>).
    /// Requires <see cref="ISecretStore"/> and <see cref="INotificationChannelRepository"/> to be registered by the host.
    /// </summary>
    public static IServiceCollection AddSkyNovaNotifications(this IServiceCollection services, Action<NotificationDispatcherOptions>? configure = null)
    {
        var options = new NotificationDispatcherOptions();
        configure?.Invoke(options);

        services.AddHttpClient(NotificationText.HttpClientName, c =>
        {
            // Per-request timeouts are enforced by the senders; this is only an outer guard.
            c.Timeout = TimeSpan.FromSeconds(100);
        });
        services.TryAddSingleton<IClock, SystemClock>();
        services.TryAddSingleton(options);
        services.TryAddSingleton<DesktopNotificationRelay>();

        services.AddSingleton<INotificationSender, EmailNotificationSender>();
        services.AddSingleton<INotificationSender, TelegramNotificationSender>();
        services.AddSingleton<INotificationSender, TeamsNotificationSender>();
        services.AddSingleton<INotificationSender, WebhookNotificationSender>();
        services.AddSingleton<INotificationSender>(sp => new WindowsToastNotificationSender(sp.GetRequiredService<DesktopNotificationRelay>()));

        services.TryAddSingleton<NotificationDispatcher>();
        services.TryAddSingleton<INotificationDispatcher>(sp => sp.GetRequiredService<NotificationDispatcher>());
        return services;
    }
}
