using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using SkyNova.Core.Model;

namespace SkyNova.Storage.Cloud.Google;

/// <summary>Drive file metadata subset.</summary>
internal sealed record GoogleFile(string Id, string Name, string MimeType, long? Size, string? Md5, string? Sha256, DateTimeOffset? Modified)
{
    public bool IsFolder => MimeType == GoogleDriveApi.FolderMimeType;

    public static GoogleFile Parse(JsonElement e) => new(
        e.GetProperty("id").GetString()!,
        e.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
        e.TryGetProperty("mimeType", out var m) ? m.GetString() ?? "" : "",
        e.TryGetProperty("size", out var s) && long.TryParse(s.ValueKind == JsonValueKind.String ? s.GetString() : s.ToString(), out var size) ? size : null,
        e.TryGetProperty("md5Checksum", out var md5) ? md5.GetString() : null,
        e.TryGetProperty("sha256Checksum", out var sha) ? sha.GetString() : null,
        e.TryGetProperty("modifiedTime", out var mt) && mt.TryGetDateTimeOffset(out var dto) ? dto : null);
}

/// <summary>Minimal Google Drive API v3 REST client.</summary>
internal sealed class GoogleDriveApi(IHttpClientFactory httpFactory, ICloudTokenProvider tokens, CloudTransferOptions options, ILogger? logger)
    : CloudApiClient(httpFactory, tokens, options, logger)
{
    public const string ApiBase = "https://www.googleapis.com/drive/v3";
    public const string UploadBase = "https://www.googleapis.com/upload/drive/v3/files";
    public const string FolderMimeType = "application/vnd.google-apps.folder";
    public const string FileFields = "id,name,mimeType,size,md5Checksum,sha256Checksum,modifiedTime";

    private readonly SemaphoreSlim _folderLock = new(1, 1);

    /// <summary>Escapes a literal for a Drive <c>q</c> expression (backslash and single quote).</summary>
    public static string EscapeQuery(string value) => value.Replace("\\", "\\\\").Replace("'", "\\'");

    protected override async Task<bool> IsTransientAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (await base.IsTransientAsync(response, ct).ConfigureAwait(false)) return true;
        if (response.StatusCode != HttpStatusCode.Forbidden) return false;
        await response.Content.LoadIntoBufferAsync(ct).ConfigureAwait(false);
        var (code, _) = await CloudHttp.ReadErrorAsync(response, ct).ConfigureAwait(false);
        return code is "rateLimitExceeded" or "userRateLimitExceeded";
    }

    public async Task<GoogleFile?> GetFileAsync(CloudAccount account, string id, CancellationToken ct)
    {
        using var r = await SendAsync(account, () => new HttpRequestMessage(HttpMethod.Get,
            $"{ApiBase}/files/{Uri.EscapeDataString(id)}?fields={FileFields},trashed&supportsAllDrives=true"), ct).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.NotFound) return null;
        await CloudHttp.EnsureSuccessAsync(r, "Reading Google Drive file metadata", ct).ConfigureAwait(false);
        using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
        if (doc.RootElement.TryGetProperty("trashed", out var t) && t.ValueKind == JsonValueKind.True) return null;
        return GoogleFile.Parse(doc.RootElement);
    }

    public async IAsyncEnumerable<GoogleFile> QueryAsync(CloudAccount account, string q, [EnumeratorCancellation] CancellationToken ct)
    {
        string? pageToken = null;
        do
        {
            var url = $"{ApiBase}/files?q={Uri.EscapeDataString(q)}&fields={Uri.EscapeDataString($"nextPageToken,files({FileFields})")}" +
                      "&pageSize=1000&spaces=drive&supportsAllDrives=true&includeItemsFromAllDrives=true" +
                      (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken));
            using var r = await SendAsync(account, () => new HttpRequestMessage(HttpMethod.Get, url), ct).ConfigureAwait(false);
            await CloudHttp.EnsureSuccessAsync(r, "Listing Google Drive files", ct).ConfigureAwait(false);
            using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("files", out var files))
                foreach (var f in files.EnumerateArray()) yield return GoogleFile.Parse(f);
            pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var pt) ? pt.GetString() : null;
        } while (!string.IsNullOrEmpty(pageToken));
    }

    public IAsyncEnumerable<GoogleFile> ListChildrenAsync(CloudAccount account, string parentId, bool foldersOnly, CancellationToken ct)
        => QueryAsync(account, $"'{EscapeQuery(parentId)}' in parents and trashed = false" +
                               (foldersOnly ? $" and mimeType = '{FolderMimeType}'" : ""), ct);

    public async Task<GoogleFile?> FindChildAsync(CloudAccount account, string parentId, string name, bool folder, CancellationToken ct)
    {
        var q = $"name = '{EscapeQuery(name)}' and '{EscapeQuery(parentId)}' in parents and trashed = false and mimeType " +
                (folder ? "=" : "!=") + $" '{FolderMimeType}'";
        await foreach (var f in QueryAsync(account, q, ct).ConfigureAwait(false)) return f;
        return null;
    }

    public async Task<GoogleFile> CreateFolderAsync(CloudAccount account, string parentId, string name, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["name"] = name,
            ["mimeType"] = FolderMimeType,
            ["parents"] = new JsonArray(parentId),
            ["appProperties"] = new JsonObject { ["skynova"] = "1" },
        }.ToJsonString();
        using var r = await SendAsync(account, () => Json(HttpMethod.Post, $"{ApiBase}/files?fields={FileFields}&supportsAllDrives=true", body), ct).ConfigureAwait(false);
        await CloudHttp.EnsureSuccessAsync(r, "Creating a Google Drive folder", ct).ConfigureAwait(false);
        using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
        return GoogleFile.Parse(doc.RootElement);
    }

    /// <summary>Finds or creates each folder of <paramref name="segments"/> under <paramref name="rootId"/>; returns the innermost folder id.</summary>
    public async Task<string> EnsureFolderPathAsync(CloudAccount account, string rootId, IReadOnlyList<string> segments, CancellationToken ct)
    {
        if (segments.Count == 0) return rootId;
        await _folderLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = rootId;
            foreach (var name in segments)
            {
                var existing = await FindChildAsync(account, current, name, folder: true, ct).ConfigureAwait(false);
                current = existing?.Id ?? (await CreateFolderAsync(account, current, name, ct).ConfigureAwait(false)).Id;
            }
            return current;
        }
        finally
        {
            _folderLock.Release();
        }
    }

    /// <summary>Permanently deletes a file by id (404 is treated as already deleted).</summary>
    public async Task DeleteAsync(CloudAccount account, string id, CancellationToken ct)
    {
        using var r = await SendAsync(account, () => new HttpRequestMessage(HttpMethod.Delete,
            $"{ApiBase}/files/{Uri.EscapeDataString(id)}?supportsAllDrives=true"), ct).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.NotFound) return;
        await CloudHttp.EnsureSuccessAsync(r, "Deleting a Google Drive file", ct).ConfigureAwait(false);
    }

    public async Task<(StorageSpaceInfo Space, string? Email)> GetAboutAsync(CloudAccount account, CancellationToken ct)
    {
        using var r = await SendAsync(account, () => new HttpRequestMessage(HttpMethod.Get,
            $"{ApiBase}/about?fields={Uri.EscapeDataString("storageQuota,user(emailAddress)")}"), ct).ConfigureAwait(false);
        await CloudHttp.EnsureSuccessAsync(r, "Reading the Google Drive quota", ct).ConfigureAwait(false);
        using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
        long? limit = null, usage = null;
        if (doc.RootElement.TryGetProperty("storageQuota", out var q))
        {
            if (q.TryGetProperty("limit", out var l) && long.TryParse(l.GetString(), out var lv)) limit = lv;
            if (q.TryGetProperty("usage", out var u) && long.TryParse(u.GetString(), out var uv)) usage = uv;
        }
        var email = doc.RootElement.TryGetProperty("user", out var user) && user.TryGetProperty("emailAddress", out var em) ? em.GetString() : null;
        var space = new StorageSpaceInfo
        {
            Available = true,
            TotalBytes = limit,
            UsedBytes = usage,
            FreeBytes = limit is { } lim && usage is { } use ? Math.Max(0, lim - use) : null,
            Detail = limit is null ? "The account has no storage limit." : null,
        };
        return (space, email);
    }
}
