using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Notifications.Senders;

/// <summary>
/// A Windows service runs in session 0 and cannot show toasts on a user's desktop. This sender therefore shows nothing
/// itself: it forwards the message to a callback that the service uses to push it to connected desktop apps over IPC,
/// which then raise the actual toast in the user session.
/// </summary>
public sealed class WindowsToastNotificationSender : INotificationSender
{
    private readonly Action<NotificationMessage> _forward;

    public WindowsToastNotificationSender(Action<NotificationMessage> forward)
        => _forward = forward ?? throw new ArgumentNullException(nameof(forward));

    /// <summary>DI-friendly constructor: forwards to <see cref="DesktopNotificationRelay.Publish"/>.</summary>
    public WindowsToastNotificationSender(DesktopNotificationRelay relay)
        : this((relay ?? throw new ArgumentNullException(nameof(relay))).Publish) { }

    public NotificationChannelKind Kind => NotificationChannelKind.WindowsToast;

    public Task SendAsync(NotificationChannel channel, NotificationMessage message, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _forward(message);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Singleton hub between the toast sender and the IPC layer. The service subscribes to <see cref="MessageReceived"/>
/// and broadcasts to connected desktop clients. With no subscriber, messages are dropped (no desktop app connected).
/// </summary>
public sealed class DesktopNotificationRelay
{
    public event Action<NotificationMessage>? MessageReceived;

    public void Publish(NotificationMessage message)
    {
        var handlers = MessageReceived;
        if (handlers is null) return;
        foreach (var h in handlers.GetInvocationList().Cast<Action<NotificationMessage>>())
        {
            try { h(message); }
            catch (Exception) { /* a broken subscriber must not break notification delivery */ }
        }
    }
}
