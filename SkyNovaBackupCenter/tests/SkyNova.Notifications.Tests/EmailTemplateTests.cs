using MimeKit;
using SkyNova.Core.Model;
using SkyNova.Core.Abstractions;
using SkyNova.Notifications.Senders;

namespace SkyNova.Notifications.Tests;

public class EmailTemplateTests
{
    private static readonly DateTimeOffset When = new(2026, 12, 4, 10, 30, 0, TimeSpan.Zero);

    private static NotificationChannel Channel() => new()
    {
        Name = "mail", Kind = NotificationChannelKind.Email,
        Settings =
        {
            ["host"] = "smtp.example.com", ["port"] = "587", ["security"] = "StartTls",
            ["from"] = "SkyNova <backup@example.com>", ["to"] = "dba@example.com; ops@example.com", ["subjectPrefix"] = "[PROD]",
        },
    };

    [Fact]
    public void Builds_html_and_text_with_server_db_reason_and_severity_label()
    {
        var msg = new NotificationMessage(NotificationEvent.BackupFailed, Severity.Error, "Backup failed",
            "Msg 3201: Cannot open backup device <x>. Operating system error 5", "SQL01", "SalesDb", When);
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test+3", TimeSpan.FromHours(3), "Test+3", "Test+3");

        var mime = EmailNotificationSender.BuildMessage(Channel(), msg, When, zone);

        Assert.Equal(2, mime.To.Mailboxes.Count());
        Assert.Equal("[PROD] [ERROR] Backup failed - SQL01 / SalesDb", mime.Subject);
        Assert.Equal(MessagePriority.Urgent, mime.Priority);
        var html = mime.HtmlBody;
        var text = mime.TextBody;
        Assert.NotNull(html);
        Assert.NotNull(text);
        foreach (var body in new[] { html, text })
        {
            Assert.Contains("SkyNova Backup Center", body);
            Assert.Contains("SQL01", body);
            Assert.Contains("SalesDb", body);
            Assert.Contains("ERROR", body);
            Assert.Contains("Operating system error 5", body);
            Assert.Contains("2026-12-04 10:30:00 UTC", body);
            Assert.Contains("2026-12-04 13:30:00 (UTC+03:00)", body);
        }
        Assert.Contains("#D93025", html);                   // red bar
        Assert.Contains("&lt;x&gt;", html);                 // escaped
        Assert.DoesNotContain("<x>", html);
    }

    [Theory]
    [InlineData(Severity.Success, "SUCCESS", "#1E8E3E")]
    [InlineData(Severity.Warning, "WARNING", "#E8710A")]
    [InlineData(Severity.Info, "INFO", "#1A73E8")]
    public void Severity_colour_always_has_text_label(Severity severity, string label, string color)
    {
        var html = EmailNotificationSender.RenderHtml(new NotificationMessage(NotificationEvent.BackupSucceeded, severity, "t", "b"), When, TimeZoneInfo.Utc);
        Assert.Contains(label, html);
        Assert.Contains(color, html);
    }

    [Fact]
    public void Invalid_or_missing_recipients_are_configuration_errors()
    {
        var ch = Channel();
        ch.Settings.Remove("to");
        Assert.Throws<NotificationConfigurationException>(() =>
            EmailNotificationSender.BuildMessage(ch, new NotificationMessage(NotificationEvent.BackupFailed, Severity.Error, "t", "b"), When));
        Assert.Throws<NotificationConfigurationException>(() => EmailNotificationSender.ParseSecurity("bogus"));
    }
}
