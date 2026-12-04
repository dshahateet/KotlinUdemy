using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Notifications.Dispatching;

public sealed class NotificationDispatcherOptions
{
    /// <summary>Total attempts per channel (first try included). Default 3.</summary>
    public int MaxAttempts { get; set; } = 3;
    /// <summary>Base delay for exponential backoff (delay = base * 2^(attempt-1) + jitter). Default 2 s.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>Identical messages (event+server+database+title) to the same channel inside this window are suppressed. Default 10 min.</summary>
    public TimeSpan ThrottleWindow { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>Size of the in-memory history ring buffer. Default 500.</summary>
    public int HistoryCapacity { get; set; } = 500;
}

public enum DeliveryStatus { Sent, Failed, Throttled, NoSender }

public sealed record ChannelDelivery(Guid ChannelId, string ChannelName, NotificationChannelKind Kind, DeliveryStatus Status,
    int Attempts, string? Error);

/// <summary>A published message and what happened to it on each channel.</summary>
public sealed record NotificationLogEntry(NotificationMessage Message, DateTimeOffset PublishedUtc, IReadOnlyList<ChannelDelivery> Deliveries);

/// <summary>
/// Routes messages to enabled, subscribed channels in parallel, with per-channel retry/backoff, throttling of identical
/// messages, and an in-memory history. Never throws because a channel failed; failures are logged without secrets.
/// </summary>
public sealed class NotificationDispatcher : INotificationDispatcher
{
    private readonly INotificationChannelRepository _channels;
    private readonly IReadOnlyDictionary<NotificationChannelKind, INotificationSender> _senders;
    private readonly ILogger<NotificationDispatcher> _logger;
    private readonly IClock _clock;
    private readonly NotificationDispatcherOptions _options;

    private readonly Dictionary<string, DateTimeOffset> _lastSent = new(StringComparer.Ordinal);
    private readonly object _throttleLock = new();
    private readonly object _historyLock = new();
    private readonly NotificationLogEntry?[] _history;
    private int _historyNext;
    private int _historyCount;

    public NotificationDispatcher(INotificationChannelRepository channels, IEnumerable<INotificationSender> senders,
        ILogger<NotificationDispatcher>? logger = null, IClock? clock = null, NotificationDispatcherOptions? options = null)
    {
        _channels = channels;
        // Last registration wins per kind, so hosts can override a sender.
        var map = new Dictionary<NotificationChannelKind, INotificationSender>();
        foreach (var s in senders) map[s.Kind] = s;
        _senders = map;
        _logger = logger ?? NullLogger<NotificationDispatcher>.Instance;
        _clock = clock ?? new SystemClock();
        _options = options ?? new NotificationDispatcherOptions();
        _history = new NotificationLogEntry?[Math.Max(1, _options.HistoryCapacity)];
    }

    /// <summary>Raised after every publish (for UI live feeds). Handler exceptions are swallowed.</summary>
    public event Action<NotificationLogEntry>? Published;

    /// <summary>Whether <paramref name="channel"/> should receive <paramref name="ev"/>. Empty subscription = all failure/warning events.</summary>
    public static bool IsSubscribed(NotificationChannel channel, NotificationEvent ev)
        => channel.Events is { Count: > 0 } events ? events.Contains(ev) : NotificationText.IsFailureOrWarning(ev);

    public static string ThrottleKey(NotificationMessage m)
        => string.Join('\u001F', m.Event.ToString(), (m.ServerName ?? "").ToUpperInvariant(),
            (m.DatabaseName ?? "").ToUpperInvariant(), m.Title.Trim());

    public async Task PublishAsync(NotificationMessage message, IReadOnlyCollection<Guid>? channelIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        var now = _clock.UtcNow;
        if (message.WhenUtc is null) message = message with { WhenUtc = now };

        IReadOnlyList<NotificationChannel> all;
        try
        {
            all = await _channels.GetAllAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError("Could not load notification channels ({ErrorType}: {Error}); message '{Title}' was not delivered.",
                ex.GetType().Name, ex.Message, message.Title);
            Record(new NotificationLogEntry(message, now, []));
            return;
        }

        var explicitTargets = channelIds is { Count: > 0 };
        var targets = all.Where(c => c.Enabled)
            .Where(c => explicitTargets ? channelIds!.Contains(c.Id) : IsSubscribed(c, message.Event))
            .ToList();

        var key = ThrottleKey(message);
        var tasks = new List<Task<ChannelDelivery>>(targets.Count);
        var results = new List<ChannelDelivery>();
        foreach (var channel in targets)
        {
            var channelKey = channel.Id.ToString("N") + '\u001F' + key;
            if (!TryEnterThrottle(channelKey, now))
            {
                _logger.LogInformation("Suppressed duplicate notification '{Title}' to channel {Channel} (throttle window {Window}).",
                    message.Title, channel.Name, _options.ThrottleWindow);
                results.Add(new ChannelDelivery(channel.Id, channel.Name, channel.Kind, DeliveryStatus.Throttled, 0, null));
                continue;
            }
            tasks.Add(DeliverAndReleaseOnFailureAsync(channel, message, channelKey, ct));
        }

        if (tasks.Count > 0)
            results.AddRange(await Task.WhenAll(tasks).ConfigureAwait(false));

        var entry = new NotificationLogEntry(message, now, results);
        Record(entry);
        try { Published?.Invoke(entry); } catch (Exception) { /* UI feed must not break delivery */ }
        ct.ThrowIfCancellationRequested();
    }

    private async Task<ChannelDelivery> DeliverAndReleaseOnFailureAsync(NotificationChannel channel, NotificationMessage message, string channelKey, CancellationToken ct)
    {
        var result = await DeliverAsync(channel, message, ct).ConfigureAwait(false);
        // An undelivered message must not block the next identical one.
        if (result.Status != DeliveryStatus.Sent)
            lock (_throttleLock) _lastSent.Remove(channelKey);
        return result;
    }

    private bool TryEnterThrottle(string key, DateTimeOffset now)
    {
        lock (_throttleLock)
        {
            if (_lastSent.Count >= 1024)
                foreach (var k in _lastSent.Where(kv => now - kv.Value >= _options.ThrottleWindow).Select(kv => kv.Key).ToList())
                    _lastSent.Remove(k);
            if (_lastSent.TryGetValue(key, out var last) && now - last < _options.ThrottleWindow && now >= last)
                return false;
            _lastSent[key] = now;
            return true;
        }
    }

    private async Task<ChannelDelivery> DeliverAsync(NotificationChannel channel, NotificationMessage message, CancellationToken ct)
    {
        if (!_senders.TryGetValue(channel.Kind, out var sender))
        {
            _logger.LogWarning("No sender is registered for channel kind {Kind} (channel {Channel}).", channel.Kind, channel.Name);
            return new ChannelDelivery(channel.Id, channel.Name, channel.Kind, DeliveryStatus.NoSender, 0, "No sender registered.");
        }

        var max = Math.Max(1, _options.MaxAttempts);
        string? lastError = null;
        for (var attempt = 1; attempt <= max; attempt++)
        {
            try
            {
                await sender.SendAsync(channel, message, ct).ConfigureAwait(false);
                if (attempt > 1)
                    _logger.LogInformation("Notification to channel {Channel} succeeded on attempt {Attempt}.", channel.Name, attempt);
                return new ChannelDelivery(channel.Id, channel.Name, channel.Kind, DeliveryStatus.Sent, attempt, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new ChannelDelivery(channel.Id, channel.Name, channel.Kind, DeliveryStatus.Failed, attempt, "Cancelled.");
            }
            catch (Exception ex)
            {
                // Only the message is logged (never the exception object: inner exceptions from HTTP stacks may contain URLs with tokens).
                lastError = ex.Message;
                var transient = ex is not NotificationDeliveryException nde || nde.IsTransient;
                var willRetry = transient && attempt < max;
                _logger.LogWarning("Notification to channel {Channel} ({Kind}) failed on attempt {Attempt}/{Max}: {ErrorType}: {Error}{Retry}",
                    channel.Name, channel.Kind, attempt, max, ex.GetType().Name, ex.Message, willRetry ? " - will retry" : "");
                if (!willRetry)
                {
                    _logger.LogError("Notification '{Title}' could not be delivered to channel {Channel} ({Kind}): {Error}",
                        message.Title, channel.Name, channel.Kind, ex.Message);
                    return new ChannelDelivery(channel.Id, channel.Name, channel.Kind, DeliveryStatus.Failed, attempt, ex.Message);
                }
                try
                {
                    await Task.Delay(Backoff(attempt), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return new ChannelDelivery(channel.Id, channel.Name, channel.Kind, DeliveryStatus.Failed, attempt, "Cancelled.");
                }
            }
        }
        return new ChannelDelivery(channel.Id, channel.Name, channel.Kind, DeliveryStatus.Failed, max, lastError);
    }

    private TimeSpan Backoff(int attempt)
    {
        var baseMs = _options.RetryBaseDelay.TotalMilliseconds;
        if (baseMs <= 0) return TimeSpan.Zero;
        var exp = baseMs * Math.Pow(2, attempt - 1);
        var jitter = Random.Shared.NextDouble() * baseMs * 0.25;
        return TimeSpan.FromMilliseconds(Math.Min(exp + jitter, 60_000));
    }

    private void Record(NotificationLogEntry entry)
    {
        lock (_historyLock)
        {
            _history[_historyNext] = entry;
            _historyNext = (_historyNext + 1) % _history.Length;
            if (_historyCount < _history.Length) _historyCount++;
        }
    }

    /// <summary>Most recent published messages, newest first (at most <see cref="NotificationDispatcherOptions.HistoryCapacity"/>).</summary>
    public IReadOnlyList<NotificationLogEntry> GetRecent(int take)
    {
        lock (_historyLock)
        {
            var n = Math.Clamp(take, 0, _historyCount);
            var list = new List<NotificationLogEntry>(n);
            for (var i = 1; i <= n; i++)
            {
                var idx = (_historyNext - i + _history.Length) % _history.Length;
                list.Add(_history[idx]!);
            }
            return list;
        }
    }
}
