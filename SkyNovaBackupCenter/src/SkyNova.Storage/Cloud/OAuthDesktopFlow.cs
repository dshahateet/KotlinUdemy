using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SkyNova.Storage.Cloud;

/// <summary>Outcome of an interactive authorization. Store <see cref="RefreshToken"/> in the secret store; never log it.</summary>
public sealed record OAuthAuthorizationResult(string RefreshToken, string? AccountEmail, string? AccessToken, DateTimeOffset? AccessTokenExpiresUtc, string? Scope);

/// <summary>
/// Interactive OAuth 2.0 authorization-code flow with PKCE (S256) and a loopback redirect (http://127.0.0.1:{port}/), for the WPF app
/// running in the interactive user session. The caller supplies an <c>Action&lt;Uri&gt;</c> that opens the system browser.
/// The <c>state</c> parameter is validated; the flow honors a timeout and cancellation.
/// </summary>
public sealed class OAuthDesktopFlow(IHttpClientFactory httpFactory, ILogger<OAuthDesktopFlow>? logger = null)
{
    public const string GoogleAuthorizeEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string GoogleScopes = "https://www.googleapis.com/auth/drive.file openid email";
    public const string GoogleUserInfoEndpoint = "https://openidconnect.googleapis.com/v1/userinfo";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Default time allowed for the user to complete the browser sign-in.</summary>
    public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromMinutes(5);

    /// <summary>Authorizes a Google account (scope drive.file + openid email, access_type=offline, prompt=consent).</summary>
    public async Task<OAuthAuthorizationResult> AuthorizeGoogleAsync(string clientId, string? clientSecret, Action<Uri> openBrowser,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var (code, redirect, verifier) = await RunBrowserFlowAsync(r =>
            BuildGoogleAuthorizationUri(clientId, r.redirect, PkceChallenge(r.verifier), r.state), openBrowser, timeout, ct).ConfigureAwait(false);

        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"), new("code", code), new("client_id", clientId),
            new("redirect_uri", redirect), new("code_verifier", verifier),
        };
        if (!string.IsNullOrEmpty(clientSecret)) form.Add(new("client_secret", clientSecret));
        using var doc = await ExchangeAsync(GoogleTokenProvider.TokenEndpoint, form, ct).ConfigureAwait(false);
        var (refresh, access, expires, scope) = ReadTokens(doc);

        var email = doc.RootElement.TryGetProperty("id_token", out var idt) ? ReadJwtClaim(idt.GetString(), "email") : null;
        if (email is null && access is not null)
            email = await GetJsonStringAsync(new Uri(GoogleUserInfoEndpoint), access, "email", ct).ConfigureAwait(false);
        return new OAuthAuthorizationResult(refresh, email, access, expires, scope);
    }

    /// <summary>Authorizes a Microsoft account. <paramref name="tenant"/>: "consumers", "organizations", "common" or a tenant id.</summary>
    public async Task<OAuthAuthorizationResult> AuthorizeMicrosoftAsync(string clientId, string tenant, Action<Uri> openBrowser,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var (code, redirect, verifier) = await RunBrowserFlowAsync(r =>
            BuildMicrosoftAuthorizationUri(clientId, tenant, r.redirect, PkceChallenge(r.verifier), r.state), openBrowser, timeout, ct).ConfigureAwait(false);

        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"), new("code", code), new("client_id", clientId),
            new("redirect_uri", redirect), new("code_verifier", verifier), new("scope", MicrosoftTokenProvider.Scopes),
        };
        using var doc = await ExchangeAsync(MicrosoftTokenProvider.GetTokenEndpoint(tenant), form, ct).ConfigureAwait(false);
        var (refresh, access, expires, scope) = ReadTokens(doc);
        var upn = access is null ? null
            : await GetJsonStringAsync(new Uri("https://graph.microsoft.com/v1.0/me?$select=userPrincipalName"), access, "userPrincipalName", ct).ConfigureAwait(false);
        return new OAuthAuthorizationResult(refresh, upn, access, expires, scope);
    }

    // ------------------------------------------------------------------ URL builders

    public static Uri BuildGoogleAuthorizationUri(string clientId, string redirectUri, string codeChallenge, string state)
        => new(GoogleAuthorizeEndpoint + Query(
            ("client_id", clientId), ("redirect_uri", redirectUri), ("response_type", "code"), ("scope", GoogleScopes),
            ("code_challenge", codeChallenge), ("code_challenge_method", "S256"), ("state", state),
            ("access_type", "offline"), ("prompt", "consent")));

    public static Uri BuildMicrosoftAuthorizationUri(string clientId, string tenant, string redirectUri, string codeChallenge, string state)
        => new($"https://login.microsoftonline.com/{Uri.EscapeDataString(string.IsNullOrWhiteSpace(tenant) ? "common" : tenant)}/oauth2/v2.0/authorize" + Query(
            ("client_id", clientId), ("redirect_uri", redirectUri), ("response_type", "code"), ("response_mode", "query"),
            ("scope", MicrosoftTokenProvider.Scopes), ("code_challenge", codeChallenge), ("code_challenge_method", "S256"),
            ("state", state), ("prompt", "select_account")));

    /// <summary>Base64url(SHA-256(verifier)).</summary>
    public static string PkceChallenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    // ------------------------------------------------------------------ loopback flow

    private async Task<(string Code, string Redirect, string Verifier)> RunBrowserFlowAsync(
        Func<(string redirect, string verifier, string state), Uri> buildUri, Action<Uri> openBrowser, TimeSpan? timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(openBrowser);
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var state = Base64Url(RandomNumberGenerator.GetBytes(24));
        var port = GetFreeLoopbackPort();
        var redirect = $"http://127.0.0.1:{port}/";

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirect);
        listener.Start();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? DefaultTimeout);
        await using var stopOnCancel = cts.Token.Register(() => { try { listener.Stop(); } catch (ObjectDisposedException) { } });

        openBrowser(buildUri((redirect, verifier, state)));

        try
        {
            while (true)
            {
                var context = await listener.GetContextAsync().WaitAsync(cts.Token).ConfigureAwait(false);
                var query = context.Request.QueryString;
                if (context.Request.Url?.AbsolutePath != "/" || (query["code"] is null && query["error"] is null))
                {
                    context.Response.StatusCode = 404;
                    context.Response.Close();
                    continue; // favicon and other noise
                }

                if (!string.Equals(query["state"], state, StringComparison.Ordinal))
                {
                    await RespondAsync(context, false, "The sign-in response was not issued for this request (state mismatch).").ConfigureAwait(false);
                    throw new InvalidOperationException("OAuth state mismatch: the authorization response was rejected.");
                }

                if (query["error"] is { } error)
                {
                    await RespondAsync(context, false, "Sign-in was cancelled or denied.").ConfigureAwait(false);
                    throw new InvalidOperationException($"Authorization was not granted ({error}).");
                }

                await RespondAsync(context, true, "SkyNova Backup Center is now authorized. You can close this window.").ConfigureAwait(false);
                return (query["code"]!, redirect, verifier);
            }
        }
        catch (Exception ex) when ((ex is OperationCanceledException || ex is HttpListenerException || ex is ObjectDisposedException) && !ct.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw new TimeoutException("The browser sign-in was not completed in time.");
        }
    }

    private static async Task RespondAsync(HttpListenerContext context, bool success, string message)
    {
        var html = $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>SkyNova Backup Center</title></head>" +
                   $"<body style=\"font-family:Segoe UI,sans-serif;margin:3em\"><h2>{(success ? "Authorization complete" : "Authorization failed")}</h2>" +
                   $"<p>{WebUtility.HtmlEncode(message)}</p></body></html>";
        var bytes = Encoding.UTF8.GetBytes(html);
        context.Response.StatusCode = success ? 200 : 400;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        context.Response.Close();
    }

    private static int GetFreeLoopbackPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    // ------------------------------------------------------------------ token exchange

    private async Task<JsonDocument> ExchangeAsync(Uri endpoint, IEnumerable<KeyValuePair<string, string>> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(form) };
        using var r = await CloudHttp.SendAsync(httpFactory.CreateClient(StorageHttpClientNames.Cloud), req, HttpCompletionOption.ResponseContentRead,
            TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        if (!r.IsSuccessStatusCode)
        {
            var (error, description) = await CloudHttp.ReadErrorAsync(r, ct).ConfigureAwait(false);
            _logger.LogWarning("OAuth code exchange failed: HTTP {Status} {Error}", (int)r.StatusCode, error);
            throw new StorageProviderException($"The authorization code could not be exchanged: {error ?? ((int)r.StatusCode).ToString()}" +
                                               (description is null ? "" : $" — {description}"), (int)r.StatusCode, error);
        }
        return await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
    }

    private static (string Refresh, string? Access, DateTimeOffset? Expires, string? Scope) ReadTokens(JsonDocument doc)
    {
        var root = doc.RootElement;
        var refresh = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        if (string.IsNullOrEmpty(refresh))
            throw new StorageProviderException("The provider did not return a refresh token (offline access was not granted).");
        var access = root.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        DateTimeOffset? expires = root.TryGetProperty("expires_in", out var ei) && ei.TryGetInt32(out var s) ? DateTimeOffset.UtcNow.AddSeconds(s) : null;
        var scope = root.TryGetProperty("scope", out var sc) ? sc.GetString() : null;
        return (refresh, access, expires, scope);
    }

    private async Task<string?> GetJsonStringAsync(Uri url, string accessToken, string property, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            using var r = await CloudHttp.SendAsync(httpFactory.CreateClient(StorageHttpClientNames.Cloud), req, HttpCompletionOption.ResponseContentRead,
                TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            if (!r.IsSuccessStatusCode) return null;
            using var doc = await CloudHttp.ReadJsonAsync(r, ct).ConfigureAwait(false);
            return doc.RootElement.TryGetProperty(property, out var p) ? p.GetString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads a claim from a JWT payload without signature validation (the token came directly from the token endpoint over TLS).</summary>
    internal static string? ReadJwtClaim(string? jwt, string claim)
    {
        if (string.IsNullOrEmpty(jwt)) return null;
        var parts = jwt.Split('.');
        if (parts.Length < 2) return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            return doc.RootElement.TryGetProperty(claim, out var v) ? v.GetString() : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Query(params (string Key, string Value)[] items)
        => "?" + string.Join('&', items.Select(i => $"{Uri.EscapeDataString(i.Key)}={Uri.EscapeDataString(i.Value)}"));
}
