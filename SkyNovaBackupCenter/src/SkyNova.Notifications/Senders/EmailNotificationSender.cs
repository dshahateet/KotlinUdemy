using System.Text;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using static SkyNova.Notifications.NotificationText;

namespace SkyNova.Notifications.Senders;

/// <summary>
/// SMTP e-mail sender (MailKit). Channel settings: host, port, security (None|StartTls|SslOnConnect|Auto),
/// username, from, to (semicolon/comma separated), subjectPrefix, timeoutSeconds (optional, default 30).
/// The SMTP password is read from <see cref="ISecretStore"/> via <see cref="NotificationChannel.SecretRef"/> (optional when no username).
/// </summary>
public sealed class EmailNotificationSender : INotificationSender
{
    private readonly ISecretStore _secrets;
    private readonly ILogger<EmailNotificationSender> _logger;
    private readonly IClock? _clock;

    public EmailNotificationSender(ISecretStore secrets, ILogger<EmailNotificationSender>? logger = null, IClock? clock = null)
    {
        _secrets = secrets;
        _logger = logger ?? NullLogger<EmailNotificationSender>.Instance;
        _clock = clock;
    }

    public NotificationChannelKind Kind => NotificationChannelKind.Email;

    /// <summary>Local time zone used for the "local time" line. Defaults to the machine's zone.</summary>
    public TimeZoneInfo LocalTimeZone { get; set; } = TimeZoneInfo.Local;

    public async Task SendAsync(NotificationChannel channel, NotificationMessage message, CancellationToken ct)
    {
        var host = Require(channel, "host");
        var security = ParseSecurity(Optional(channel, "security"));
        var port = int.TryParse(Optional(channel, "port"), out var p) && p is > 0 and < 65536
            ? p
            : security == SecureSocketOptions.SslOnConnect ? 465 : 587;
        var timeout = int.TryParse(Optional(channel, "timeoutSeconds"), out var t) && t > 0 ? t : 30;
        var username = Optional(channel, "username");

        var mime = BuildMessage(channel, message, WhenUtc(message, _clock), LocalTimeZone);

        string? password = null;
        if (username is not null)
            password = await RequireSecretAsync(_secrets, channel, "SMTP password", ct).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeout * 2)); // overall guard; per-operation timeout below
        using var client = new SmtpClient { Timeout = timeout * 1000 };
        try
        {
            await client.ConnectAsync(host, port, security, timeoutCts.Token).ConfigureAwait(false);
            if (username is not null)
                await client.AuthenticateAsync(username, password!, timeoutCts.Token).ConfigureAwait(false);
            await client.SendAsync(mime, timeoutCts.Token).ConfigureAwait(false);
            await client.DisconnectAsync(true, timeoutCts.Token).ConfigureAwait(false);
            _logger.LogDebug("E-mail notification sent via {Host}:{Port} for channel {Channel}", host, port, channel.Name);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (AuthenticationException ex)
        {
            throw new NotificationDeliveryException($"SMTP authentication failed for user '{username}' on {host}:{port}: {Redact(ex.Message, password)}", isTransient: false);
        }
        catch (SmtpCommandException ex)
        {
            var transient = (int)ex.StatusCode >= 400 && (int)ex.StatusCode < 500;
            throw new NotificationDeliveryException($"SMTP server {host}:{port} rejected the message ({(int)ex.StatusCode}): {Redact(ex.Message, password)}", transient);
        }
        catch (Exception ex) when (ex is not NotificationDeliveryException)
        {
            throw TransportFailure($"SMTP {host}:{port}", ex, ct, password);
        }
    }

    internal static SecureSocketOptions ParseSecurity(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "auto" => SecureSocketOptions.Auto,
        "none" => SecureSocketOptions.None,
        "starttls" => SecureSocketOptions.StartTls,
        "starttlswhenavailable" => SecureSocketOptions.StartTlsWhenAvailable,
        "ssl" or "sslonconnect" or "tls" => SecureSocketOptions.SslOnConnect,
        _ => throw new NotificationConfigurationException($"Unknown SMTP security mode '{value}'. Use None, StartTls, SslOnConnect or Auto."),
    };

    /// <summary>Builds the MIME message (HTML + plain-text alternative). Pure; does not touch the network.</summary>
    public static MimeMessage BuildMessage(NotificationChannel channel, NotificationMessage message, DateTimeOffset whenUtc, TimeZoneInfo? localZone = null)
    {
        var from = Require(channel, "from");
        var to = Require(channel, "to");
        var prefix = Optional(channel, "subjectPrefix") ?? "[SkyNova]";

        var mime = new MimeMessage();
        try
        {
            mime.From.Add(MailboxAddress.Parse(from));
            foreach (var addr in to.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                mime.To.Add(MailboxAddress.Parse(addr));
        }
        catch (ParseException ex)
        {
            throw new NotificationConfigurationException($"Channel '{channel.Name}' has an invalid e-mail address: {ex.Message}");
        }
        if (mime.To.Count == 0)
            throw new NotificationConfigurationException($"Channel '{channel.Name}' has no recipients.");

        mime.Subject = BuildSubject(prefix, message);
        mime.Date = whenUtc;
        mime.Headers.Add("X-SkyNova-Event", message.Event.ToString());
        mime.Headers.Add("X-SkyNova-Severity", message.Severity.ToString());
        if (message.Severity == Severity.Error) mime.Priority = MessagePriority.Urgent;

        var zone = localZone ?? TimeZoneInfo.Local;
        var builder = new BodyBuilder
        {
            HtmlBody = RenderHtml(message, whenUtc, zone),
            TextBody = RenderText(message, whenUtc, zone),
        };
        mime.Body = builder.ToMessageBody();
        return mime;
    }

    public static string BuildSubject(string prefix, NotificationMessage message)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(prefix)) sb.Append(prefix.Trim()).Append(' ');
        sb.Append('[').Append(SeverityLabel(message.Severity)).Append("] ").Append(message.Title);
        var target = Target(message);
        if (target is not null && !message.Title.Contains(target, StringComparison.OrdinalIgnoreCase)) sb.Append(" - ").Append(target);
        // Subjects must be one line.
        return sb.ToString().Replace('\r', ' ').Replace('\n', ' ');
    }

    private static string? Target(NotificationMessage m)
        => (m.ServerName, m.DatabaseName) switch
        {
            (null or "", null or "") => null,
            ({ Length: > 0 } s, null or "") => s,
            (null or "", { Length: > 0 } d) => d,
            var (s, d) => $"{s} / {d}",
        };

    public static string RenderText(NotificationMessage message, DateTimeOffset whenUtc, TimeZoneInfo zone)
    {
        var sb = new StringBuilder();
        sb.AppendLine(ProductName);
        sb.AppendLine(new string('=', ProductName.Length));
        sb.AppendLine();
        sb.AppendLine($"[{SeverityLabel(message.Severity)}] {message.Title}");
        sb.AppendLine();
        sb.AppendLine($"Event:      {EventDisplayName(message.Event)}");
        if (!string.IsNullOrWhiteSpace(message.ServerName)) sb.AppendLine($"Server:     {message.ServerName}");
        if (!string.IsNullOrWhiteSpace(message.DatabaseName)) sb.AppendLine($"Database:   {message.DatabaseName}");
        sb.AppendLine($"Time (UTC): {FormatUtc(whenUtc)}");
        sb.AppendLine($"Local time: {FormatLocal(whenUtc, zone)}");
        sb.AppendLine($"Machine:    {Environment.MachineName}");
        sb.AppendLine();
        sb.AppendLine("Details:");
        sb.AppendLine(message.Body);
        sb.AppendLine();
        sb.AppendLine("--");
        sb.AppendLine($"This message was sent automatically by {ProductName}.");
        return sb.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
    }

    public static string RenderHtml(NotificationMessage message, DateTimeOffset whenUtc, TimeZoneInfo zone)
    {
        var color = SeverityColor(message.Severity);
        var label = SeverityLabel(message.Severity);
        var bodyHtml = Html(message.Body).Replace("\r\n", "\n").Replace("\n", "<br>");

        static string Row(string name, string value) =>
            $"<tr><td style=\"padding:6px 12px 6px 0;color:#5f6368;font-size:13px;white-space:nowrap;vertical-align:top;\">{Html(name)}</td>" +
            $"<td style=\"padding:6px 0;color:#202124;font-size:13px;font-weight:600;word-break:break-word;\">{Html(value)}</td></tr>";

        var rows = new StringBuilder();
        rows.Append(Row("Event", EventDisplayName(message.Event)));
        if (!string.IsNullOrWhiteSpace(message.ServerName)) rows.Append(Row("Server", message.ServerName));
        if (!string.IsNullOrWhiteSpace(message.DatabaseName)) rows.Append(Row("Database", message.DatabaseName));
        rows.Append(Row("Time (UTC)", FormatUtc(whenUtc)));
        rows.Append(Row("Local time", FormatLocal(whenUtc, zone)));
        rows.Append(Row("Machine", Environment.MachineName));

        return $$"""
<!DOCTYPE html>
<html lang="en">
<head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>{{Html(message.Title)}}</title></head>
<body style="margin:0;padding:0;background:#f1f3f4;font-family:'Segoe UI',Roboto,Helvetica,Arial,sans-serif;">
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#f1f3f4;padding:24px 0;">
<tr><td align="center">
<table role="presentation" width="640" cellpadding="0" cellspacing="0" style="max-width:640px;width:100%;background:#ffffff;border-radius:8px;overflow:hidden;border:1px solid #dadce0;">
<tr><td style="background:#0b2545;padding:16px 24px;color:#ffffff;font-size:18px;font-weight:600;letter-spacing:0.3px;">SkyNova Backup Center</td></tr>
<tr><td style="background:{{color}};height:6px;line-height:6px;font-size:0;">&nbsp;</td></tr>
<tr><td style="padding:20px 24px 8px 24px;">
<span style="display:inline-block;padding:3px 10px;border-radius:12px;background:{{color}};color:#ffffff;font-size:12px;font-weight:700;letter-spacing:0.5px;">{{label}}</span>
<h1 style="margin:12px 0 0 0;font-size:20px;line-height:1.35;color:#202124;font-weight:600;">{{Html(message.Title)}}</h1>
</td></tr>
<tr><td style="padding:8px 24px;"><table role="presentation" cellpadding="0" cellspacing="0">{{rows}}</table></td></tr>
<tr><td style="padding:8px 24px 20px 24px;">
<div style="font-size:13px;color:#5f6368;margin-bottom:6px;">Details</div>
<div style="border-left:4px solid {{color}};background:#f8f9fa;padding:12px 14px;font-size:14px;line-height:1.5;color:#202124;font-family:Consolas,'Courier New',monospace;word-break:break-word;">{{bodyHtml}}</div>
</td></tr>
<tr><td style="padding:14px 24px;background:#f8f9fa;border-top:1px solid #e8eaed;color:#80868b;font-size:12px;">This message was sent automatically by SkyNova Backup Center.</td></tr>
</table>
</td></tr>
</table>
</body>
</html>
""";
    }
}
