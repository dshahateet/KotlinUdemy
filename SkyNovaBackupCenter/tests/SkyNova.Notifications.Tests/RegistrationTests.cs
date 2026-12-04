using Microsoft.Extensions.DependencyInjection;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Notifications.Dispatching;

namespace SkyNova.Notifications.Tests;

public class RegistrationTests
{
    [Fact]
    public void Registers_all_senders_and_dispatcher()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISecretStore, FakeSecretStore>();
        services.AddSingleton<INotificationChannelRepository, FakeChannelRepository>();
        services.AddSkyNovaNotifications();
        using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var kinds = sp.GetServices<INotificationSender>().Select(s => s.Kind).OrderBy(k => k).ToArray();
        Assert.Equal(Enum.GetValues<NotificationChannelKind>().OrderBy(k => k).ToArray(), kinds);
        Assert.Same(sp.GetRequiredService<NotificationDispatcher>(), sp.GetRequiredService<INotificationDispatcher>());
    }
}
