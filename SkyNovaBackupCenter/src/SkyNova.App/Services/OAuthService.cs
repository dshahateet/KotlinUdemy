using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SkyNova.App.Services;

public sealed record OAuthResult(string RefreshToken, string? AccessToken, string? Email);

/// <summary>
/// Minimal desktop OAuth 2.0 authorization-code flow with PKCE (S256) and a loopback redirect on 127.0.0.1:{random port}.
/// The user supplies their own OAuth client id (and, for Google desktop clients, the client secret). Only the refresh
/// token leaves this class; it is handed to the service, which stores it protected.
/// </summary>
public sealed class OAuthService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public Task<OAuthResult> AuthorizeGoogleAsync(string clientId, string? clientSecret, CancellationToken ct)
        => RunAsync(
            "https://accounts.google.com/o/oauth2/v2/auth",
            "https://oauth2.googleapis.com/token",
            clientId, clientSecret,
            "https://www.googleapis.com/auth/drive.file openid email",
            new Dictionary<string, string> { ["access_type"] = "offline", ["prompt"] = "consent" },
            ct);

    public Task<OAuthResult> AuthorizeMicrosoftAsync(string clientId, string? tenant, CancellationToken ct)
    {
        var t = string.IsNullOrWhiteSpace(tenant) ? "common" : Uri.EscapeDataString(tenant.Trim());
        return RunAsync(
            $"https://login.microsoftonline.com/{t}/oauth2/v2.0/authorize",
            $"https://login.microsoftonline.com/{t}/oauth2/v2.0/token",
            clientId, null,
            "offline_access Files.ReadWrite User.Read",
            new Dictionary<string, string> { ["prompt"] = "select_account" },
            ct);
    }

    private static async Task<OAuthResult> RunAsync(string authorizeUrl, string tokenUrl, string clientId, string? clientSecret,
        string scope, Dictionary<string, string> extra, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(clientId)) throw new ArgumentException(Loc.T("OAuth.ClientIdRequired"));

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));
        var port = GetFreePort();
        var redirect = $"http://127.0.0.1:{port}/";

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirect);
        listener.Start();

        var query = new Dictionary<string, string>
        {
            ["client_id"] = clientId.Trim(),
            ["redirect_uri"] = redirect,
            ["response_type"] = "code",
            ["scope"] = scope,
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        };
        foreach (var kv in extra) query[kv.Key] = kv.Value;
        var url = authorizeUrl + "?" + string.Join("&", query.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        HttpListenerContext context;
        using (timeout.Token.Register(() => { try { listener.Stop(); } catch { } }))
        {
            try { context = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception) when (timeout.IsCancellationRequested) { throw new OperationCanceledException(Loc.T("OAuth.TimedOut")); }
        }

        var q = context.Request.QueryString;
        var error = q["error"];
        var code = q["code"];
        var returnedState = q["state"];
        var ok = error is null && !string.IsNullOrEmpty(code) && returnedState == state;
        await WriteBrowserResponseAsync(context, ok).ConfigureAwait(false);
        listener.Stop();

        if (error is not null) throw new InvalidOperationException(Loc.F("OAuth.ProviderError", error + " " + q["error_description"]));
        if (returnedState != state) throw new InvalidOperationException(Loc.T("OAuth.StateMismatch"));
        if (string.IsNullOrEmpty(code)) throw new InvalidOperationException(Loc.T("OAuth.NoCode"));

        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId.Trim(),
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirect,
            ["code_verifier"] = verifier,
        };
        if (!string.IsNullOrWhiteSpace(clientSecret)) form["client_secret"] = clientSecret.Trim();
        using var resp = await Http.PostAsync(tokenUrl, new FormUrlEncodedContent(form), ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(Loc.F("OAuth.TokenFailed", (int)resp.StatusCode, Trim(body)));

        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        var refresh = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        if (string.IsNullOrEmpty(refresh)) throw new InvalidOperationException(Loc.T("OAuth.NoRefreshToken"));
        var access = root.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        string? email = null;
        if (root.TryGetProperty("id_token", out var idt) && idt.GetString() is { } idToken) email = ReadEmailClaim(idToken);
        return new OAuthResult(refresh, access, email);
    }

    private static async Task WriteBrowserResponseAsync(HttpListenerContext context, bool ok)
    {
        var title = ok ? "SkyNova Backup Center – account connected" : "SkyNova Backup Center – sign-in failed";
        var text = ok ? "You can close this tab and return to SkyNova Backup Center." : "Return to SkyNova Backup Center for details.";
        var html = $"<!doctype html><html><head><meta charset=\"utf-8\"><title>{WebUtility.HtmlEncode(title)}</title></head>" +
                   $"<body style=\"font-family:Segoe UI,sans-serif;padding:48px\"><h2>{WebUtility.HtmlEncode(title)}</h2><p>{WebUtility.HtmlEncode(text)}</p></body></html>";
        var bytes = Encoding.UTF8.GetBytes(html);
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        context.Response.Close();
    }

    private static string? ReadEmailClaim(string jwt)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (doc.RootElement.TryGetProperty("email", out var e)) return e.GetString();
            if (doc.RootElement.TryGetProperty("preferred_username", out var u)) return u.GetString();
        }
        catch
        {
            // the email is informational only
        }
        return null;
    }

    private static int GetFreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Trim(string s) => s.Length > 400 ? s[..400] + "…" : s;
}
