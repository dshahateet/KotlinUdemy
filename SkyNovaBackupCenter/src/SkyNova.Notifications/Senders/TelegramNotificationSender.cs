using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using static SkyNova.Notifications.NotificationText;

namespace SkyNova.Notifications.Senders;

/// <summary>
/// Telegram Bot API sender (sendMessage, HTML parse mode). Settings: chat_id (alias chatId), apiBaseUrl (optional,
/// default https://api.telegram.org). The bot token is read from the secret store and is never included in exception messages.
/// </summary>
public sealed class TelegramNotificationSender : HttpSenderBase
{
    public const int MaxMessageLength = 4096;

    public TelegramNotificationSender(IHttpClientFactory httpFactory, ISecretStore secrets,
        ILogger<TelegramNotificationSender>? logger = null, IClock? clock = null)
        : base(httpFactory, secrets, logger ?? NullLogger<TelegramNotificationSender>.Instance, clock) { }

    public override NotificationChannelKind Kind => NotificationChannelKind.Telegram;

    public override async Task SendAsync(NotificationChannel channel, NotificationMessage message, CancellationToken ct)
    {
        var chatId = Optional(channel, "chat_id") ?? Require(channel, "chatId");
        var token = await RequireSecretAsync(Secrets, channel, "Telegram bot token", ct).ConfigureAwait(false);
        var baseUrl = (Optional(channel, "apiBaseUrl") ?? "https://api.telegram.org").TrimEnd('/');
        var uri = new Uri($"{baseUrl}/bot{token}/sendMessage");
        var json = BuildPayload(chatId, message, WhenUtc(message, Clock));
        await SendJsonAsync("Telegram", HttpMethod.Post, uri, json, null, ct, token).ConfigureAwait(false);
        Logger.LogDebug("Telegram notification sent for channel {Channel}", channel.Name);
    }

    protected override string? ExtractError(string body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            return node?["description"]?.GetValue<string>() ?? body;
        }
        catch (JsonException) { return body; }
    }

    public static string BuildPayload(string chatId, NotificationMessage message, DateTimeOffset whenUtc)
    {
        var payload = new JsonObject
        {
            ["chat_id"] = long.TryParse(chatId, out var numeric) ? JsonValue.Create(numeric) : JsonValue.Create(chatId),
            ["text"] = BuildText(message, whenUtc),
            ["parse_mode"] = "HTML",
            ["disable_web_page_preview"] = true,
        };
        return payload.ToJsonString();
    }

    public static string BuildText(NotificationMessage message, DateTimeOffset whenUtc)
    {
        var icon = message.Severity switch
        {
            Severity.Success => "✅", Severity.Error => "❌", Severity.Warning => "⚠️", _ => "ℹ️",
        };
        var header = new StringBuilder();
        header.Append(icon).Append(" <b>[").Append(SeverityLabel(message.Severity)).Append("] ")
              .Append(TelegramEscape(message.Title)).Append("</b>\n");
        header.Append("<i>").Append(TelegramEscape(ProductName)).Append("</i>\n\n");
        header.Append("<b>Event:</b> ").Append(TelegramEscape(EventDisplayName(message.Event))).Append('\n');
        if (!string.IsNullOrWhiteSpace(message.ServerName)) header.Append("<b>Server:</b> ").Append(TelegramEscape(message.ServerName)).Append('\n');
        if (!string.IsNullOrWhiteSpace(message.DatabaseName)) header.Append("<b>Database:</b> ").Append(TelegramEscape(message.DatabaseName)).Append('\n');
        header.Append("<b>Time:</b> ").Append(TelegramEscape(FormatUtc(whenUtc))).Append("\n\n");

        // Truncate the raw body before escaping so we never cut an entity in half.
        var budget = MaxMessageLength - header.Length - 32;
        var body = message.Body ?? "";
        if (budget < 0) budget = 0;
        // Escaping can expand the text; shrink until it fits.
        var escaped = TelegramEscape(body);
        while (escaped.Length > budget)
        {
            if (body.Length <= 16) { escaped = ""; break; }
            body = Truncate(body, Math.Max(0, body.Length - Math.Max(16, escaped.Length - budget)));
            escaped = TelegramEscape(body);
        }
        return header + "<pre>" + escaped + "</pre>";
    }
}
