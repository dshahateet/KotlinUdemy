using System.Globalization;
using System.Net;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Notifications;

/// <summary>Thrown when a channel cannot deliver a message. Messages never contain secrets (tokens, passwords, webhook URLs).</summary>
public class NotificationDeliveryException : Exception
{
    public NotificationDeliveryException(string message, bool isTransient, Exception? inner = null) : base(message, inner)
        => IsTransient = isTransient;

    /// <summary>True when a retry may succeed (timeouts, 5xx, 429, network errors).</summary>
    public bool IsTransient { get; }
}

/// <summary>Thrown when a channel is mis-configured (missing setting or secret). Never retried.</summary>
public sealed class NotificationConfigurationException(string message) : NotificationDeliveryException(message, isTransient: false);

/// <summary>Shared constants and formatting helpers used by all senders.</summary>
public static class NotificationText
{
    public const string ProductName = "SkyNova Backup Center";
    public const string HttpClientName = "SkyNova.Notifications";

    /// <summary>Text label for a severity. Always shown next to colours so meaning never relies on colour alone.</summary>
    public static string SeverityLabel(Severity severity) => severity switch
    {
        Severity.Success => "SUCCESS",
        Severity.Error => "ERROR",
        Severity.Warning => "WARNING",
        _ => "INFO",
    };

    /// <summary>Hex colour for a severity: green success, red error, orange warning, blue info.</summary>
    public static string SeverityColor(Severity severity) => severity switch
    {
        Severity.Success => "#1E8E3E",
        Severity.Error => "#D93025",
        Severity.Warning => "#E8710A",
        _ => "#1A73E8",
    };

    /// <summary>Human readable event name ("BackupFailed" -> "Backup failed").</summary>
    public static string EventDisplayName(NotificationEvent ev)
    {
        var name = ev.ToString();
        var sb = new System.Text.StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (i > 0 && char.IsUpper(c)) { sb.Append(' '); sb.Append(char.ToLowerInvariant(c)); }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>True for events that represent a failure or a warning condition (the default subscription set).</summary>
    public static bool IsFailureOrWarning(NotificationEvent ev) => ev switch
    {
        NotificationEvent.BackupSucceeded or NotificationEvent.DailySummary or NotificationEvent.WeeklySummary => false,
        _ => true,
    };

    public static DateTimeOffset WhenUtc(NotificationMessage message, IClock? clock = null)
        => (message.WhenUtc ?? clock?.UtcNow ?? DateTimeOffset.UtcNow).ToUniversalTime();

    public static string FormatUtc(DateTimeOffset utc) => utc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    public static string FormatLocal(DateTimeOffset utc, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(utc, zone);
        var offset = local.Offset;
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        return local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
               + $" (UTC{sign}{Math.Abs(offset.Hours):00}:{Math.Abs(offset.Minutes):00})";
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = Math.Abs((double)bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        var sign = bytes < 0 ? "-" : "";
        return unit == 0
            ? $"{sign}{value.ToString("0", CultureInfo.InvariantCulture)} {units[unit]}"
            : $"{sign}{value.ToString("0.##", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    public static string Html(string? s) => WebUtility.HtmlEncode(s ?? "");

    /// <summary>Escapes text for Telegram HTML parse mode (only &amp;, &lt;, &gt; and quotes are significant).</summary>
    public static string TelegramEscape(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    }

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..Math.Max(0, max - 1)] + "…";

    internal static string Require(NotificationChannel channel, string key)
    {
        if (channel.Settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)) return v.Trim();
        throw new NotificationConfigurationException($"Channel '{channel.Name}' ({channel.Kind}) is missing the required setting '{key}'.");
    }

    internal static string? Optional(NotificationChannel channel, string key)
        => channel.Settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    internal static async Task<string> RequireSecretAsync(ISecretStore secrets, NotificationChannel channel, string what, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(channel.SecretRef))
            throw new NotificationConfigurationException($"Channel '{channel.Name}' ({channel.Kind}) has no stored {what}.");
        var value = await secrets.GetAsync(channel.SecretRef, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(value))
            throw new NotificationConfigurationException($"The {what} for channel '{channel.Name}' ({channel.Kind}) was not found in the secret store.");
        return value.Trim();
    }

    /// <summary>Maps an HTTP status to a delivery exception without echoing the request URL.</summary>
    internal static NotificationDeliveryException HttpFailure(string service, HttpStatusCode status, string? detail)
    {
        var code = (int)status;
        var transient = code == 408 || code == 429 || code >= 500;
        var msg = $"{service} rejected the notification: HTTP {code} {status}";
        if (!string.IsNullOrWhiteSpace(detail)) msg += " - " + Truncate(detail.Trim(), 300);
        return new NotificationDeliveryException(msg, transient);
    }

    /// <summary>Converts transport exceptions to a sanitized delivery exception (no URL / token in the message).</summary>
    internal static NotificationDeliveryException TransportFailure(string service, Exception ex, CancellationToken ct, params string?[] secretsToRedact)
    {
        if (ex is OperationCanceledException && !ct.IsCancellationRequested)
            return new NotificationDeliveryException($"{service} request timed out.", isTransient: true);
        var msg = Redact(ex.Message, secretsToRedact);
        return new NotificationDeliveryException($"{service} request failed: {msg}", isTransient: true);
    }

    internal static string Redact(string text, params string?[] secrets)
    {
        foreach (var s in secrets)
            if (!string.IsNullOrEmpty(s)) text = text.Replace(s, "***", StringComparison.Ordinal);
        return text;
    }
}
