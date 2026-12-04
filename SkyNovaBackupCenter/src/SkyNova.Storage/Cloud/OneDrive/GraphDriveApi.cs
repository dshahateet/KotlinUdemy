using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using SkyNova.Core.Model;

namespace SkyNova.Storage.Cloud.OneDrive;

/// <summary>driveItem subset.</summary>
internal sealed record DriveItem(string Id, string Name, long? Size, bool IsFolder, string? QuickXorHash, string? Sha256Hash, DateTimeOffset? Modified)
{
    public static DriveItem Parse(JsonElement e)
    {
        string? qx = null, sha = null;
        if (e.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.Object && file.TryGetProperty("hashes", out var hashes))
        {
            if (hashes.TryGetProperty("quickXorHash", out var q)) qx = q.GetString();
            if (hashes.TryGetProperty("sha256Hash", out var s)) sha = s.GetString();
        }
        return new DriveItem(
            e.GetProperty("id").GetString()!,
            e.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            e.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var size) ? size : null,
            e.TryGetProperty("folder", out var f) && f.ValueKind == JsonValueKind.Object,
            qx, sha,
            e.TryGetProperty("lastModifiedDateTime", out var lm) && lm.TryGetDateTimeOffset(out var dto) ? dto : null);
    }
}

/// <summary>Minimal Microsoft Graph v1.0 client for the signed-in user's drive (/me/drive).</summary>
internal sealed class GraphDriveApi(IHttpClientFactory httpFactory, ICloudTokenProvider tokens, CloudTransferOptions options, ILogger? logger)
    : CloudApiClient(httpFactory, tokens, options, logger)
{
    public const string GraphBase = "https://graph.microsoft.com/v1.0";
    public const string Select = "id,name,size,file,folder,lastModifiedDateTime";

    private readonly SemaphoreSlim _folderLock = new(1, 1);

    public static string ItemUrl(string? id)
        => string.IsNullOrWhiteSpace(id) || id == "root" ? $"{GraphBase}/me/drive/root" : $"{GraphBase}/me/drive/items/{Uri.EscapeDataString(id)}";

    public async Task<DriveItem?> GetItemAsync(CloudAccount account, string id, CancellationToken ct)
    {
        using var r = await SendAsync(account, () => new HttpRequestMessage(HttpMethod.Get, $"{ItemUrl(id)}?$select={Select}"), ct).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.NotFound) return null;
        await CloudHttp.EnsureSuccessAsync(r, "Reading OneDrive item metadata", ct).ConfigureAwait(false);
        using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
        return DriveItem.Parse(doc.RootElement);
    }

    public async Task<DriveItem?> GetChildAsync(CloudAccount account, string? parentId, string name, CancellationToken ct)
    {
        using var r = await SendAsync(account, () => new HttpRequestMessage(HttpMethod.Get,
            $"{ItemUrl(parentId)}:/{Uri.EscapeDataString(name)}?$select={Select}"), ct).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.NotFound) return null;
        await CloudHttp.EnsureSuccessAsync(r, "Looking up a OneDrive item", ct).ConfigureAwait(false);
        using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
        return DriveItem.Parse(doc.RootElement);
    }

    public async IAsyncEnumerable<DriveItem> ListChildrenAsync(CloudAccount account, string? parentId, [EnumeratorCancellation] CancellationToken ct)
    {
        string? url = $"{ItemUrl(parentId)}/children?$select={Select}&$top=200";
        while (url is not null)
        {
            var current = url;
            using var r = await SendAsync(account, () => new HttpRequestMessage(HttpMethod.Get, current), ct).ConfigureAwait(false);
            await CloudHttp.EnsureSuccessAsync(r, "Listing OneDrive items", ct).ConfigureAwait(false);
            using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("value", out var items))
                foreach (var i in items.EnumerateArray()) yield return DriveItem.Parse(i);
            url = doc.RootElement.TryGetProperty("@odata.nextLink", out var next) ? next.GetString() : null;
            if (url is not null && !url.StartsWith(GraphBase + "/", StringComparison.OrdinalIgnoreCase))
                throw new StorageProviderException("Microsoft Graph returned an unexpected paging link.");
        }
    }

    public async Task<DriveItem> CreateFolderAsync(CloudAccount account, string? parentId, string name, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["name"] = name,
            ["folder"] = new JsonObject(),
            ["@microsoft.graph.conflictBehavior"] = "fail",
        }.ToJsonString();
        using var r = await SendAsync(account, () => Json(HttpMethod.Post, $"{ItemUrl(parentId)}/children", body), ct).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.Conflict)
            return await GetChildAsync(account, parentId, name, ct).ConfigureAwait(false)
                   ?? throw new StorageProviderException($"OneDrive reported that '{name}' exists but it could not be read.", 409);
        await CloudHttp.EnsureSuccessAsync(r, "Creating a OneDrive folder", ct).ConfigureAwait(false);
        using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
        return DriveItem.Parse(doc.RootElement);
    }

    public async Task<string> EnsureFolderPathAsync(CloudAccount account, string rootId, IReadOnlyList<string> segments, CancellationToken ct)
    {
        if (segments.Count == 0) return rootId;
        await _folderLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = rootId;
            foreach (var name in segments)
            {
                var existing = await GetChildAsync(account, current, name, ct).ConfigureAwait(false);
                if (existing is { IsFolder: false })
                    throw new StorageProviderException($"OneDrive contains a file named '{name}' where a folder is expected.");
                current = existing?.Id ?? (await CreateFolderAsync(account, current, name, ct).ConfigureAwait(false)).Id;
            }
            return current;
        }
        finally
        {
            _folderLock.Release();
        }
    }

    public async Task DeleteAsync(CloudAccount account, string id, CancellationToken ct)
    {
        using var r = await SendAsync(account, () => new HttpRequestMessage(HttpMethod.Delete, ItemUrl(id)), ct).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.NotFound) return;
        await CloudHttp.EnsureSuccessAsync(r, "Deleting a OneDrive item", ct).ConfigureAwait(false);
    }

    public async Task<StorageSpaceInfo> GetQuotaAsync(CloudAccount account, CancellationToken ct)
    {
        using var r = await SendAsync(account, () => new HttpRequestMessage(HttpMethod.Get, $"{GraphBase}/me/drive?$select=quota"), ct).ConfigureAwait(false);
        await CloudHttp.EnsureSuccessAsync(r, "Reading the OneDrive quota", ct).ConfigureAwait(false);
        using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
        long? total = null, used = null, remaining = null;
        if (doc.RootElement.TryGetProperty("quota", out var q))
        {
            if (q.TryGetProperty("total", out var t) && t.TryGetInt64(out var tv)) total = tv;
            if (q.TryGetProperty("used", out var u) && u.TryGetInt64(out var uv)) used = uv;
            if (q.TryGetProperty("remaining", out var rem) && rem.TryGetInt64(out var rv)) remaining = rv;
        }
        return new StorageSpaceInfo { Available = true, TotalBytes = total, UsedBytes = used, FreeBytes = remaining };
    }

    public async Task<string?> GetUserPrincipalNameAsync(CloudAccount account, CancellationToken ct)
    {
        using var r = await SendAsync(account, () => new HttpRequestMessage(HttpMethod.Get, $"{GraphBase}/me?$select=userPrincipalName,mail"), ct).ConfigureAwait(false);
        if (!r.IsSuccessStatusCode) return null;
        using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
        return doc.RootElement.TryGetProperty("userPrincipalName", out var upn) ? upn.GetString() : null;
    }
}
