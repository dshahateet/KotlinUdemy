using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SkyNova.Core.Model;
using SkyNova.Core.Abstractions;
using SkyNova.Notifications.Senders;

namespace SkyNova.Notifications.Tests;

public class SenderTests
{
    private const string Token = "123456:ABC-SECRET-TOKEN";
    private static readonly DateTimeOffset When = new(2026, 12, 4, 10, 30, 0, TimeSpan.Zero);

    private static NotificationMessage Failure() => new(NotificationEvent.BackupFailed, Severity.Error,
        "Backup failed <Sales & Co>", "Msg 3201: Cannot open backup device 'D:\\bak\\x.bak'. Operating system error 5(Access is denied.)",
        "SQL01\\PROD", "SalesDb", When);

    [Fact]
    public async Task Telegram_posts_html_payload_with_escaping_to_bot_endpoint()
    {
        var handler = new FakeHandler();
        var secrets = new FakeSecretStore();
        secrets.Values["tg"] = Token;
        var sender = new TelegramNotificationSender(new FakeHttpClientFactory(handler), secrets);
        var channel = new NotificationChannel { Name = "tg", Kind = NotificationChannelKind.Telegram, SecretRef = "tg", Settings = { ["chat_id"] = "-1001234" } };

        await sender.SendAsync(channel, Failure(), TestContext.Current.CancellationToken);

        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal($"https://api.telegram.org/bot{Token}/sendMessage", req.Uri.ToString());
        using var json = JsonDocument.Parse(req.Body);
        Assert.Equal(-1001234, json.RootElement.GetProperty("chat_id").GetInt64());
        Assert.Equal("HTML", json.RootElement.GetProperty("parse_mode").GetString());
        var text = json.RootElement.GetProperty("text").GetString()!;
        Assert.Contains("Backup failed &lt;Sales &amp; Co&gt;", text);
        Assert.Contains("[ERROR]", text);
        Assert.Contains("SalesDb", text);
        Assert.Contains("Operating system error 5(Access is denied.)", text);
        Assert.DoesNotContain("<Sales", text);
    }

    [Fact]
    public async Task Telegram_error_never_contains_token()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        { Content = new StringContent($"{{\"ok\":false,\"error_code\":401,\"description\":\"Unauthorized {Token}\"}}") });
        var secrets = new FakeSecretStore();
        secrets.Values["tg"] = Token;
        var sender = new TelegramNotificationSender(new FakeHttpClientFactory(handler), secrets);
        var channel = new NotificationChannel { Name = "tg", Kind = NotificationChannelKind.Telegram, SecretRef = "tg", Settings = { ["chat_id"] = "42" } };

        var ex = await Assert.ThrowsAsync<NotificationDeliveryException>(() => sender.SendAsync(channel, Failure(), TestContext.Current.CancellationToken));
        Assert.DoesNotContain(Token, ex.ToString());
        Assert.Contains("401", ex.Message);
        Assert.False(ex.IsTransient);
    }

    [Fact]
    public async Task Telegram_transport_error_is_redacted()
    {
        var handler = new FakeHandler(r => throw new HttpRequestException($"failed to reach {r.RequestUri}"));
        var secrets = new FakeSecretStore();
        secrets.Values["tg"] = Token;
        var sender = new TelegramNotificationSender(new FakeHttpClientFactory(handler), secrets);
        var channel = new NotificationChannel { Name = "tg", Kind = NotificationChannelKind.Telegram, SecretRef = "tg", Settings = { ["chat_id"] = "42" } };

        var ex = await Assert.ThrowsAsync<NotificationDeliveryException>(() => sender.SendAsync(channel, Failure(), TestContext.Current.CancellationToken));
        Assert.DoesNotContain(Token, ex.ToString());
        Assert.True(ex.IsTransient);
    }

    [Fact]
    public void Telegram_text_is_truncated_to_api_limit()
    {
        var msg = Failure() with { Body = new string('<', 10_000) };
        var text = TelegramNotificationSender.BuildText(msg, When);
        Assert.True(text.Length <= TelegramNotificationSender.MaxMessageLength);
        Assert.EndsWith("</pre>", text);
    }

    [Fact]
    public async Task Teams_posts_adaptive_card_envelope_to_secret_url()
    {
        const string url = "https://contoso.webhook.office.com/webhookb2/secret-path";
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted));
        var secrets = new FakeSecretStore();
        secrets.Values["teams"] = url;
        var sender = new TeamsNotificationSender(new FakeHttpClientFactory(handler), secrets);
        var channel = new NotificationChannel { Name = "teams", Kind = NotificationChannelKind.Teams, SecretRef = "teams" };

        await sender.SendAsync(channel, Failure(), TestContext.Current.CancellationToken);

        var req = Assert.Single(handler.Requests);
        Assert.Equal(url, req.Uri.ToString());
        using var json = JsonDocument.Parse(req.Body);
        var root = json.RootElement;
        Assert.Equal("message", root.GetProperty("type").GetString());
        var att = root.GetProperty("attachments")[0];
        Assert.Equal("application/vnd.microsoft.card.adaptive", att.GetProperty("contentType").GetString());
        var card = att.GetProperty("content");
        Assert.Equal("AdaptiveCard", card.GetProperty("type").GetString());
        Assert.Contains("Access is denied", req.Body);
        Assert.Contains("[ERROR] Backup failed", req.Body);
        Assert.Contains("SalesDb", req.Body);
        Assert.Contains("attention", req.Body);
    }

    [Fact]
    public async Task Teams_error_does_not_leak_url()
    {
        const string url = "https://contoso.webhook.office.com/webhookb2/secret-path";
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("bad request for " + url) });
        var secrets = new FakeSecretStore();
        secrets.Values["teams"] = url;
        var sender = new TeamsNotificationSender(new FakeHttpClientFactory(handler), secrets);
        var channel = new NotificationChannel { Name = "teams", Kind = NotificationChannelKind.Teams, SecretRef = "teams" };

        var ex = await Assert.ThrowsAsync<NotificationDeliveryException>(() => sender.SendAsync(channel, Failure(), TestContext.Current.CancellationToken));
        Assert.DoesNotContain("secret-path", ex.ToString());
    }

    [Fact]
    public async Task Webhook_posts_json_with_valid_hmac_signature()
    {
        var handler = new FakeHandler();
        var secrets = new FakeSecretStore();
        secrets.Values["wh"] = "s3cr3t";
        var sender = new WebhookNotificationSender(new FakeHttpClientFactory(handler), secrets);
        var channel = new NotificationChannel
        {
            Name = "hook", Kind = NotificationChannelKind.Webhook, SecretRef = "wh",
            Settings = { ["url"] = "https://hooks.example.com/skynova", ["method"] = "put" },
        };

        await sender.SendAsync(channel, Failure(), TestContext.Current.CancellationToken);

        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, req.Method);
        using var json = JsonDocument.Parse(req.Body);
        var root = json.RootElement;
        Assert.Equal("BackupFailed", root.GetProperty("event").GetString());
        Assert.Equal("Error", root.GetProperty("severity").GetString());
        Assert.Equal("SQL01\\PROD", root.GetProperty("server").GetString());
        Assert.Equal("SalesDb", root.GetProperty("database").GetString());
        Assert.Equal("SkyNova Backup Center", root.GetProperty("product").GetString());
        Assert.Equal(Environment.MachineName, root.GetProperty("machine").GetString());
        Assert.Equal(When, DateTimeOffset.Parse(root.GetProperty("timestampUtc").GetString()!));
        Assert.Contains("Access is denied", root.GetProperty("body").GetString());

        var expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes("s3cr3t"), Encoding.UTF8.GetBytes(req.Body)));
        Assert.Equal(expected, req.Headers[WebhookNotificationSender.SignatureHeader]);
    }

    [Fact]
    public async Task Webhook_without_secret_has_no_signature_and_5xx_is_transient()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var sender = new WebhookNotificationSender(new FakeHttpClientFactory(handler), new FakeSecretStore());
        var channel = new NotificationChannel { Name = "hook", Kind = NotificationChannelKind.Webhook, Settings = { ["url"] = "http://localhost:9000/x" } };

        var ex = await Assert.ThrowsAsync<NotificationDeliveryException>(() => sender.SendAsync(channel, Failure(), TestContext.Current.CancellationToken));
        Assert.True(ex.IsTransient);
        Assert.False(handler.Requests[0].Headers.ContainsKey(WebhookNotificationSender.SignatureHeader));
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
    }

    [Fact]
    public async Task Missing_setting_is_configuration_error()
    {
        var sender = new WebhookNotificationSender(new FakeHttpClientFactory(new FakeHandler()), new FakeSecretStore());
        var channel = new NotificationChannel { Name = "hook", Kind = NotificationChannelKind.Webhook };
        await Assert.ThrowsAsync<NotificationConfigurationException>(() => sender.SendAsync(channel, Failure(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Toast_sender_forwards_to_callback()
    {
        NotificationMessage? got = null;
        var sender = new WindowsToastNotificationSender(m => got = m);
        await sender.SendAsync(new NotificationChannel { Kind = NotificationChannelKind.WindowsToast }, Failure(), TestContext.Current.CancellationToken);
        Assert.Equal("SalesDb", got?.DatabaseName);

        var relay = new DesktopNotificationRelay();
        var received = 0;
        relay.MessageReceived += _ => throw new InvalidOperationException("bad subscriber");
        relay.MessageReceived += _ => received++;
        await new WindowsToastNotificationSender(relay).SendAsync(new NotificationChannel(), Failure(), TestContext.Current.CancellationToken);
        Assert.Equal(1, received);
    }
}
