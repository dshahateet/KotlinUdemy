using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Storage.Cloud;

/// <summary>Authenticated request loop shared by the Google Drive and Graph clients: bearer token, 401 → refresh once, 429/5xx/network → backoff (Retry-After honored).</summary>
internal abstract class CloudApiClient
{
    protected CloudApiClient(IHttpClientFactory httpFactory, ICloudTokenProvider tokens, CloudTransferOptions options, ILogger? logger)
    {
        HttpFactory = httpFactory;
        Tokens = tokens;
        Options = options;
        Logger = logger ?? NullLogger.Instance;
    }

    protected IHttpClientFactory HttpFactory { get; }
    public ICloudTokenProvider Tokens { get; }
    public CloudTransferOptions Options { get; }
    protected ILogger Logger { get; }

    public HttpClient Http => HttpFactory.CreateClient(StorageHttpClientNames.Cloud);

    /// <summary>Hook for provider-specific transient errors (e.g. Google 403 rateLimitExceeded).</summary>
    protected virtual Task<bool> IsTransientAsync(HttpResponseMessage response, CancellationToken ct)
        => Task.FromResult(TransferRetry.IsTransientStatus(response.StatusCode));

    /// <summary>
    /// Sends an authenticated request built by <paramref name="factory"/> (called once per attempt). Returns the final response
    /// (possibly non-success, e.g. 404) — transient failures and a single 401 are handled here.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(CloudAccount account, Func<HttpRequestMessage> factory, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, TimeSpan? timeout = null)
    {
        var refreshedAfter401 = false;
        for (var attempt = 1; ; attempt++)
        {
            var token = await Tokens.GetAccessTokenAsync(account, ct).ConfigureAwait(false);
            using var request = factory();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            HttpResponseMessage response;
            try
            {
                response = await CloudHttp.SendAsync(Http, request, completion, timeout ?? Options.ApiTimeout, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < Options.Retry.MaxAttempts && TransferRetry.IsTransientException(ex, ct))
            {
                Logger.LogDebug("Transient network error (attempt {Attempt}): {Message}", attempt, ex.Message);
                await TransferRetry.DelayAsync(Options.Retry, attempt, null, ct).ConfigureAwait(false);
                continue;
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized && !refreshedAfter401)
            {
                response.Dispose();
                Tokens.Invalidate(account.Id);
                refreshedAfter401 = true;
                attempt--;
                continue;
            }

            if (attempt < Options.Retry.MaxAttempts && await IsTransientAsync(response, ct).ConfigureAwait(false))
            {
                var retryAfter = TransferRetry.GetRetryAfter(response);
                Logger.LogDebug("Transient HTTP {Status} (attempt {Attempt}).", (int)response.StatusCode, attempt);
                response.Dispose();
                await TransferRetry.DelayAsync(Options.Retry, attempt, retryAfter, ct).ConfigureAwait(false);
                continue;
            }

            return response;
        }
    }

    /// <summary>
    /// Streams a download into <paramref name="sink"/>, resuming with a Range request after transient failures.
    /// <paramref name="open"/> receives the start offset and must return a 200/206 response (it may follow redirects itself).
    /// </summary>
    public async Task<long> DownloadAsync(Func<long, CancellationToken, Task<HttpResponseMessage>> open, Stream sink, IProgress<long>? progress, CancellationToken ct)
    {
        long position = 0;
        var failures = 0;
        var buffer = new byte[1024 * 1024];
        while (true)
        {
            try
            {
                using var response = await open(position, ct).ConfigureAwait(false);
                if (TransferRetry.IsTransientStatus(response.StatusCode))
                    throw new TransientHttpException($"Download returned HTTP {(int)response.StatusCode}.", (int)response.StatusCode, TransferRetry.GetRetryAfter(response));
                await CloudHttp.EnsureSuccessAsync(response, "Download", ct).ConfigureAwait(false);
                if (position > 0 && response.StatusCode != HttpStatusCode.PartialContent)
                {
                    // Server ignored the Range header: restart from zero if the sink allows it.
                    if (!sink.CanSeek) throw new StorageProviderException("The server does not support resuming this download.");
                    sink.SetLength(0);
                    position = 0;
                }

                await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                int n;
                while ((n = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await sink.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    position += n;
                    progress?.Report(position);
                    failures = 0;
                }
                return position;
            }
            catch (Exception ex) when (++failures < Options.Retry.MaxAttempts && TransferRetry.IsTransientException(ex, ct))
            {
                Logger.LogDebug("Download interrupted at {Position} bytes: {Message}", position, ex.Message);
                await TransferRetry.DelayAsync(Options.Retry, failures, (ex as TransientHttpException)?.RetryAfter, ct).ConfigureAwait(false);
            }
        }
    }

    protected static HttpRequestMessage Json(HttpMethod method, string url, string json)
        => new(method, url) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
}
