using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using static SkyNova.Notifications.NotificationText;

namespace SkyNova.Notifications.Senders;

/// <summary>
/// Generic JSON webhook. Settings: url (http/https), method (POST default, PUT or PATCH).
/// If <see cref="NotificationChannel.SecretRef"/> is set, the body is signed with HMAC-SHA256 and sent as
/// <c>X-SkyNova-Signature: sha256=&lt;lowercase hex&gt;</c> (computed over the exact UTF-8 request body bytes).
/// </summary>
public sealed class WebhookNotificationSender : HttpSenderBase
{
    public const string SignatureHeader = "X-SkyNova-Signature";

    public WebhookNotificationSender(IHttpClientFactory httpFactory, ISecretStore secrets,
        ILogger<WebhookNotificationSender>? logger = null, IClock? clock = null)
        : base(httpFactory, secrets, logger ?? NullLogger<WebhookNotificationSender>.Instance, clock) { }

    public override NotificationChannelKind Kind => NotificationChannelKind.Webhook;

    public override async Task SendAsync(NotificationChannel channel, NotificationMessage message, CancellationToken ct)
    {
        var url = Require(channel, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new NotificationConfigurationException($"Channel '{channel.Name}' has an invalid webhook URL (http/https required).");
        var method = (Optional(channel, "method") ?? "POST").ToUpperInvariant() switch
        {
            "POST" => HttpMethod.Post,
            "PUT" => HttpMethod.Put,
            "PATCH" => HttpMethod.Patch,
            var m => throw new NotificationConfigurationException($"Channel '{channel.Name}' uses unsupported HTTP method '{m}'."),
        };

        var json = BuildPayload(message, WhenUtc(message, Clock)).ToJsonString();
        var headers = new Dictionary<string, string> { ["X-SkyNova-Event"] = message.Event.ToString() };
        string? secret = null;
        if (!string.IsNullOrWhiteSpace(channel.SecretRef))
        {
            secret = await Secrets.GetAsync(channel.SecretRef, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(secret))
                throw new NotificationConfigurationException($"The signing secret for channel '{channel.Name}' was not found in the secret store.");
            headers[SignatureHeader] = ComputeSignature(secret, json);
        }

        await SendJsonAsync($"Webhook {uri.Host}", method, uri, json, headers, ct, secret, uri.UserInfo).ConfigureAwait(false);
        Logger.LogDebug("Webhook notification sent to {Host} for channel {Channel}", uri.Host, channel.Name);
    }

    /// <summary>Returns "sha256=&lt;hex&gt;" for the given body.</summary>
    public static string ComputeSignature(string secret, string body)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body));
        return "sha256=" + Convert.ToHexStringLower(mac);
    }

    public static JsonObject BuildPayload(NotificationMessage message, DateTimeOffset whenUtc) => new()
    {
        ["event"] = message.Event.ToString(),
        ["severity"] = message.Severity.ToString(),
        ["title"] = message.Title,
        ["body"] = message.Body,
        ["server"] = message.ServerName,
        ["database"] = message.DatabaseName,
        ["timestampUtc"] = whenUtc.ToUniversalTime().ToString("O"),
        ["product"] = ProductName,
        ["machine"] = Environment.MachineName,
    };
}
