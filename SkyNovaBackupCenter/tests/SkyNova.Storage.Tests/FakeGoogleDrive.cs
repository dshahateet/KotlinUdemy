using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;

namespace SkyNova.Storage.Tests;

/// <summary>In-memory simulation of the Google OAuth token endpoint and the Drive v3 REST API subset used by the provider.</summary>
internal sealed partial class FakeGoogleDrive : HttpMessageHandler
{
    public sealed class Item
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string Parent { get; init; }
        public bool IsFolder { get; init; }
        public byte[] Data { get; set; } = [];
        public string? Sha256Override { get; set; }
    }

    public sealed class Session
    {
        public required string Name { get; init; }
        public required string Parent { get; init; }
        public long Total { get; init; }
        public MemoryStream Data { get; } = new();
        public bool Expired { get; set; }
    }

    private int _nextId;
    public Dictionary<string, Item> Items { get; } = new();
    public Dictionary<string, Session> Sessions { get; } = new();
    public List<string> Log { get; } = new();
    public HashSet<string> ValidTokens { get; } = new();
    public int TokenCalls { get; private set; }
    public string? TokenError { get; set; }
    public bool ReportSha256 { get; set; } = true;
    public bool CorruptMd5 { get; set; }
    /// <summary>Return a response to short-circuit a request (fault injection).</summary>
    public Func<HttpRequestMessage, int, HttpResponseMessage?>? Intercept { get; set; }
    public List<(long From, long To)> ChunkRanges { get; } = new();
    public int StatusQueries { get; private set; }
    private int _requestNo;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        lock (this)
        {
            _requestNo++;
            Log.Add($"{request.Method} {uri.AbsolutePath}{uri.Query}");
            var injected = Intercept?.Invoke(request, _requestNo);
            if (injected is not null) return injected;
            return Handle(request, uri, body);
        }
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, Uri uri, byte[] body)
    {
        if (uri.Host == "oauth2.googleapis.com" && uri.AbsolutePath == "/token")
        {
            TokenCalls++;
            var form = HttpUtility.ParseQueryString(Encoding.UTF8.GetString(body));
            if (TokenError is not null) return JsonResponse(HttpStatusCode.BadRequest, new JsonObject { ["error"] = TokenError, ["error_description"] = "Token has been expired or revoked." });
            if (form["grant_type"] != "refresh_token" || form["refresh_token"] != "google-refresh") return JsonResponse(HttpStatusCode.BadRequest, new JsonObject { ["error"] = "invalid_request" });
            var token = $"g-at-{TokenCalls}";
            ValidTokens.Add(token);
            return JsonResponse(HttpStatusCode.OK, new JsonObject { ["access_token"] = token, ["expires_in"] = 3599, ["token_type"] = "Bearer" });
        }

        if (uri.Host != "www.googleapis.com") return new HttpResponseMessage(HttpStatusCode.BadGateway);
        if (request.Headers.Authorization is not { Scheme: "Bearer" } auth || !ValidTokens.Contains(auth.Parameter!))
            return JsonResponse(HttpStatusCode.Unauthorized, new JsonObject { ["error"] = new JsonObject { ["code"] = 401, ["message"] = "Invalid Credentials" } });

        var q = HttpUtility.ParseQueryString(uri.Query);
        var path = uri.AbsolutePath;

        if (path == "/upload/drive/v3/files" && request.Method == HttpMethod.Post && q["uploadType"] == "resumable")
        {
            var meta = JsonNode.Parse(body)!;
            Assert.Equal("1", meta["appProperties"]!["skynova"]!.GetValue<string>());
            var total = long.Parse(request.Headers.GetValues("X-Upload-Content-Length").Single());
            var id = $"s{++_nextId}";
            Sessions[id] = new Session { Name = meta["name"]!.GetValue<string>(), Parent = meta["parents"]![0]!.GetValue<string>(), Total = total };
            var r = new HttpResponseMessage(HttpStatusCode.OK);
            r.Headers.Location = new Uri($"https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id={id}");
            return r;
        }

        if (path == "/upload/drive/v3/files" && request.Method == HttpMethod.Put && q["upload_id"] is { } sid)
        {
            if (!Sessions.TryGetValue(sid, out var s) || s.Expired) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var range = request.Content!.Headers.ContentRange!;
            if (range.From is null) StatusQueries++;
            if (range.From is { } from)
            {
                Assert.True(from <= s.Data.Length, "chunk must not leave a gap");
                Assert.Equal(range.To!.Value - from + 1, body.Length);
                ChunkRanges.Add((from, range.To.Value));
                s.Data.SetLength(from);
                s.Data.Position = from;
                s.Data.Write(body);
            }
            if (s.Data.Length == s.Total)
            {
                var item = new Item { Id = $"f{++_nextId}", Name = s.Name, Parent = s.Parent, Data = s.Data.ToArray() };
                Items[item.Id] = item;
                Sessions.Remove(sid);
                CompletedSessions[sid] = item;
                return JsonResponse(HttpStatusCode.OK, ToJson(item));
            }
            var resp = new HttpResponseMessage((HttpStatusCode)308);
            if (s.Data.Length > 0) resp.Headers.TryAddWithoutValidation("Range", $"bytes=0-{s.Data.Length - 1}");
            return resp;
        }

        if (path == "/drive/v3/files" && request.Method == HttpMethod.Get)
        {
            var matches = Query(q["q"]!).ToList();
            return JsonResponse(HttpStatusCode.OK, new JsonObject { ["files"] = new JsonArray(matches.Select(i => (JsonNode)ToJson(i)).ToArray()) });
        }

        if (path == "/drive/v3/files" && request.Method == HttpMethod.Post)
        {
            var meta = JsonNode.Parse(body)!;
            var item = new Item
            {
                Id = $"d{++_nextId}", Name = meta["name"]!.GetValue<string>(), Parent = meta["parents"]![0]!.GetValue<string>(),
                IsFolder = meta["mimeType"]?.GetValue<string>() == "application/vnd.google-apps.folder",
            };
            Items[item.Id] = item;
            return JsonResponse(HttpStatusCode.OK, ToJson(item));
        }

        if (path.StartsWith("/drive/v3/files/", StringComparison.Ordinal))
        {
            var id = Uri.UnescapeDataString(path["/drive/v3/files/".Length..]);
            if (!Items.TryGetValue(id, out var item)) return JsonResponse(HttpStatusCode.NotFound, new JsonObject { ["error"] = new JsonObject { ["code"] = 404, ["message"] = "File not found" } });
            if (request.Method == HttpMethod.Delete) { Items.Remove(id); return new HttpResponseMessage(HttpStatusCode.NoContent); }
            if (q["alt"] == "media")
            {
                var from = request.Headers.Range?.Ranges.First().From ?? 0;
                var r = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new ByteArrayContent(item.Data[(int)from..]) };
                return r;
            }
            return JsonResponse(HttpStatusCode.OK, ToJson(item));
        }

        if (path == "/drive/v3/about")
            return JsonResponse(HttpStatusCode.OK, new JsonObject
            {
                ["storageQuota"] = new JsonObject { ["limit"] = "16106127360", ["usage"] = "1073741824" },
                ["user"] = new JsonObject { ["emailAddress"] = "backup@example.com" },
            });

        return new HttpResponseMessage(HttpStatusCode.NotImplemented);
    }

    public Dictionary<string, Item> CompletedSessions { get; } = new();

    public Item AddFolder(string name, string parent)
    {
        var item = new Item { Id = $"d{++_nextId}", Name = name, Parent = parent, IsFolder = true };
        Items[item.Id] = item;
        return item;
    }

    public Item AddFile(string name, string parent, byte[] data)
    {
        var item = new Item { Id = $"f{++_nextId}", Name = name, Parent = parent, Data = data };
        Items[item.Id] = item;
        return item;
    }

    private IEnumerable<Item> Query(string q)
    {
        var parent = ParentRegex().Match(q);
        var name = NameRegex().Match(q);
        var mime = MimeRegex().Match(q);
        foreach (var i in Items.Values)
        {
            if (parent.Success && i.Parent != Unescape(parent.Groups[1].Value)) continue;
            if (name.Success && i.Name != Unescape(name.Groups[1].Value)) continue;
            if (mime.Success)
            {
                var isFolderQuery = mime.Groups[2].Value == "application/vnd.google-apps.folder";
                var wantsFolder = mime.Groups[1].Value == "=" ? isFolderQuery : !isFolderQuery;
                if (i.IsFolder != wantsFolder) continue;
            }
            yield return i;
        }
    }

    private static string Unescape(string s) => Regex.Replace(s, @"\\(.)", "$1");

    [GeneratedRegex(@"'((?:[^'\\]|\\.)*)' in parents")] private static partial Regex ParentRegex();
    [GeneratedRegex(@"name = '((?:[^'\\]|\\.)*)'")] private static partial Regex NameRegex();
    [GeneratedRegex(@"mimeType (=|!=) '([^']*)'")] private static partial Regex MimeRegex();

    private JsonObject ToJson(Item i)
    {
        var o = new JsonObject
        {
            ["id"] = i.Id, ["name"] = i.Name,
            ["mimeType"] = i.IsFolder ? "application/vnd.google-apps.folder" : "application/octet-stream",
            ["modifiedTime"] = "2026-12-01T10:00:00.000Z",
        };
        if (!i.IsFolder)
        {
            o["size"] = i.Data.Length.ToString();
            o["md5Checksum"] = CorruptMd5 ? new string('0', 32) : Convert.ToHexStringLower(MD5.HashData(i.Data));
            if (ReportSha256) o["sha256Checksum"] = i.Sha256Override ?? Convert.ToHexStringLower(SHA256.HashData(i.Data));
        }
        return o;
    }

    public static HttpResponseMessage JsonResponse(HttpStatusCode code, JsonNode json)
        => new(code) { Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json") };
}
