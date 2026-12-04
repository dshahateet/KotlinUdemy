using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Storage.Cloud;

/// <summary>Supplies OAuth access tokens for a cloud account (refresh-token grant, in-memory cache until expiry - 60 s).</summary>
public interface ICloudTokenProvider
{
    /// <summary>Returns a valid access token. Throws <see cref="CloudAuthExpiredException"/> when the stored grant is no longer valid.</summary>
    Task<string> GetAccessTokenAsync(CloudAccount account, CancellationToken ct);

    /// <summary>Drops the cached access token (e.g. after a 401).</summary>
    void Invalidate(Guid accountId);
}

/// <summary>Shared refresh-token logic. Refreshes are serialized per account (important for rotating refresh tokens).</summary>
public abstract class OAuthRefreshTokenProvider : ICloudTokenProvider
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly ConcurrentDictionary<Guid, (string Token, DateTimeOffset ExpiresUtc)> _cache = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();
    private readonly RetryPolicy _retry;

    protected OAuthRefreshTokenProvider(IHttpClientFactory httpFactory, ISecretStore secrets, ILogger? logger, TimeProvider? time, RetryPolicy? retry)
    {
        _httpFactory = httpFactory;
        Secrets = secrets;
        Logger = logger ?? NullLogger.Instance;
        Time = time ?? TimeProvider.System;
        _retry = retry ?? RetryPolicy.Default;
    }

    protected ISecretStore Secrets { get; }
    protected ILogger Logger { get; }
    protected TimeProvider Time { get; }
    protected abstract DestinationKind Provider { get; }
    protected abstract string ProviderName { get; }
    protected abstract Uri GetTokenEndpoint(CloudAccount account);
    protected abstract IEnumerable<KeyValuePair<string, string>> GetRefreshForm(CloudAccount account, string refreshToken, string? clientSecret);
    /// <summary>OAuth error codes meaning the grant is dead and the user must re-authorize.</summary>
    protected virtual bool IsAuthExpiredError(string? error) => error is "invalid_grant";

    public void Invalidate(Guid accountId) => _cache.TryRemove(accountId, out _);

    public async Task<string> GetAccessTokenAsync(CloudAccount account, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (TryGetCached(account.Id, out var cached)) return cached;

        var gate = _locks.GetOrAdd(account.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryGetCached(account.Id, out cached)) return cached;
            var (token, expiresIn) = await TransferRetry.ExecuteAsync(c => RefreshAsync(account, c), _retry, ct).ConfigureAwait(false);
            var expires = Time.GetUtcNow() + expiresIn - TimeSpan.FromSeconds(60);
            _cache[account.Id] = (token, expires);
            return token;
        }
        finally
        {
            gate.Release();
        }
    }

    private bool TryGetCached(Guid id, out string token)
    {
        if (_cache.TryGetValue(id, out var e) && e.ExpiresUtc > Time.GetUtcNow())
        {
            token = e.Token;
            return true;
        }
        token = "";
        return false;
    }

    private async Task<(string Token, TimeSpan ExpiresIn)> RefreshAsync(CloudAccount account, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(account.TokenSecretRef))
            throw Expired(account, "has no stored authorization");
        var refreshToken = await Secrets.GetAsync(account.TokenSecretRef, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(refreshToken))
            throw Expired(account, "has no stored authorization");
        var clientSecret = string.IsNullOrWhiteSpace(account.ClientSecretRef) ? null : await Secrets.GetAsync(account.ClientSecretRef, ct).ConfigureAwait(false);

        using var request = new HttpRequestMessage(HttpMethod.Post, GetTokenEndpoint(account))
        {
            Content = new FormUrlEncodedContent(GetRefreshForm(account, refreshToken, clientSecret)),
        };
        using var response = await CloudHttp.SendAsync(_httpFactory.CreateClient(StorageHttpClientNames.Cloud), request,
            HttpCompletionOption.ResponseContentRead, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);

        if (TransferRetry.IsTransientStatus(response.StatusCode))
            throw new TransientHttpException($"{ProviderName} token endpoint returned HTTP {(int)response.StatusCode}.", (int)response.StatusCode, TransferRetry.GetRetryAfter(response));

        if (!response.IsSuccessStatusCode)
        {
            var (error, description) = await CloudHttp.ReadErrorAsync(response, ct).ConfigureAwait(false);
            if (IsAuthExpiredError(error))
                throw Expired(account, $"was revoked or has expired ({error})");
            throw new StorageProviderException(
                $"{ProviderName} rejected the token refresh for account '{account.DisplayName}': HTTP {(int)response.StatusCode} {error}" +
                (description is null ? "" : $" — {description}"), (int)response.StatusCode, error);
        }

        using var doc = await CloudHttp.ReadJsonAsync(response, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var accessToken = root.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        if (string.IsNullOrEmpty(accessToken))
            throw new StorageProviderException($"{ProviderName} token response did not contain an access token.");
        var expiresIn = root.TryGetProperty("expires_in", out var ei) && ei.TryGetInt32(out var secs) ? secs : 3600;

        if (root.TryGetProperty("refresh_token", out var rt) && rt.GetString() is { Length: > 0 } newRefresh && newRefresh != refreshToken)
        {
            // Rotating refresh tokens (Microsoft identity platform): persist the new one immediately.
            await Secrets.SetAsync(account.TokenSecretRef, newRefresh, ct).ConfigureAwait(false);
            Logger.LogInformation("Stored rotated refresh token for cloud account {Account}.", account.DisplayName);
        }

        account.TokenRefreshedUtc = Time.GetUtcNow();
        return (accessToken, TimeSpan.FromSeconds(Math.Max(expiresIn, 120)));
    }

    private CloudAuthExpiredException Expired(CloudAccount account, string reason)
        => new(account.Id, Provider,
            $"The {ProviderName} authorization for account '{account.DisplayName}' {reason}. Re-authorize the account in SkyNova Backup Center (Settings → Cloud accounts).");
}

/// <summary>Google OAuth 2.0 (https://oauth2.googleapis.com/token).</summary>
public sealed class GoogleTokenProvider(IHttpClientFactory httpFactory, ISecretStore secrets, ILogger<GoogleTokenProvider>? logger = null,
    TimeProvider? time = null, RetryPolicy? retry = null)
    : OAuthRefreshTokenProvider(httpFactory, secrets, logger, time, retry)
{
    public static readonly Uri TokenEndpoint = new("https://oauth2.googleapis.com/token");

    protected override DestinationKind Provider => DestinationKind.GoogleDrive;
    protected override string ProviderName => "Google Drive";
    protected override Uri GetTokenEndpoint(CloudAccount account) => TokenEndpoint;

    protected override IEnumerable<KeyValuePair<string, string>> GetRefreshForm(CloudAccount account, string refreshToken, string? clientSecret)
    {
        yield return new("grant_type", "refresh_token");
        yield return new("refresh_token", refreshToken);
        yield return new("client_id", account.ClientId);
        if (clientSecret is not null) yield return new("client_secret", clientSecret);
    }
}

/// <summary>Microsoft identity platform v2.0 (https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token). Rotated refresh tokens are saved back to the secret store.</summary>
public sealed class MicrosoftTokenProvider(IHttpClientFactory httpFactory, ISecretStore secrets, ILogger<MicrosoftTokenProvider>? logger = null,
    TimeProvider? time = null, RetryPolicy? retry = null)
    : OAuthRefreshTokenProvider(httpFactory, secrets, logger, time, retry)
{
    public const string Scopes = "offline_access Files.ReadWrite User.Read";

    protected override DestinationKind Provider => DestinationKind.OneDrive;
    protected override string ProviderName => "OneDrive";

    public static Uri GetTokenEndpoint(string? tenant)
        => new($"https://login.microsoftonline.com/{Uri.EscapeDataString(string.IsNullOrWhiteSpace(tenant) ? "common" : tenant.Trim())}/oauth2/v2.0/token");

    protected override Uri GetTokenEndpoint(CloudAccount account) => GetTokenEndpoint(account.Tenant);

    protected override bool IsAuthExpiredError(string? error) => error is "invalid_grant" or "interaction_required" or "consent_required" or "login_required";

    protected override IEnumerable<KeyValuePair<string, string>> GetRefreshForm(CloudAccount account, string refreshToken, string? clientSecret)
    {
        yield return new("grant_type", "refresh_token");
        yield return new("refresh_token", refreshToken);
        yield return new("client_id", account.ClientId);
        yield return new("scope", Scopes);
        if (clientSecret is not null) yield return new("client_secret", clientSecret);
    }
}
