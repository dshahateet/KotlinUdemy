using SkyNova.Core.Model;
using SkyNova.Core.Abstractions;
using SkyNova.Notifications.Dispatching;
using SkyNova.Notifications.Summaries;

namespace SkyNova.Notifications.Tests;

public class DispatcherTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 8, 0, 0, TimeSpan.Zero);
    private static readonly NotificationDispatcherOptions Fast = new() { RetryBaseDelay = TimeSpan.Zero };

    private static NotificationMessage Msg(NotificationEvent ev = NotificationEvent.BackupFailed, string title = "Backup failed", string db = "SalesDb")
        => new(ev, Severity.Error, title, "Disk full", "SQL01", db);

    private static (NotificationDispatcher D, FakeChannelRepository Repo, RecordingSender Sender, ManualClock Clock) Create(NotificationDispatcherOptions? o = null)
    {
        var repo = new FakeChannelRepository();
        var sender = new RecordingSender(NotificationChannelKind.Webhook);
        var clock = new ManualClock(T0);
        return (new NotificationDispatcher(repo, [sender], null, clock, o ?? Fast), repo, sender, clock);
    }

    private static NotificationChannel Ch(params NotificationEvent[] events) => new() { Name = "c", Kind = NotificationChannelKind.Webhook, Events = events.ToList() };

    [Fact]
    public async Task Filters_by_enabled_and_subscribed_events()
    {
        var (d, repo, sender, _) = Create();
        var all = Ch();                                         // empty = all failure/warning
        var onlySuccess = Ch(NotificationEvent.BackupSucceeded);
        var disabled = Ch(); disabled.Enabled = false;
        repo.Channels.AddRange([all, onlySuccess, disabled]);
        var ct = TestContext.Current.CancellationToken;

        await d.PublishAsync(Msg(), null, ct);
        Assert.Equal([all.Id], sender.Sent.Select(s => s.ChannelId));

        sender.Sent.Clear();
        await d.PublishAsync(Msg(NotificationEvent.BackupSucceeded, "ok"), null, ct);
        Assert.Equal([onlySuccess.Id], sender.Sent.Select(s => s.ChannelId));

        sender.Sent.Clear();
        await d.PublishAsync(Msg(NotificationEvent.DailySummary, "summary"), null, ct);
        Assert.Empty(sender.Sent);   // summaries are opt-in
    }

    [Fact]
    public async Task Channel_restriction_sends_only_to_listed_channels()
    {
        var (d, repo, sender, _) = Create();
        var a = Ch(); var b = Ch(); var c = Ch(NotificationEvent.BackupSucceeded);
        repo.Channels.AddRange([a, b, c]);

        await d.PublishAsync(Msg(), [b.Id, c.Id], TestContext.Current.CancellationToken);

        Assert.Equal(new[] { b.Id, c.Id }.OrderBy(x => x), sender.Sent.Select(s => s.ChannelId).OrderBy(x => x));
    }

    [Fact]
    public async Task Identical_messages_are_throttled_for_ten_minutes()
    {
        var (d, repo, sender, clock) = Create();
        repo.Channels.Add(Ch());
        var ct = TestContext.Current.CancellationToken;

        await d.PublishAsync(Msg(), null, ct);
        clock.UtcNow = T0.AddMinutes(5);
        await d.PublishAsync(Msg(), null, ct);                  // duplicate -> suppressed
        await d.PublishAsync(Msg(db: "OtherDb"), null, ct);     // different key -> sent
        Assert.Equal(2, sender.Sent.Count);

        clock.UtcNow = T0.AddMinutes(10).AddSeconds(1);
        await d.PublishAsync(Msg(), null, ct);                  // window elapsed -> sent
        Assert.Equal(3, sender.Sent.Count);

        var recent = d.GetRecent(10);
        Assert.Equal(4, recent.Count);
        Assert.Equal(DeliveryStatus.Throttled, recent[2].Deliveries.Single().Status);
    }

    [Fact]
    public async Task Retries_transient_failures_up_to_three_attempts()
    {
        var (d, repo, sender, _) = Create();
        repo.Channels.Add(Ch());
        sender.FailFirst = 2;

        await d.PublishAsync(Msg(), null, TestContext.Current.CancellationToken);

        Assert.Equal(3, sender.Calls);
        Assert.Single(sender.Sent);
        var delivery = d.GetRecent(1)[0].Deliveries.Single();
        Assert.Equal(DeliveryStatus.Sent, delivery.Status);
        Assert.Equal(3, delivery.Attempts);
    }

    [Fact]
    public async Task Gives_up_after_three_attempts_and_does_not_throw_or_throttle_next()
    {
        var (d, repo, sender, _) = Create();
        repo.Channels.Add(Ch());
        sender.FailFirst = 3;
        var ct = TestContext.Current.CancellationToken;

        await d.PublishAsync(Msg(), null, ct);
        Assert.Equal(3, sender.Calls);
        var delivery = d.GetRecent(1)[0].Deliveries.Single();
        Assert.Equal(DeliveryStatus.Failed, delivery.Status);
        Assert.Equal("boom", delivery.Error);

        await d.PublishAsync(Msg(), null, ct);                  // failed delivery must not suppress the retry
        Assert.Single(sender.Sent);
    }

    [Fact]
    public async Task Configuration_errors_are_not_retried()
    {
        var (d, repo, sender, _) = Create();
        repo.Channels.Add(Ch());
        sender.FailFirst = 10;
        sender.Failure = () => new NotificationConfigurationException("missing url");

        await d.PublishAsync(Msg(), null, TestContext.Current.CancellationToken);
        Assert.Equal(1, sender.Calls);
    }

    [Fact]
    public async Task Sends_to_channels_in_parallel()
    {
        var repo = new FakeChannelRepository();
        var gate = new BlockingSender();
        var d = new NotificationDispatcher(repo, [gate], options: Fast);
        repo.Channels.AddRange([Ch(), Ch(), Ch()]);
        await d.PublishAsync(Msg(), null, TestContext.Current.CancellationToken);
        Assert.Equal(3, gate.MaxConcurrent);
    }

    [Fact]
    public async Task Ring_buffer_keeps_last_N_newest_first()
    {
        var (d, repo, _, _) = Create(new NotificationDispatcherOptions { HistoryCapacity = 5, RetryBaseDelay = TimeSpan.Zero });
        for (var i = 0; i < 8; i++)
            await d.PublishAsync(Msg(title: "m" + i), null, TestContext.Current.CancellationToken);
        var recent = d.GetRecent(100);
        Assert.Equal(["m7", "m6", "m5", "m4", "m3"], recent.Select(r => r.Message.Title));
        Assert.Equal(2, d.GetRecent(2).Count);
    }

    [Fact]
    public void Summary_composer_includes_counts_and_failure_reasons()
    {
        var input = new SummaryInput
        {
            PeriodStartUtc = T0.AddDays(-1), PeriodEndUtc = T0,
            Succeeded = 18, Failed = 1, Partial = 1, SavedBytes = 5L * 1024 * 1024 * 1024,
            DatabasesAtRisk = ["SQL02/Payroll"],
            Failures = [new SummaryFailure("SQL01", "SalesDb", "Operating system error 112 (not enough space)", T0.AddHours(-3))],
        };
        var m = SummaryComposer.ComposeDaily(input);
        Assert.Equal(NotificationEvent.DailySummary, m.Event);
        Assert.Equal(Severity.Error, m.Severity);
        Assert.Contains("Daily backup summary 2026-12-03", m.Title);
        Assert.Contains("Succeeded: 18", m.Body);
        Assert.Contains("Failed: 1", m.Body);
        Assert.Contains("Partial success: 1", m.Body);
        Assert.Contains("90.0%", m.Body);
        Assert.Contains("5 GB", m.Body);
        Assert.Contains("SQL02/Payroll", m.Body);
        Assert.Contains("SQL01 / SalesDb: Operating system error 112 (not enough space)", m.Body);

        var ok = SummaryComposer.ComposeWeekly(input with { Failed = 0, Partial = 0, DatabasesAtRisk = [], Failures = [] });
        Assert.Equal(Severity.Success, ok.Severity);
        Assert.Equal(NotificationEvent.WeeklySummary, ok.Event);
        Assert.Contains("Databases at risk: none", ok.Body);
    }

    private sealed class BlockingSender : INotificationSender
    {
        private int _current;
        public int MaxConcurrent;
        private readonly TaskCompletionSource _allIn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public NotificationChannelKind Kind => NotificationChannelKind.Webhook;
        public async Task SendAsync(NotificationChannel channel, NotificationMessage message, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref _current);
            lock (this) MaxConcurrent = Math.Max(MaxConcurrent, now);
            if (now == 3) _allIn.TrySetResult();
            await _allIn.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Interlocked.Decrement(ref _current);
        }
    }
}
