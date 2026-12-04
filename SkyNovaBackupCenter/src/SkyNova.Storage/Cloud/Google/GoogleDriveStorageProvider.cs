using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Storage.Cloud.Google;

/// <summary>
/// Google Drive destination (<see cref="DestinationKind.GoogleDrive"/>) using the Drive API v3 REST endpoints.
/// Uploads use resumable sessions (chunks of <see cref="CloudTransferOptions.GoogleChunkSize"/>); the session URI is persisted
/// through <c>saveResumeState</c>. Files are created under <see cref="StorageDestination.RemoteFolderId"/> (or "root") in a
/// find-or-create folder chain. A file with the same name in the target folder is never overwritten.
/// <see cref="RemoteRef.Id"/> is the Drive file id; <see cref="RemoteRef.Path"/> the relative path.
/// </summary>
public sealed class GoogleDriveStorageProvider : CloudStorageProviderBase, IStorageProvider
{
    private const string ResumeKind = "gdrive";
    private readonly GoogleDriveApi _api;

    public GoogleDriveStorageProvider(IHttpClientFactory httpFactory, GoogleTokenProvider tokens, ICloudAccountResolver accounts,
        CloudTransferOptions? options = null, ILogger<GoogleDriveStorageProvider>? logger = null)
        : this(httpFactory, (ICloudTokenProvider)tokens, accounts, options, logger)
    {
    }

    internal GoogleDriveStorageProvider(IHttpClientFactory httpFactory, ICloudTokenProvider tokens, ICloudAccountResolver accounts,
        CloudTransferOptions? options, ILogger? logger)
        : base(accounts, options, logger)
    {
        _api = new GoogleDriveApi(httpFactory, tokens, Options, Logger);
    }

    public override DestinationKind Kind => DestinationKind.GoogleDrive;

    internal GoogleDriveApi Api => _api;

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

            var (space, email) = await _api.GetAboutAsync(account, ct).ConfigureAwait(false);
            details.Add($"Connected as {email ?? account.AccountEmail ?? account.DisplayName}.");
            if (space.FreeBytes is { } free) details.Add($"Free quota: {FormatBytes(free)}.");

            var rootId = RootId(destination);
            if (rootId != "root")
            {
                var folder = await _api.GetFileAsync(account, rootId, ct).ConfigureAwait(false);
                if (folder is null || !folder.IsFolder)
                    return new ProviderCheckResult { Success = false, Summary = "The configured Google Drive folder was not found or is not accessible to SkyNova.", Details = details, Space = space };
                details.Add($"Folder '{folder.Name}' is accessible.");
            }

            var probeId = await UploadProbeAsync(account, rootId, ct).ConfigureAwait(false);
            details.Add("Probe file uploaded.");
            await _api.DeleteAsync(account, probeId, ct).ConfigureAwait(false);
            details.Add("Probe file deleted.");

            var summary = "Google Drive destination is reachable and writable.";
            if (space.FreeBytes is { } f && destination.MinimumFreeBytes > 0 && f < destination.MinimumFreeBytes)
                summary += $" Warning: free quota ({FormatBytes(f)}) is below the configured minimum.";
            return new ProviderCheckResult { Success = true, Summary = summary, Details = details, Space = space };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ProviderCheckResult { Success = false, Summary = ex.Message, Details = details };
        }
    }

    private async Task<string> UploadProbeAsync(CloudAccount account, string parentId, CancellationToken ct)
    {
        var metadata = new JsonObject
        {
            ["name"] = $".skynova-probe-{Guid.NewGuid():N}.tmp",
            ["parents"] = new JsonArray(parentId),
            ["appProperties"] = new JsonObject { ["skynova"] = "1" },
        }.ToJsonString();
        using var r = await _api.SendAsync(account, () =>
        {
            var content = new MultipartContent("related")
            {
                new StringContent(metadata, System.Text.Encoding.UTF8, "application/json"),
                new ByteArrayContent("SkyNova probe"u8.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } },
            };
            return new HttpRequestMessage(HttpMethod.Post, $"{GoogleDriveApi.UploadBase}?uploadType=multipart&fields=id&supportsAllDrives=true") { Content = content };
        }, ct).ConfigureAwait(false);
        await CloudHttp.EnsureSuccessAsync(r, "Uploading a probe file to Google Drive", ct).ConfigureAwait(false);
        using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    public async Task<StorageSpaceInfo> GetSpaceAsync(StorageDestination destination, CancellationToken ct)
    {
        var account = await GetAccountAsync(destination, ct).ConfigureAwait(false);
        return (await _api.GetAboutAsync(account, ct).ConfigureAwait(false)).Space;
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
        var throttle = BandwidthThrottle.FromKBps(destination.MaxBandwidthKBps);

        using var hasher = new MultiHasher(HashKinds.Md5 | HashKinds.Sha256);
        string? session = null;
        string? folderId = null;
        long offset = 0;
        GoogleFile? completed = null;

        var state = ResumeState.TryParse(resumeState);
        if (state is { SessionUrl: { } savedSession } && state.Matches(ResumeKind, relPath, source))
        {
            var status = await QueryStatusAsync(account, savedSession, total, ct).ConfigureAwait(false);
            if (status.File is not null) completed = status.File;
            else if (!status.Expired)
            {
                session = savedSession;
                offset = status.Offset;
                folderId = state.FolderId;
                Logger.LogInformation("Resuming Google Drive upload of {File} at {Offset} bytes.", relPath, offset);
            }
        }

        var restarts = 0;
        while (completed is null)
        {
            if (session is null)
            {
                folderId = await _api.EnsureFolderPathAsync(account, RootId(destination), segments, ct).ConfigureAwait(false);
                if (await _api.FindChildAsync(account, folderId, fileName, folder: false, ct).ConfigureAwait(false) is not null)
                    throw new DestinationFileExistsException($"Google Drive already contains '{relPath}'. Existing backups are never overwritten.");
                session = await CreateSessionAsync(account, folderId, fileName, total, ct).ConfigureAwait(false);
                offset = 0;
                var newState = ResumeState.For(ResumeKind, relPath, source);
                newState.SessionUrl = session;
                newState.FolderId = folderId;
                await saveResumeState(newState.Serialize()).ConfigureAwait(false);
            }

            var outcome = await UploadChunksAsync(account, session, localFile, offset, total, hasher, throttle, progress, ct).ConfigureAwait(false);
            if (outcome.File is not null) completed = outcome.File;
            else
            {
                if (++restarts > Options.MaxSessionRestarts)
                    throw new StorageProviderException("The Google Drive upload session expired repeatedly; the upload will be retried later.");
                Logger.LogWarning("Google Drive upload session for {File} expired; starting a new session.", relPath);
                session = null;
                await saveResumeState(null).ConfigureAwait(false);
            }
        }

        await hasher.CatchUpAsync(localFile, total, ct).ConfigureAwait(false);
        var hashes = hasher.GetResults();
        string? mismatch = null;
        if (completed.Size is { } size && size != total) mismatch = $"size {size} instead of {total}";
        else if (completed.Sha256 is not null && !HashEquals(completed.Sha256, hashes.Sha256Hex)) mismatch = "SHA-256 differs";
        else if (completed.Md5 is not null && !HashEquals(completed.Md5, hashes.Md5Hex)) mismatch = "MD5 differs";
        await saveResumeState(null).ConfigureAwait(false);
        if (mismatch is not null)
        {
            Logger.LogError("Google Drive copy of {File} is corrupt ({Mismatch}); deleting it.", relPath, mismatch);
            try { await _api.DeleteAsync(account, completed.Id, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Logger.LogWarning("Could not delete the corrupt copy: {Message}", ex.Message); }
            throw new StorageIntegrityException($"The Google Drive copy of '{relPath}' does not match the local file ({mismatch}).");
        }

        RememberHashes(completed.Id, hashes);
        progress?.Report(total);
        return new UploadResult
        {
            Remote = new RemoteRef(relPath, completed.Id),
            Size = total,
            ProviderChecksum = hashes.Md5Hex,
            ProviderChecksumAlgorithm = "md5",
        };
    }

    private async Task<string> CreateSessionAsync(CloudAccount account, string folderId, string fileName, long total, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["name"] = fileName,
            ["parents"] = new JsonArray(folderId),
            ["appProperties"] = new JsonObject { ["skynova"] = "1" },
        }.ToJsonString();
        using var r = await _api.SendAsync(account, () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post,
                $"{GoogleDriveApi.UploadBase}?uploadType=resumable&supportsAllDrives=true&fields={GoogleDriveApi.FileFields}")
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("X-Upload-Content-Type", "application/octet-stream");
            req.Headers.TryAddWithoutValidation("X-Upload-Content-Length", total.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return req;
        }, ct).ConfigureAwait(false);
        await CloudHttp.EnsureSuccessAsync(r, "Starting a Google Drive upload session", ct).ConfigureAwait(false);
        return r.Headers.Location?.ToString() ?? throw new StorageProviderException("Google Drive did not return an upload session location.");
    }

    private sealed record SessionStatus(long Offset, bool Expired, GoogleFile? File);

    private async Task<SessionStatus> QueryStatusAsync(CloudAccount account, string session, long total, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var token = await _api.Tokens.GetAccessTokenAsync(account, ct).ConfigureAwait(false);
                using var req = new HttpRequestMessage(HttpMethod.Put, session) { Content = new ByteArrayContent([]) };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Content.Headers.ContentRange = new ContentRangeHeaderValue(total);
                using var r = await CloudHttp.SendAsync(_api.Http, req, HttpCompletionOption.ResponseContentRead, Options.ApiTimeout, ct).ConfigureAwait(false);
                switch ((int)r.StatusCode)
                {
                    case 308: return new SessionStatus(ParseRangeEnd(r), false, null);
                    case 200 or 201: return new SessionStatus(total, false, await ParseFileAsync(r, ct).ConfigureAwait(false));
                    case 404 or 410: return new SessionStatus(0, true, null);
                    case 401: _api.Tokens.Invalidate(account.Id); throw new TransientHttpException("Access token rejected.", 401, null);
                }
                if (TransferRetry.IsTransientStatus(r.StatusCode))
                    throw new TransientHttpException($"Google Drive returned HTTP {(int)r.StatusCode}.", (int)r.StatusCode, TransferRetry.GetRetryAfter(r));
                await CloudHttp.EnsureSuccessAsync(r, "Querying the Google Drive upload status", ct).ConfigureAwait(false);
                throw new StorageProviderException($"Unexpected HTTP {(int)r.StatusCode} while querying the upload status.", (int)r.StatusCode);
            }
            catch (Exception ex) when (attempt < Options.Retry.MaxAttempts && TransferRetry.IsTransientException(ex, ct))
            {
                await TransferRetry.DelayAsync(Options.Retry, attempt, (ex as TransientHttpException)?.RetryAfter, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Uploads chunks until completion (File set) or session expiry (File null).</summary>
    private async Task<SessionStatus> UploadChunksAsync(CloudAccount account, string session, string localFile, long offset, long total,
        MultiHasher hasher, BandwidthThrottle? throttle, IProgress<long>? progress, CancellationToken ct)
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
                    var st = await QueryStatusAsync(account, session, total, ct).ConfigureAwait(false);
                    if (st.File is not null || st.Expired) return st;
                    offset = st.Offset;
                    needStatus = false;
                }

                await hasher.CatchUpAsync(localFile, offset, ct).ConfigureAwait(false);
                var length = Math.Min(Options.GoogleChunkSize, total - offset);
                var token = await _api.Tokens.GetAccessTokenAsync(account, ct).ConfigureAwait(false);
                using var req = new HttpRequestMessage(HttpMethod.Put, session);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (total == 0)
                {
                    req.Content = new ByteArrayContent([]);
                    req.Content.Headers.ContentRange = new ContentRangeHeaderValue(0);
                }
                else
                {
                    req.Content = new StreamContent(CloudHttp.OpenChunk(localFile, offset, length, throttle, hasher));
                    req.Content.Headers.ContentLength = length;
                    req.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + length - 1, total);
                }
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

                using var r = await CloudHttp.SendAsync(_api.Http, req, HttpCompletionOption.ResponseContentRead, Options.ChunkTimeout, ct).ConfigureAwait(false);
                switch ((int)r.StatusCode)
                {
                    case 308:
                        offset = ParseRangeEnd(r);
                        failures = 0;
                        progress?.Report(offset);
                        continue;
                    case 200 or 201:
                        return new SessionStatus(total, false, await ParseFileAsync(r, ct).ConfigureAwait(false));
                    case 404 or 410:
                        return new SessionStatus(0, true, null);
                    case 401:
                        _api.Tokens.Invalidate(account.Id);
                        throw new TransientHttpException("Access token rejected.", 401, null);
                }
                if (TransferRetry.IsTransientStatus(r.StatusCode))
                    throw new TransientHttpException($"Google Drive returned HTTP {(int)r.StatusCode}.", (int)r.StatusCode, TransferRetry.GetRetryAfter(r));
                await CloudHttp.EnsureSuccessAsync(r, "Uploading to Google Drive", ct).ConfigureAwait(false);
                throw new StorageProviderException($"Unexpected HTTP {(int)r.StatusCode} during the Google Drive upload.", (int)r.StatusCode);
            }
            catch (Exception ex) when (++failures < Options.Retry.MaxAttempts && TransferRetry.IsTransientException(ex, ct))
            {
                Logger.LogWarning("Google Drive chunk upload failed (attempt {Attempt}): {Message}. Retrying.", failures, ex.Message);
                await TransferRetry.DelayAsync(Options.Retry, failures, (ex as TransientHttpException)?.RetryAfter, ct).ConfigureAwait(false);
                needStatus = true;
            }
        }
    }

    /// <summary>"Range: bytes=0-N" → N + 1; no header → 0 bytes persisted.</summary>
    private static long ParseRangeEnd(HttpResponseMessage r)
    {
        if (!r.Headers.TryGetValues("Range", out var values)) return 0;
        var v = values.FirstOrDefault();
        var dash = v?.LastIndexOf('-') ?? -1;
        return dash >= 0 && long.TryParse(v![(dash + 1)..], out var end) ? end + 1 : 0;
    }

    private static async Task<GoogleFile> ParseFileAsync(HttpResponseMessage r, CancellationToken ct)
    {
        using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
        return GoogleFile.Parse(doc.RootElement);
    }

    // ------------------------------------------------------------------ verify / download / delete / list

    public async Task<VerifyResult> VerifyAsync(StorageDestination destination, RemoteRef remote, long expectedSize, string expectedSha256,
        bool allowDownload, CancellationToken ct)
    {
        var id = RequireId(remote);
        var account = await GetAccountAsync(destination, ct).ConfigureAwait(false);
        var file = await _api.GetFileAsync(account, id, ct).ConfigureAwait(false);
        if (file is null) return new VerifyResult { Success = false, Method = "metadata", Detail = "The file no longer exists in Google Drive." };
        if (file.Size != expectedSize)
            return new VerifyResult { Success = false, Method = "size", Detail = $"Size mismatch: expected {expectedSize} bytes, Google Drive reports {file.Size?.ToString() ?? "unknown"}." };

        if (file.Sha256 is not null)
        {
            var ok = HashEquals(file.Sha256, expectedSha256);
            return new VerifyResult { Success = ok, Method = "provider-sha256", Detail = ok ? "Google Drive SHA-256 matches." : "Google Drive SHA-256 does not match the backup." };
        }

        if (file.Md5 is not null && RecallHashes(id) is { Md5Hex: { } localMd5, Sha256Hex: { } localSha } && HashEquals(localSha, expectedSha256))
        {
            var ok = HashEquals(file.Md5, localMd5);
            return new VerifyResult { Success = ok, Method = "provider-md5", Detail = ok ? "Google Drive MD5 matches the MD5 computed during upload." : "Google Drive MD5 does not match." };
        }

        if (allowDownload)
        {
            using var sink = new Sha256Sink();
            await _api.DownloadAsync((offset, c) => OpenMediaAsync(account, id, offset, c), sink, null, ct).ConfigureAwait(false);
            var ok = sink.Written == expectedSize && HashEquals(sink.HashHex(), expectedSha256);
            return new VerifyResult { Success = ok, Method = "download-sha256", Detail = ok ? "Downloaded copy matches (SHA-256)." : "Downloaded copy does not match the backup (SHA-256)." };
        }

        return new VerifyResult { Success = true, Method = "size-only", Detail = "Size matches; Google Drive reported no comparable checksum and download verification is disabled." };
    }

    private Task<HttpResponseMessage> OpenMediaAsync(CloudAccount account, string id, long offset, CancellationToken ct)
        => _api.SendAsync(account, () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"{GoogleDriveApi.ApiBase}/files/{Uri.EscapeDataString(id)}?alt=media&supportsAllDrives=true");
            if (offset > 0) req.Headers.Range = new RangeHeaderValue(offset, null);
            return req;
        }, ct, HttpCompletionOption.ResponseHeadersRead, Options.ChunkTimeout);

    public async Task DownloadAsync(StorageDestination destination, RemoteRef remote, string localFile, IProgress<long>? progress, CancellationToken ct)
    {
        var id = RequireId(remote);
        var account = await GetAccountAsync(destination, ct).ConfigureAwait(false);
        if (File.Exists(localFile)) throw new IOException("The local target file already exists.");
        var part = localFile + ".part";
        await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous))
        {
            await _api.DownloadAsync((offset, c) => OpenMediaAsync(account, id, offset, c), fs, progress, ct).ConfigureAwait(false);
            await fs.FlushAsync(ct).ConfigureAwait(false);
            fs.Flush(true);
        }
        File.Move(part, localFile, overwrite: false);
    }

    public async Task DeleteAsync(StorageDestination destination, RemoteRef remote, CancellationToken ct)
    {
        var id = RequireId(remote);
        var account = await GetAccountAsync(destination, ct).ConfigureAwait(false);
        var file = await _api.GetFileAsync(account, id, ct).ConfigureAwait(false);
        if (file is null) return;
        if (file.IsFolder) throw new InvalidOperationException("Refusing to delete a folder; only backup files can be deleted.");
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
            await foreach (var f in _api.ListChildrenAsync(account, folderId, false, ct).ConfigureAwait(false))
            {
                var childPath = path.Length == 0 ? f.Name : path + "/" + f.Name;
                if (f.IsFolder) pending.Enqueue((f.Id, childPath));
                else if (f.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    yield return new RemoteFileInfo(new RemoteRef(childPath, f.Id), f.Name, f.Size ?? 0, f.Modified);
            }
        }
    }
}
