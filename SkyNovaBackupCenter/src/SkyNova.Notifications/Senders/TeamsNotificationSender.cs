using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using static SkyNova.Notifications.NotificationText;

namespace SkyNova.Notifications.Senders;

/// <summary>
/// Microsoft Teams sender. The Incoming Webhook / Workflows (Power Automate) URL is a credential and is read from the
/// secret store via <see cref="NotificationChannel.SecretRef"/>. The payload is a "message" envelope with one Adaptive
/// Card attachment, which is the format accepted by Teams Workflows "post to a channel when a webhook request is received".
/// </summary>
public sealed class TeamsNotificationSender : HttpSenderBase
{
    private const int MaxBodyChars = 20_000;

    public TeamsNotificationSender(IHttpClientFactory httpFactory, ISecretStore secrets,
        ILogger<TeamsNotificationSender>? logger = null, IClock? clock = null)
        : base(httpFactory, secrets, logger ?? NullLogger<TeamsNotificationSender>.Instance, clock) { }

    public override NotificationChannelKind Kind => NotificationChannelKind.Teams;

    public override async Task SendAsync(NotificationChannel channel, NotificationMessage message, CancellationToken ct)
    {
        var url = await RequireSecretAsync(Secrets, channel, "Teams webhook URL", ct).ConfigureAwait(false);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new NotificationConfigurationException($"The Teams webhook URL stored for channel '{channel.Name}' is not a valid https URL.");
        var json = BuildPayload(message, WhenUtc(message, Clock)).ToJsonString();
        await SendJsonAsync("Microsoft Teams", HttpMethod.Post, uri, json, null, ct, url, uri.PathAndQuery).ConfigureAwait(false);
        Logger.LogDebug("Teams notification sent for channel {Channel}", channel.Name);
    }

    public static JsonObject BuildPayload(NotificationMessage message, DateTimeOffset whenUtc)
    {
        var style = message.Severity switch
        {
            Severity.Success => "good", Severity.Error => "attention", Severity.Warning => "warning", _ => "accent",
        };
        var facts = new JsonArray { Fact("Event", EventDisplayName(message.Event)) };
        if (!string.IsNullOrWhiteSpace(message.ServerName)) facts.Add(Fact("Server", message.ServerName));
        if (!string.IsNullOrWhiteSpace(message.DatabaseName)) facts.Add(Fact("Database", message.DatabaseName));
        facts.Add(Fact("Time (UTC)", FormatUtc(whenUtc)));
        facts.Add(Fact("Machine", Environment.MachineName));

        var card = new JsonObject
        {
            ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
            ["type"] = "AdaptiveCard",
            ["version"] = "1.4",
            ["msteams"] = new JsonObject { ["width"] = "Full" },
            ["body"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "Container",
                    ["style"] = style,
                    ["bleed"] = true,
                    ["items"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "TextBlock", ["text"] = ProductName, ["size"] = "Small", ["weight"] = "Bolder", ["isSubtle"] = true, ["wrap"] = true },
                        new JsonObject
                        {
                            ["type"] = "TextBlock",
                            ["text"] = $"[{SeverityLabel(message.Severity)}] {message.Title}",
                            ["size"] = "Medium", ["weight"] = "Bolder", ["wrap"] = true,
                        },
                    },
                },
                new JsonObject { ["type"] = "FactSet", ["facts"] = facts },
                new JsonObject
                {
                    ["type"] = "TextBlock",
                    ["text"] = Truncate(message.Body ?? "", MaxBodyChars),
                    ["wrap"] = true,
                    ["fontType"] = "Monospace",
                    ["spacing"] = "Medium",
                },
            },
        };

        return new JsonObject
        {
            ["type"] = "message",
            ["summary"] = $"[{SeverityLabel(message.Severity)}] {message.Title}",
            ["attachments"] = new JsonArray
            {
                new JsonObject
                {
                    ["contentType"] = "application/vnd.microsoft.card.adaptive",
                    ["contentUrl"] = null,
                    ["content"] = card,
                },
            },
        };
    }

    private static JsonObject Fact(string title, string value) => new() { ["title"] = title, ["value"] = value };
}
