using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Storage.Cloud.OneDrive;

/// <summary>
/// OneDrive (personal and business) destination (<see cref="DestinationKind.OneDrive"/>) using Microsoft Graph v1.0.
/// Uploads use upload sessions with <c>conflictBehavior = fail</c> (never overwrite) and fragments of
/// <see cref="CloudTransferOptions.OneDriveFragmentSize"/>. The pre-authenticated uploadUrl is persisted through
/// <c>saveResumeState</c> and is called WITHOUT the Authorization header, as Graph requires. QuickXorHash is computed locally
/// while uploading and compared with the hash OneDrive reports.
/// </summary>
public sealed class OneDriveStorageProvider : CloudStorageProviderBase, IStorageProvider
{
    private const string ResumeKind = "onedrive";
    private readonly GraphDriveApi _api;

    public OneDriveStorageProvider(IHttpClientFactory httpFactory, MicrosoftTokenProvider tokens, ICloudAccountResolver accounts,
        CloudTransferOptions? options = null, ILogger<OneDriveStorageProvider>? logger = null)
        : this(httpFactory, (ICloudTokenProvider)tokens, accounts, options, logger)
    {
    }

    internal OneDriveStorageProvider(IHttpClientFactory httpFactory, ICloudTokenProvider tokens, ICloudAccountResolver accounts,
        CloudTransferOptions? options, ILogger? logger)
        : base(accounts, options, logger)
    {
        _api = new GraphDriveApi(httpFactory, tokens, Options, Logger);
    }

    public override DestinationKind Kind => DestinationKind.OneDrive;

    internal GraphDriveApi Api => _api;

    private static string RootId(StorageDestination d) => string.IsNullOrWhiteSpace(d.RemoteFolderId) ? "root" : d.RemoteFolderId;

    // ------------------------------------------------------------------ test / space

    public async Task<ProviderCheckResult> TestAsync(StorageDestination destination, CancellationToken ct)
    {
        var details = new List<string>();
        try
        {
            var account = await GetAccountAsync(destination, ct).ConfigureAwait(false);
            await _api.Tokens.GetAccessTokenAsync(account, ct).ConfigureAwait(false);
            details.Add("OAuth token refresh succeeded.");
            var upn = await _api.GetUserPrincipalNameAsync(account, ct).ConfigureAwait(false);
            details.Add($"Connected as {upn ?? account.AccountEmail ?? account.DisplayName}.");
            var space = await _api.GetQuotaAsync(account, ct).ConfigureAwait(false);
            if (space.FreeBytes is { } free) details.Add($"Free quota: {FormatBytes(free)}.");

            var rootId = RootId(destination);
            var folder = await _api.GetItemAsync(account, rootId, ct).ConfigureAwait(false);
            if (folder is null || !folder.IsFolder)
                return new ProviderCheckResult { Success = false, Summary = "The configured OneDrive folder was not found.", Details = details, Space = space };
            details.Add($"Folder '{folder.Name}' is accessible.");

            var probeName = $".skynova-probe-{Guid.NewGuid():N}.tmp";
            using (var r = await _api.SendAsync(account, () => new HttpRequestMessage(HttpMethod.Put,
                       $"{GraphDriveApi.ItemUrl(rootId)}:/{probeName}:/content?@microsoft.graph.conflictBehavior=fail")
                   { Content = new ByteArrayContent("SkyNova probe"u8.ToArray()) }, ct).ConfigureAwait(false))
            {
                await CloudHttp.EnsureSuccessAsync(r, "Uploading a probe file to OneDrive", ct).ConfigureAwait(false);
                using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
                details.Add("Probe file uploaded.");
                await _api.DeleteAsync(account, doc.RootElement.GetProperty("id").GetString()!, ct).ConfigureAwait(false);
                details.Add("Probe file deleted.");
            }

            var summary = "OneDrive destination is reachable and writable.";
            if (space.FreeBytes is { } f && destination.MinimumFreeBytes > 0 && f < destination.MinimumFreeBytes)
                summary += $" Warning: free quota ({FormatBytes(f)}) is below the configured minimum.";
            return new ProviderCheckResult { Success = true, Summary = summary, Details = details, Space = space };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ProviderCheckResult { Success = false, Summary = ex.Message, Details = details };
        }
    }

    public async Task<StorageSpaceInfo> GetSpaceAsync(StorageDestination destination, CancellationToken ct)
    {
        var account = await GetAccountAsync(destination, ct).ConfigureAwait(false);
        return await _api.GetQuotaAsync(account, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ upload

    public async Task<UploadResult> UploadAsync(StorageDestination destination, string localFile, string relativeFolder, string fileName,
        string? resumeState, Func<string?, Task> saveResumeState, IProgress<long>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(saveResumeState);
        var segments = RemotePath.SplitRelativeFolder(relativeFolder);
        RemotePath.ValidateFileName(fileName);
        var source = new FileInfo(localFile);
        if (!source.Exists) throw new FileNotFoundException("The local file to upload does not exist.", localFile);
        var account = await GetAccountAsync(destination, ct).ConfigureAwait(false);
        var relPath = RemotePath.Join(segments, fileName);
        var total = source.Length;
        if (total == 0) throw new ArgumentException("OneDrive upload sessions cannot upload empty files.");
        var throttle = BandwidthThrottle.FromKBps(destination.MaxBandwidthKBps);

        using var hasher = new MultiHasher(HashKinds.QuickXor | HashKinds.Sha256);
        string? uploadUrl = null;
        string? folderId = null;
        long offset = 0;
        DriveItem? completed = null;

        var state = ResumeState.TryParse(resumeState);
        if (state is { SessionUrl: { } savedUrl } && state.Matches(ResumeKind, relPath, source))
        {
            var status = await QueryStatusAsync(account, savedUrl, state.FolderId, fileName, total, ct).ConfigureAwait(false);
            if (status.Item is not null) completed = status.Item;
            else if (!status.Expired)
            {
                uploadUrl = savedUrl;
                offset = status.Offset;
                folderId = state.FolderId;
                Logger.LogInformation("Resuming OneDrive upload of {File} at {Offset} bytes.", relPath, offset);
            }
        }

        var restarts = 0;
        while (completed is null)
        {
            if (uploadUrl is null)
            {
                folderId = await _api.EnsureFolderPathAsync(account, RootId(destination), segments, ct).ConfigureAwait(false);
                uploadUrl = await CreateSessionAsync(account, folderId, fileName, relPath, ct).ConfigureAwait(false);
                offset = 0;
                var newState = ResumeState.For(ResumeKind, relPath, source);
                newState.SessionUrl = uploadUrl;
                newState.FolderId = folderId;
                await saveResumeState(newState.Serialize()).ConfigureAwait(false);
            }

            var outcome = await UploadFragmentsAsync(account, uploadUrl, folderId, localFile, fileName, relPath, offset, total, hasher, throttle, progress, ct).ConfigureAwait(false);
            if (outcome.Item is not null) completed = outcome.Item;
            else
            {
                if (++restarts > Options.MaxSessionRestarts)
                    throw new StorageProviderException("The OneDrive upload session expired repeatedly; the upload will be retried later.");
                Logger.LogWarning("OneDrive upload session for {File} expired; starting a new session.", relPath);
                uploadUrl = null;
                await saveResumeState(null).ConfigureAwait(false);
            }
        }

        await hasher.CatchUpAsync(localFile, total, ct).ConfigureAwait(false);
        var hashes = hasher.GetResults();

        // Hashes can be computed asynchronously by OneDrive; read the item once more if they are missing.
        if (completed.QuickXorHash is null && completed.Sha256Hash is null)
            completed = await _api.GetItemAsync(account, completed.Id, ct).ConfigureAwait(false) ?? completed;

        string? mismatch = null;
        if (completed.Size is { } size && size != total) mismatch = $"size {size} instead of {total}";
        else if (completed.Sha256Hash is not null && !HashEquals(completed.Sha256Hash, hashes.Sha256Hex)) mismatch = "SHA-256 differs";
        else if (completed.QuickXorHash is not null && !HashEquals(completed.QuickXorHash, hashes.QuickXorBase64)) mismatch = "QuickXorHash differs";
        await saveResumeState(null).ConfigureAwait(false);
        if (mismatch is not null)
        {
            Logger.LogError("OneDrive copy of {File} is corrupt ({Mismatch}); deleting it.", relPath, mismatch);
            try { await _api.DeleteAsync(account, completed.Id, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Logger.LogWarning("Could not delete the corrupt copy: {Message}", ex.Message); }
            throw new StorageIntegrityException($"The OneDrive copy of '{relPath}' does not match the local file ({mismatch}).");
        }

        RememberHashes(completed.Id, hashes);
        progress?.Report(total);
        return new UploadResult
        {
            Remote = new RemoteRef(relPath, completed.Id),
            Size = total,
            ProviderChecksum = hashes.QuickXorBase64,
            ProviderChecksumAlgorithm = "quickXorHash",
        };
    }

    private async Task<string> CreateSessionAsync(CloudAccount account, string folderId, string fileName, string relPath, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["item"] = new JsonObject { ["@microsoft.graph.conflictBehavior"] = "fail" },
        }.ToJsonString();
        using var r = await _api.SendAsync(account, () => new HttpRequestMessage(HttpMethod.Post,
            $"{GraphDriveApi.ItemUrl(folderId)}:/{Uri.EscapeDataString(fileName)}:/createUploadSession")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        }, ct).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.Conflict)
            throw new DestinationFileExistsException($"OneDrive already contains '{relPath}'. Existing backups are never overwritten.");
        await CloudHttp.EnsureSuccessAsync(r, "Starting a OneDrive upload session", ct).ConfigureAwait(false);
        using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
        var url = doc.RootElement.TryGetProperty("uploadUrl", out var u) ? u.GetString() : null;
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps)
            throw new StorageProviderException("OneDrive did not return a valid upload URL.");
        return url;
    }

    private sealed record SessionStatus(long Offset, bool Expired, DriveItem? Item);

    /// <summary>GET uploadUrl (no Authorization header) → nextExpectedRanges.</summary>
    private async Task<SessionStatus> QueryStatusAsync(CloudAccount account, string uploadUrl, string? folderId, string fileName, long total, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uploadUrl);
                using var r = await CloudHttp.SendAsync(_api.Http, req, HttpCompletionOption.ResponseContentRead, Options.ApiTimeout, ct).ConfigureAwait(false);
                if (r.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return new SessionStatus(0, true, null);
                if (TransferRetry.IsTransientStatus(r.StatusCode))
                    throw new TransientHttpException($"OneDrive returned HTTP {(int)r.StatusCode}.", (int)r.StatusCode, TransferRetry.GetRetryAfter(r));
                await CloudHttp.EnsureSuccessAsync(r, "Querying the OneDrive upload status", ct).ConfigureAwait(false);
                using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
                var next = ParseNextExpected(doc.RootElement);
                if (next is { } n) return new SessionStatus(n, false, null);

                // No missing ranges: the upload may have completed; look the item up.
                if (folderId is not null && await _api.GetChildAsync(account, folderId, fileName, ct).ConfigureAwait(false) is { Size: { } s } item && s == total)
                    return new SessionStatus(total, false, item);
                return new SessionStatus(0, true, null);
            }
            catch (Exception ex) when (attempt < Options.Retry.MaxAttempts && TransferRetry.IsTransientException(ex, ct))
            {
                await TransferRetry.DelayAsync(Options.Retry, attempt, (ex as TransientHttpException)?.RetryAfter, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Lowest start offset in nextExpectedRanges ("12345-" or "12345-67890"); null when absent/empty.</summary>
    internal static long? ParseNextExpected(JsonElement root)
    {
        if (!root.TryGetProperty("nextExpectedRanges", out var ranges) || ranges.ValueKind != JsonValueKind.Array) return null;
        long? min = null;
        foreach (var r in ranges.EnumerateArray())
        {
            var s = r.GetString();
            if (string.IsNullOrEmpty(s)) continue;
            var dash = s.IndexOf('-');
            if (long.TryParse(dash < 0 ? s : s[..dash], out var start)) min = min is null ? start : Math.Min(min.Value, start);
        }
        return min;
    }

    private async Task<SessionStatus> UploadFragmentsAsync(CloudAccount account, string uploadUrl, string? folderId, string localFile, string fileName,
        string relPath, long offset, long total, MultiHasher hasher, BandwidthThrottle? throttle, IProgress<long>? progress, CancellationToken ct)
    {
        var failures = 0;
        var needStatus = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (needStatus)
                {
                    var st = await QueryStatusAsync(account, uploadUrl, folderId, fileName, total, ct).ConfigureAwait(false);
                    if (st.Item is not null || st.Expired) return st;
                    offset = st.Offset;
                    needStatus = false;
                }

                await hasher.CatchUpAsync(localFile, offset, ct).ConfigureAwait(false);
                var length = Math.Min(Options.OneDriveFragmentSize, total - offset);
                // Graph: the uploadUrl is pre-authenticated; do NOT send the Authorization header.
                using var req = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
                {
                    Content = new StreamContent(CloudHttp.OpenChunk(localFile, offset, length, throttle, hasher)),
                };
                req.Content.Headers.ContentLength = length;
                req.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + length - 1, total);

                using var r = await CloudHttp.SendAsync(_api.Http, req, HttpCompletionOption.ResponseContentRead, Options.ChunkTimeout, ct).ConfigureAwait(false);
                switch (r.StatusCode)
                {
                    case HttpStatusCode.Accepted:
                    {
                        using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
                        offset = ParseNextExpected(doc.RootElement) ?? offset + length;
                        failures = 0;
                        progress?.Report(offset);
                        continue;
                    }
                    case HttpStatusCode.OK or HttpStatusCode.Created:
                    {
                        using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
                        return new SessionStatus(total, false, DriveItem.Parse(doc.RootElement));
                    }
                    case HttpStatusCode.NotFound or HttpStatusCode.Gone:
                        return new SessionStatus(0, true, null);
                    case HttpStatusCode.Conflict:
                        throw new DestinationFileExistsException($"OneDrive already contains '{relPath}'. Existing backups are never overwritten.");
                    case HttpStatusCode.RequestedRangeNotSatisfiable:
                        needStatus = true;
                        continue;
                }
                if (TransferRetry.IsTransientStatus(r.StatusCode))
                    throw new TransientHttpException($"OneDrive returned HTTP {(int)r.StatusCode}.", (int)r.StatusCode, TransferRetry.GetRetryAfter(r));
                await CloudHttp.EnsureSuccessAsync(r, "Uploading to OneDrive", ct).ConfigureAwait(false);
                throw new StorageProviderException($"Unexpected HTTP {(int)r.StatusCode} during the OneDrive upload.", (int)r.StatusCode);
            }
            catch (Exception ex) when (++failures < Options.Retry.MaxAttempts && TransferRetry.IsTransientException(ex, ct))
            {
                Logger.LogWarning("OneDrive fragment upload failed (attempt {Attempt}): {Message}. Retrying.", failures, ex.Message);
                await TransferRetry.DelayAsync(Options.Retry, failures, (ex as TransientHttpException)?.RetryAfter, ct).ConfigureAwait(false);
                needStatus = true;
            }
        }
    }

    // ------------------------------------------------------------------ verify / download / delete / list

    public async Task<VerifyResult> VerifyAsync(StorageDestination destination, RemoteRef remote, long expectedSize, string expectedSha256,
        bool allowDownload, CancellationToken ct)
    {
        var id = RequireId(remote);
        var account = await GetAccountAsync(destination, ct).ConfigureAwait(false);
        var item = await _api.GetItemAsync(account, id, ct).ConfigureAwait(false);
        if (item is null) return new VerifyResult { Success = false, Method = "metadata", Detail = "The item no longer exists in OneDrive." };
        if (item.Size != expectedSize)
            return new VerifyResult { Success = false, Method = "size", Detail = $"Size mismatch: expected {expectedSize} bytes, OneDrive reports {item.Size?.ToString() ?? "unknown"}." };

        if (item.Sha256Hash is not null)
        {
            var ok = HashEquals(item.Sha256Hash, expectedSha256);
            return new VerifyResult { Success = ok, Method = "provider-sha256", Detail = ok ? "OneDrive SHA-256 matches." : "OneDrive SHA-256 does not match the backup." };
        }

        if (item.QuickXorHash is not null && RecallHashes(id) is { QuickXorBase64: { } localQx, Sha256Hex: { } localSha } && HashEquals(localSha, expectedSha256))
        {
            var ok = HashEquals(item.QuickXorHash, localQx);
            return new VerifyResult { Success = ok, Method = "provider-quickXorHash", Detail = ok ? "OneDrive QuickXorHash matches the hash computed during upload." : "OneDrive QuickXorHash does not match." };
        }

        if (allowDownload)
        {
            using var sink = new Sha256Sink();
            await _api.DownloadAsync((offset, c) => OpenContentAsync(account, id, offset, c), sink, null, ct).ConfigureAwait(false);
            var ok = sink.Written == expectedSize && HashEquals(sink.HashHex(), expectedSha256);
            return new VerifyResult { Success = ok, Method = "download-sha256", Detail = ok ? "Downloaded copy matches (SHA-256)." : "Downloaded copy does not match the backup (SHA-256)." };
        }

        return new VerifyResult { Success = true, Method = "size-only", Detail = "Size matches; no comparable checksum is available and download verification is disabled." };
    }

    /// <summary>GET /content (authenticated) → 302 to a pre-authenticated URL, which is fetched without credentials and with Range.</summary>
    private async Task<HttpResponseMessage> OpenContentAsync(CloudAccount account, string id, long offset, CancellationToken ct)
    {
        var r = await _api.SendAsync(account, () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"{GraphDriveApi.ItemUrl(id)}/content");
            if (offset > 0) req.Headers.Range = new RangeHeaderValue(offset, null);
            return req;
        }, ct, HttpCompletionOption.ResponseHeadersRead, Options.ChunkTimeout).ConfigureAwait(false);

        if ((int)r.StatusCode is 301 or 302 or 303 or 307 or 308 && r.Headers.Location is { } location)
        {
            r.Dispose();
            if (!location.IsAbsoluteUri || location.Scheme != Uri.UriSchemeHttps)
                throw new StorageProviderException("OneDrive returned an invalid download location.");
            var req = new HttpRequestMessage(HttpMethod.Get, location);
            if (offset > 0) req.Headers.Range = new RangeHeaderValue(offset, null);
            return await CloudHttp.SendAsync(_api.Http, req, HttpCompletionOption.ResponseHeadersRead, Options.ChunkTimeout, ct).ConfigureAwait(false);
        }
        return r;
    }

    public async Task DownloadAsync(StorageDestination destination, RemoteRef remote, string localFile, IProgress<long>? progress, CancellationToken ct)
    {
        var id = RequireId(remote);
        var account = await GetAccountAsync(destination, ct).ConfigureAwait(false);
        if (File.Exists(localFile)) throw new IOException("The local target file already exists.");
        var part = localFile + ".part";
        await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous))
        {
            await _api.DownloadAsync((offset, c) => OpenContentAsync(account, id, offset, c), fs, progress, ct).ConfigureAwait(false);
            await fs.FlushAsync(ct).ConfigureAwait(false);
            fs.Flush(true);
        }
        File.Move(part, localFile, overwrite: false);
    }

    public async Task DeleteAsync(StorageDestination destination, RemoteRef remote, CancellationToken ct)
    {
        var id = RequireId(remote);
        var account = await GetAccountAsync(destination, ct).ConfigureAwait(false);
        var item = await _api.GetItemAsync(account, id, ct).ConfigureAwait(false);
        if (item is null) return;
        if (item.IsFolder) throw new InvalidOperationException("Refusing to delete a folder; only backup files can be deleted.");
        await _api.DeleteAsync(account, id, ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<RemoteFileInfo> ListAsync(StorageDestination destination, string suffix, [EnumeratorCancellation] CancellationToken ct)
    {
        var account = await GetAccountAsync(destination, ct).ConfigureAwait(false);
        var pending = new Queue<(string Id, string Path)>();
        pending.Enqueue((RootId(destination), ""));
        while (pending.Count > 0)
        {
            var (folderId, path) = pending.Dequeue();
            await foreach (var i in _api.ListChildrenAsync(account, folderId, ct).ConfigureAwait(false))
            {
                var childPath = path.Length == 0 ? i.Name : path + "/" + i.Name;
                if (i.IsFolder) pending.Enqueue((i.Id, childPath));
                else if (i.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    yield return new RemoteFileInfo(new RemoteRef(childPath, i.Id), i.Name, i.Size ?? 0, i.Modified);
            }
        }
    }
}
