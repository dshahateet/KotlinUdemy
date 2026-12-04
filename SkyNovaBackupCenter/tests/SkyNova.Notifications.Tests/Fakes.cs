using System.Net;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Notifications.Tests;

internal sealed class FakeSecretStore : ISecretStore
{
    public Dictionary<string, string> Values { get; } = new();
    public Task SetAsync(string secretRef, string value, CancellationToken ct = default) { Values[secretRef] = value; return Task.CompletedTask; }
    public Task<string?> GetAsync(string secretRef, CancellationToken ct = default) => Task.FromResult(Values.TryGetValue(secretRef, out var v) ? v : null);
    public Task DeleteAsync(string secretRef, CancellationToken ct = default) { Values.Remove(secretRef); return Task.CompletedTask; }
    public Task<IReadOnlyList<string>> ListRefsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(Values.Keys.ToList());
}

internal sealed record CapturedRequest(HttpMethod Method, Uri Uri, string Body, Dictionary<string, string> Headers);

internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
    public List<CapturedRequest> Requests { get; } = new();

    public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage>? respond = null)
        => _respond = respond ?? (_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        Requests.Add(new CapturedRequest(request.Method, request.RequestUri!, body, headers));
        return _respond(request);
    }
}

internal sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

internal sealed class FakeChannelRepository : INotificationChannelRepository
{
    public List<NotificationChannel> Channels { get; } = new();
    public Task<IReadOnlyList<NotificationChannel>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<NotificationChannel>>(Channels.ToList());
    public Task UpsertAsync(NotificationChannel channel, CancellationToken ct = default) { Channels.Add(channel); return Task.CompletedTask; }
    public Task DeleteAsync(Guid id, CancellationToken ct = default) { Channels.RemoveAll(c => c.Id == id); return Task.CompletedTask; }
}

internal sealed class RecordingSender(NotificationChannelKind kind) : INotificationSender
{
    public NotificationChannelKind Kind { get; } = kind;
    public List<(Guid ChannelId, NotificationMessage Message)> Sent { get; } = new();
    public int Calls;
    /// <summary>Number of initial calls that throw.</summary>
    public int FailFirst { get; set; }
    public Func<Exception> Failure { get; set; } = () => new HttpRequestException("boom");

    public Task SendAsync(NotificationChannel channel, NotificationMessage message, CancellationToken ct)
    {
        var n = Interlocked.Increment(ref Calls);
        if (n <= FailFirst) throw Failure();
        lock (Sent) Sent.Add((channel.Id, message));
        return Task.CompletedTask;
    }
}

internal sealed class ManualClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset UtcNow { get; set; } = now;
}
