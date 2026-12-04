using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SkyNova.Core.Model;

namespace SkyNova.Security.Audit;

/// <summary>
/// Tamper-evident hash chain for the audit log.
/// <para>
/// <c>ChainHash = lower-hex SHA-256( UTF-8( canonical ) )</c> where <c>canonical</c> is
/// <c>"skynova-audit-v1"</c> followed by these fields, each written as <c>"|" + length + ":" + value</c>
/// (length = number of UTF-16 chars, so values may contain any character without ambiguity):
/// previous hash (lower-case, "" for the first entry), timestamp (UTC, <c>yyyy-MM-ddTHH:mm:ss.fffZ</c> — millisecond
/// precision so database round trips do not break the chain), user, action, target ("" if null), detail ("" if null),
/// success ("1"/"0").
/// </para>
/// </summary>
public static class AuditHashChain
{
    private const string Prefix = "skynova-audit-v1";

    /// <summary>Computes the chain hash of an entry given the previous entry's hash.</summary>
    public static string ComputeChainHash(string? previousHash, DateTimeOffset timestamp, string user, string action,
        string? target, string? detail, bool success)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            CanonicalString(previousHash, timestamp, user, action, target, detail, success))));

    /// <summary>Computes the chain hash for <paramref name="entry"/> (its own <see cref="AuditEntry.ChainHash"/> is ignored).</summary>
    public static string ComputeChainHash(string? previousHash, AuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return ComputeChainHash(previousHash, entry.TimestampUtc, entry.User, entry.Action, entry.Target, entry.Detail, entry.Success);
    }

    /// <summary>The exact string that is hashed (exposed for documentation and tests).</summary>
    public static string CanonicalString(string? previousHash, DateTimeOffset timestamp, string user, string action,
        string? target, string? detail, bool success)
    {
        var sb = new StringBuilder(Prefix);
        Append(sb, (previousHash ?? "").ToLowerInvariant());
        Append(sb, timestamp.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        Append(sb, user ?? "");
        Append(sb, action ?? "");
        Append(sb, target ?? "");
        Append(sb, detail ?? "");
        Append(sb, success ? "1" : "0");
        return sb.ToString();
    }

    /// <summary>
    /// Verifies entries in chronological order (ascending id). Returns the id of the first entry whose stored hash does
    /// not match, or null when the whole chain is intact.
    /// </summary>
    public static long? FindFirstTampered(IEnumerable<AuditEntry> entriesInOrder, string? previousHash = null)
    {
        ArgumentNullException.ThrowIfNull(entriesInOrder);
        var prev = previousHash;
        foreach (var e in entriesInOrder)
        {
            var expected = ComputeChainHash(prev, e);
            if (!string.Equals(expected, e.ChainHash, StringComparison.OrdinalIgnoreCase)) return e.Id;
            prev = expected;
        }
        return null;
    }

    private static void Append(StringBuilder sb, string value)
        => sb.Append('|').Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
}
