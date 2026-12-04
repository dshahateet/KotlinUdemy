using System.Text.RegularExpressions;

namespace SkyNova.Security.Policy;

/// <summary>
/// Removes credentials from free text before it is logged or put into a diagnostic package: connection-string
/// passwords (<c>Password=…;</c>, <c>Pwd=…</c>), bearer/basic authorization values, OAuth tokens and client secrets in
/// query strings, form bodies and JSON, SAS signatures and URL user-info passwords.
/// </summary>
public static partial class SecretRedactor
{
    /// <summary>Replacement text for redacted values.</summary>
    public const string Mask = "***";

    private const string SecretKeys =
        @"password|passwd|pwd|passphrase|secret|client_secret|clientsecret|refresh_token|access_token|id_token|api[_-]?key|token|sig|bot_token|webhook_secret|private_key";

    // "key": "value" in JSON
    [GeneratedRegex("(?<k>\"(?:" + SecretKeys + ")\"\\s*:\\s*)\"(?:[^\"\\\\]|\\\\.)*\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonPair();

    // key=value in connection strings / query strings / form bodies (quoted values supported)
    [GeneratedRegex(@"(?<k>(?<![\w-])(?:" + SecretKeys + @")\s*=\s*)(?:""[^""]*""|'[^']*'|\{[^}]*\}|[^;&\s,""']*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyValue();

    // Authorization: Bearer xxx / Basic xxx
    [GeneratedRegex(@"(?<k>\b(?:Bearer|Basic)\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthScheme();

    // scheme://user:password@host
    [GeneratedRegex(@"(?<k>\b[a-z][a-z0-9+.-]*://[^/\s:@]+:)[^@\s/]+(?=@)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlUserInfo();

    // Telegram bot token in URLs (/bot123456:ABC-DEF...)
    [GeneratedRegex(@"(?<k>/bot)\d{5,}:[A-Za-z0-9_-]{20,}", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramBotToken();

    /// <summary>Returns <paramref name="input"/> with secret values replaced by <see cref="Mask"/>. Null stays null.</summary>
    public static string? Redact(string? input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        var s = JsonPair().Replace(input, m => m.Groups["k"].Value + "\"" + Mask + "\"");
        s = AuthScheme().Replace(s, m => m.Groups["k"].Value + Mask);
        s = UrlUserInfo().Replace(s, m => m.Groups["k"].Value + Mask);
        s = TelegramBotToken().Replace(s, m => m.Groups["k"].Value + Mask);
        s = KeyValue().Replace(s, m => m.Groups["k"].Value + Mask);
        return s;
    }

    /// <summary>Redacts and additionally masks any of the given known secret values verbatim.</summary>
    public static string? Redact(string? input, IEnumerable<string?> knownSecrets)
    {
        var s = Redact(input);
        if (string.IsNullOrEmpty(s)) return s;
        foreach (var secret in knownSecrets)
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
                s = s.Replace(secret, Mask, StringComparison.Ordinal);
        return s;
    }
}
