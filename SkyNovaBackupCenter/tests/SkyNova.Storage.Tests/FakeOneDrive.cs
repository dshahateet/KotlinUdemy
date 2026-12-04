using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;

namespace SkyNova.Storage.Tests;

/// <summary>In-memory simulation of the Microsoft identity token endpoint (with refresh-token rotation) and the Graph drive API subset.</summary>
internal sealed class FakeOneDrive : HttpMessageHandler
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
        public long? Total { get; set; }
        public MemoryStream Data { get; } = new();
        public bool Expired { get; set; }
    }

    private int _next;
    private int _requestNo;
    public Dictionary<string, Item> Items { get; } = new() { ["root"] = new Item { Id = "root", Name = "root", Parent = "", IsFolder = true } };
    public Dictionary<string, Session> Sessions { get; } = new();
    public List<string> Log { get; } = new();
    public List<string> AuthViolations { get; } = new();
    public HashSet<string> ValidTokens { get; } = new();
    public string CurrentRefreshToken { get; set; } = "ms-refresh-1";
    public string? TokenError { get; set; }
    public int TokenCalls { get; private set; }
    public int StatusQueries { get; private set; }
    public int SessionsCreated { get; private set; }
    public bool Business { get; set; }
    public bool OmitHashes { get; set; }
    public List<(long From, long To)> FragmentRanges { get; } = new();
    public Func<HttpRequestMessage, int, HttpResponseMessage?>? Intercept { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        lock (this)
        {
            _requestNo++;
            Log.Add($"{request.Method} {request.RequestUri}");
            var injected = Intercept?.Invoke(request, _requestNo);
            if (injected is not null) return injected;
            return Handle(request, request.RequestUri!, body);
        }
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, Uri uri, byte[] body)
    {
        if (uri.Host == "login.microsoftonline.com" && uri.AbsolutePath.EndsWith("/oauth2/v2.0/token", StringComparison.Ordinal))
        {
            TokenCalls++;
            var form = HttpUtility.ParseQueryString(Encoding.UTF8.GetString(body));
            if (TokenError is not null)
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.BadRequest, new JsonObject { ["error"] = TokenError, ["error_description"] = "AADSTS70000: The provided grant has expired." });
            if (form["refresh_token"] != CurrentRefreshToken || form["scope"] != "offline_access Files.ReadWrite User.Read")
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.BadRequest, new JsonObject { ["error"] = "invalid_grant" });
            CurrentRefreshToken = $"ms-refresh-{TokenCalls + 1}"; // rotation
            var token = $"ms-at-{TokenCalls}";
            ValidTokens.Add(token);
            return FakeGoogleDrive.JsonResponse(HttpStatusCode.OK, new JsonObject
            {
                ["access_token"] = token, ["refresh_token"] = CurrentRefreshToken, ["expires_in"] = 3600, ["token_type"] = "Bearer",
            });
        }

        if (uri.Host == "upload.fake")
        {
            if (request.Headers.Authorization is not null) AuthViolations.Add(uri.ToString());
            var sid = uri.AbsolutePath.TrimStart('/');
            if (!Sessions.TryGetValue(sid, out var s) || s.Expired)
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.NotFound, new JsonObject { ["error"] = new JsonObject { ["code"] = "itemNotFound" } });
            if (request.Method == HttpMethod.Get)
            {
                StatusQueries++;
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.OK, new JsonObject { ["nextExpectedRanges"] = new JsonArray($"{s.Data.Length}-") });
            }
            var range = request.Content!.Headers.ContentRange!;
            if (range.From != s.Data.Length)
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.RequestedRangeNotSatisfiable, new JsonObject { ["error"] = new JsonObject { ["code"] = "invalidRange" } });
            s.Total ??= range.Length; // Graph learns the size from the first fragment
            Assert.Equal(s.Total, range.Length);
            Assert.Equal(range.To!.Value - range.From!.Value + 1, body.Length);
            FragmentRanges.Add((range.From.Value, range.To.Value));
            s.Data.Write(body);
            if (s.Data.Length < s.Total)
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.Accepted, new JsonObject { ["nextExpectedRanges"] = new JsonArray($"{s.Data.Length}-") });
            if (Items.Values.Any(i => i.Parent == s.Parent && i.Name == s.Name))
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.Conflict, new JsonObject { ["error"] = new JsonObject { ["code"] = "nameAlreadyExists" } });
            var item = new Item { Id = $"I{++_next}", Name = s.Name, Parent = s.Parent, Data = s.Data.ToArray() };
            Items[item.Id] = item;
            Sessions.Remove(sid);
            return FakeGoogleDrive.JsonResponse(HttpStatusCode.Created, ToJson(item));
        }

        if (uri.Host == "download.fake")
        {
            if (request.Headers.Authorization is not null) AuthViolations.Add(uri.ToString());
            var item = Items[uri.AbsolutePath.TrimStart('/')];
            var from = request.Headers.Range?.Ranges.First().From ?? 0;
            return new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new ByteArrayContent(item.Data[(int)from..]) };
        }

        if (uri.Host != "graph.microsoft.com") return new HttpResponseMessage(HttpStatusCode.BadGateway);
        if (request.Headers.Authorization is not { Scheme: "Bearer" } auth || !ValidTokens.Contains(auth.Parameter!))
            return FakeGoogleDrive.JsonResponse(HttpStatusCode.Unauthorized, new JsonObject { ["error"] = new JsonObject { ["code"] = "InvalidAuthenticationToken" } });

        var path = uri.AbsolutePath;
        if (path == "/v1.0/me/drive")
            return FakeGoogleDrive.JsonResponse(HttpStatusCode.OK, new JsonObject { ["quota"] = new JsonObject { ["total"] = 5368709120L, ["used"] = 1024L, ["remaining"] = 5368708096L } });
        if (path == "/v1.0/me")
            return FakeGoogleDrive.JsonResponse(HttpStatusCode.OK, new JsonObject { ["userPrincipalName"] = "backup@contoso.com" });

        const string prefix = "/v1.0/me/drive/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        var rest = path[prefix.Length..];
        string id;
        if (rest.StartsWith("root", StringComparison.Ordinal)) { id = "root"; rest = rest[4..]; }
        else if (rest.StartsWith("items/", StringComparison.Ordinal))
        {
            rest = rest[6..];
            var end = rest.IndexOfAny([':', '/']);
            id = Uri.UnescapeDataString(end < 0 ? rest : rest[..end]);
            rest = end < 0 ? "" : rest[end..];
        }
        else return new HttpResponseMessage(HttpStatusCode.NotImplemented);

        string? childName = null;
        if (rest.StartsWith(":/", StringComparison.Ordinal))
        {
            rest = rest[2..];
            var end = rest.IndexOf(':');
            childName = Uri.UnescapeDataString(end < 0 ? rest : rest[..end]);
            rest = end < 0 ? "" : rest[(end + 1)..];
        }

        if (!Items.TryGetValue(id, out var target)) return NotFound();

        if (childName is not null && rest == "/createUploadSession" && request.Method == HttpMethod.Post)
        {
            var json = JsonNode.Parse(body)!;
            Assert.Equal("fail", json["item"]!["@microsoft.graph.conflictBehavior"]!.GetValue<string>());
            if (Items.Values.Any(i => i.Parent == id && i.Name == childName))
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.Conflict, new JsonObject { ["error"] = new JsonObject { ["code"] = "nameAlreadyExists" } });
            var sid = $"S{++_next}";
            SessionsCreated++;
            Sessions[sid] = new Session { Name = childName, Parent = id };
            return FakeGoogleDrive.JsonResponse(HttpStatusCode.OK, new JsonObject { ["uploadUrl"] = $"https://upload.fake/{sid}", ["nextExpectedRanges"] = new JsonArray("0-") });
        }

        if (childName is not null)
        {
            if (rest == "/content" && request.Method == HttpMethod.Put)
            {
                var item = new Item { Id = $"I{++_next}", Name = childName, Parent = id, Data = body };
                Items[item.Id] = item;
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.Created, ToJson(item));
            }
            var child = Items.Values.FirstOrDefault(i => i.Parent == id && i.Name == childName);
            return child is null ? NotFound() : FakeGoogleDrive.JsonResponse(HttpStatusCode.OK, ToJson(child));
        }

        switch (rest)
        {
            case "" when request.Method == HttpMethod.Get:
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.OK, ToJson(target));
            case "" when request.Method == HttpMethod.Delete:
                Items.Remove(id);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            case "/children" when request.Method == HttpMethod.Post:
            {
                var json = JsonNode.Parse(body)!;
                var name = json["name"]!.GetValue<string>();
                if (Items.Values.Any(i => i.Parent == id && i.Name == name))
                    return FakeGoogleDrive.JsonResponse(HttpStatusCode.Conflict, new JsonObject { ["error"] = new JsonObject { ["code"] = "nameAlreadyExists" } });
                var folder = new Item { Id = $"F{++_next}", Name = name, Parent = id, IsFolder = true };
                Items[folder.Id] = folder;
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.Created, ToJson(folder));
            }
            case "/children" when request.Method == HttpMethod.Get:
            {
                // Page size 2 to exercise @odata.nextLink paging.
                var skip = int.TryParse(HttpUtility.ParseQueryString(uri.Query)["$skiptoken"], out var sk) ? sk : 0;
                var children = Items.Values.Where(i => i.Parent == id).OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
                var page = children.Skip(skip).Take(2).Select(i => (JsonNode)ToJson(i)).ToArray();
                var o = new JsonObject { ["value"] = new JsonArray(page) };
                if (skip + 2 < children.Count) o["@odata.nextLink"] = $"https://graph.microsoft.com{path}?$skiptoken={skip + 2}";
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.OK, o);
            }
            case "/content" when request.Method == HttpMethod.Get:
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri($"https://download.fake/{id}");
                return r;
            }
        }
        return new HttpResponseMessage(HttpStatusCode.NotImplemented);
    }

    private static HttpResponseMessage NotFound()
        => FakeGoogleDrive.JsonResponse(HttpStatusCode.NotFound, new JsonObject { ["error"] = new JsonObject { ["code"] = "itemNotFound" } });

    public Item AddFolder(string name, string parent)
    {
        var f = new Item { Id = $"F{++_next}", Name = name, Parent = parent, IsFolder = true };
        Items[f.Id] = f;
        return f;
    }

    public Item AddFile(string name, string parent, byte[] data)
    {
        var f = new Item { Id = $"I{++_next}", Name = name, Parent = parent, Data = data };
        Items[f.Id] = f;
        return f;
    }

    private JsonObject ToJson(Item i)
    {
        var o = new JsonObject { ["id"] = i.Id, ["name"] = i.Name, ["lastModifiedDateTime"] = "2026-12-01T10:00:00Z" };
        if (i.IsFolder) o["folder"] = new JsonObject { ["childCount"] = 0 };
        else
        {
            o["size"] = i.Data.Length;
            var hashes = new JsonObject();
            if (!OmitHashes)
            {
                hashes["quickXorHash"] = QuickXorHash.HashToBase64(i.Data);
                if (Business) hashes["sha256Hash"] = i.Sha256Override ?? Convert.ToHexString(SHA256.HashData(i.Data)); // Graph uses upper-case hex
            }
            o["file"] = new JsonObject { ["hashes"] = hashes };
        }
        return o;
    }
}
