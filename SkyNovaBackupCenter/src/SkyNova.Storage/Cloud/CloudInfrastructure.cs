using System.Net;
using System.Text.Json;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Storage.Cloud;

/// <summary>Names of the HttpClients registered by <c>AddSkyNovaStorage</c>.</summary>
public static class StorageHttpClientNames
{
    /// <summary>Client for Google/Microsoft APIs: no automatic redirects (308 means "resume incomplete" for Google; redirects are followed manually without credentials), no global timeout (per-request timeouts are applied).</summary>
    public const string Cloud = "SkyNova.Storage.Cloud";
}

/// <summary>Resolves the <see cref="CloudAccount"/> referenced by <see cref="StorageDestination.CloudAccountId"/>.</summary>
public interface ICloudAccountResolver
{
    Task<CloudAccount?> GetAsync(Guid accountId, CancellationToken ct);
}

/// <summary>Default resolver backed by <see cref="IDestinationRepository"/>.</summary>
public sealed class RepositoryCloudAccountResolver(IDestinationRepository repository) : ICloudAccountResolver
{
    public Task<CloudAccount?> GetAsync(Guid accountId, CancellationToken ct) => repository.GetCloudAccountAsync(accountId, ct);
}

/// <summary>Tunables for cloud transfers (defaults follow the providers' recommendations).</summary>
public sealed class CloudTransferOptions
{
    /// <summary>Google Drive resumable chunk size; must be a multiple of 256 KiB. Default 32 MiB.</summary>
    public int GoogleChunkSize { get; init; } = 32 * 1024 * 1024;
    /// <summary>OneDrive upload fragment size; must be a multiple of 320 KiB and at most 60 MiB. Default 60 MiB.</summary>
    public int OneDriveFragmentSize { get; init; } = 60 * 1024 * 1024;
    public RetryPolicy Retry { get; init; } = RetryPolicy.Default;
    /// <summary>Timeout of metadata API calls.</summary>
    public TimeSpan ApiTimeout { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>Timeout of one chunk/fragment PUT (large chunks on slow links need time).</summary>
    public TimeSpan ChunkTimeout { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>How many times an expired upload session may be recreated within one upload call.</summary>
    public int MaxSessionRestarts { get; init; } = 3;

    public static CloudTransferOptions Default { get; } = new();

    internal void Validate()
    {
        if (GoogleChunkSize <= 0 || GoogleChunkSize % (256 * 1024) != 0)
            throw new ArgumentException("GoogleChunkSize must be a positive multiple of 256 KiB.");
        if (OneDriveFragmentSize <= 0 || OneDriveFragmentSize % (320 * 1024) != 0 || OneDriveFragmentSize > 60 * 1024 * 1024)
            throw new ArgumentException("OneDriveFragmentSize must be a positive multiple of 320 KiB, at most 60 MiB.");
    }
}

internal static class CloudHttp
{
    /// <summary>Sends with a per-request timeout; a timeout surfaces as <see cref="TimeoutException"/> (retryable), caller cancellation as <see cref="OperationCanceledException"/>.</summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, HttpCompletionOption completion,
        TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            return await client.SendAsync(request, completion, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The request did not complete within {timeout.TotalSeconds:0} seconds.");
        }
    }

    public static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var s = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
    }

    /// <summary>Extracts a provider error code/message (Google: error.errors[0].reason / error.message; Graph: error.code / error.message; OAuth: error / error_description).</summary>
    public static async Task<(string? Code, string? Message)> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return (null, null);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);
            if (root.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String)
                    return (err.GetString(), root.TryGetProperty("error_description", out var d) ? Truncate(d.GetString()) : null);
                if (err.ValueKind == JsonValueKind.Object)
                {
                    string? code = null;
                    if (err.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0 &&
                        errors[0].TryGetProperty("reason", out var reason))
                        code = reason.GetString();
                    if (code is null && err.TryGetProperty("code", out var c))
                        code = c.ValueKind == JsonValueKind.String ? c.GetString() : c.ToString();
                    var msg = err.TryGetProperty("message", out var m) ? m.GetString() : null;
                    return (code, Truncate(msg));
                }
            }
        }
        catch (JsonException) { }
        catch (HttpRequestException) { }
        return (null, null);
    }

    /// <summary>Throws <see cref="StorageProviderException"/> for a non-success response.</summary>
    public static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var (code, message) = await ReadErrorAsync(response, ct).ConfigureAwait(false);
        throw new StorageProviderException(
            $"{operation} failed: HTTP {(int)response.StatusCode}{(code is null ? "" : $" ({code})")}{(message is null ? "" : $": {message}")}",
            (int)response.StatusCode, code);
    }

    public static bool IsSuccessOr(HttpResponseMessage r, HttpStatusCode code) => r.IsSuccessStatusCode || r.StatusCode == code;

    private static string? Truncate(string? s) => s is null ? null : s.Length <= 300 ? s : s[..300] + "…";

    /// <summary>Builds a file segment stream for one chunk with optional throttling and hashing.</summary>
    public static Stream OpenChunk(string localFile, long offset, long length, BandwidthThrottle? throttle, MultiHasher hasher)
    {
        var fs = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            fs.Position = offset;
            Stream s = new SubReadStream(fs, length);
            s = new HashingStream(s, hasher, offset);
            if (throttle is not null) s = new ThrottledStream(s, throttle);
            return s;
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }
}
