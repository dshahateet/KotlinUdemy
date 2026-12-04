using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Notifications.Senders;

/// <summary>Common HTTP plumbing: named client, per-request timeout, sanitized errors.</summary>
public abstract class HttpSenderBase : INotificationSender
{
    private readonly IHttpClientFactory _httpFactory;
    protected readonly ISecretStore Secrets;
    protected readonly ILogger Logger;
    protected readonly IClock? Clock;

    protected HttpSenderBase(IHttpClientFactory httpFactory, ISecretStore secrets, ILogger logger, IClock? clock)
    {
        _httpFactory = httpFactory;
        Secrets = secrets;
        Logger = logger;
        Clock = clock;
    }

    public abstract NotificationChannelKind Kind { get; }
    public abstract Task SendAsync(NotificationChannel channel, NotificationMessage message, CancellationToken ct);

    /// <summary>Per-request timeout (default 30 s).</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    protected async Task<string> SendJsonAsync(string service, HttpMethod method, Uri uri, string json,
        IReadOnlyDictionary<string, string>? headers, CancellationToken ct, params string?[] secretsToRedact)
    {
        var client = _httpFactory.CreateClient(NotificationText.HttpClientName);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RequestTimeout);
        using var request = new HttpRequestMessage(method, uri)
        {
            Content = new StringContent(json, new UTF8Encoding(false), "application/json"),
        };
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("SkyNovaBackupCenter", "1.0"));
        if (headers is not null)
            foreach (var (k, v) in headers) request.Headers.TryAddWithoutValidation(k, v);

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw NotificationText.TransportFailure(service, ex, ct, secretsToRedact);
        }

        using (response)
        {
            string body;
            try { body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false); }
            catch (Exception) when (!ct.IsCancellationRequested) { body = ""; }
            if (!response.IsSuccessStatusCode)
                throw NotificationText.HttpFailure(service, response.StatusCode, NotificationText.Redact(ExtractError(body) ?? "", secretsToRedact));
            return body;
        }
    }

    /// <summary>Extracts a human readable error from a response body (override for service specific JSON).</summary>
    protected virtual string? ExtractError(string body) => string.IsNullOrWhiteSpace(body) ? null : body;
}
