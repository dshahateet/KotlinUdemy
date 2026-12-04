using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SkyNova.Core.Model;

namespace SkyNova.Core.Naming;

/// <summary>Values available to naming templates.</summary>
public sealed record NamingContext(
    string ServerName, string InstanceName, string DatabaseName, DateTimeOffset LocalTimestamp,
    BackupType BackupType, bool CopyOnly, bool NativeCompression, string JobId)
{
    public string BackupTypeToken => BackupType switch
    {
        BackupType.Full => "FULL",
        BackupType.Differential => "DIFF",
        BackupType.Log => "LOG",
        _ => "FULL",
    };
}

public static partial class TemplateEngine
{
    public static readonly IReadOnlyList<string> Tokens = new[]
    {
        "ServerName", "InstanceName", "DatabaseName", "Year", "Month", "Day", "Date", "Time", "BackupType", "CompressionType", "JobID",
    };

    [GeneratedRegex(@"\{(?<name>[A-Za-z]+)\}")]
    private static partial Regex TokenRegex();

    public static IReadOnlyList<string> FindUnknownTokens(string template)
        => TokenRegex().Matches(template).Select(m => m.Groups["name"].Value)
            .Where(t => !Tokens.Contains(t, StringComparer.OrdinalIgnoreCase)).Distinct().ToList();

    public static string Render(string template, NamingContext c)
    {
        var ts = c.LocalTimestamp;
        return TokenRegex().Replace(template, m => m.Groups["name"].Value.ToLowerInvariant() switch
        {
            "servername" => PathSanitizer.SanitizeSegment(c.ServerName),
            "instancename" => PathSanitizer.SanitizeSegment(c.InstanceName),
            "databasename" => PathSanitizer.SanitizeSegment(c.DatabaseName),
            "year" => ts.ToString("yyyy", CultureInfo.InvariantCulture),
            "month" => ts.ToString("MM", CultureInfo.InvariantCulture),
            "day" => ts.ToString("dd", CultureInfo.InvariantCulture),
            "date" => ts.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "time" => ts.ToString("HH-mm-ss", CultureInfo.InvariantCulture),
            "backuptype" => c.BackupTypeToken,
            "compressiontype" => c.NativeCompression ? "NATIVE" : "RAW",
            "jobid" => PathSanitizer.SanitizeSegment(c.JobId),
            _ => m.Value,
        });
    }
}

public static class FileNameTemplate
{
    public const string Default = "{DatabaseName}_{Date}_{Time}_{BackupType}";
    public const string BakExtension = ".bak";
    public const string LogExtension = ".trn";
    public const string PartialSuffix = ".part";

    /// <summary>Base name without extension, e.g. RIVAGE_JOR_LIVE_2026-12-04_08-00-00_FULL.</summary>
    public static string RenderBaseName(string template, NamingContext context)
    {
        var name = TemplateEngine.Render(string.IsNullOrWhiteSpace(template) ? Default : template, context);
        // A file name must not contain path separators even if the user typed them in the template.
        name = PathSanitizer.SanitizeSegment(name.Replace('/', '_').Replace('\\', '_'));
        return name.Length > 180 ? name[..180] : name;
    }

    /// <summary>".bak" for full/diff and ".trn" for log backups.</summary>
    public static string ExtensionFor(BackupType type) => type == BackupType.Log ? LogExtension : BakExtension;

    public static string Preview(string template, string databaseName = "RIVAGE_JOR_LIVE", ArchiveFormat format = ArchiveFormat.SevenZip)
    {
        var ctx = new NamingContext("Jordan-Server", "MSSQLSERVER", databaseName,
            new DateTimeOffset(2026, 12, 4, 8, 0, 0, TimeSpan.Zero), BackupType.Full, true, true, "a1b2c3d4");
        var ext = format switch
        {
            ArchiveFormat.SevenZip => ".7z", ArchiveFormat.Zip => ".zip", ArchiveFormat.Zstd => ".zst", ArchiveFormat.Gzip => ".gz",
            _ => "",
        };
        return RenderBaseName(template, ctx) + BakExtension + ext;
    }
}

public static class FolderTemplate
{
    public const string Default = "{ServerName}/{InstanceName}/{DatabaseName}/{Year}/{Month}/{Day}";

    /// <summary>Renders a relative folder path using forward slashes. Empty segments and ".." are removed.</summary>
    public static string Render(string template, NamingContext context)
    {
        var rendered = TemplateEngine.Render(string.IsNullOrWhiteSpace(template) ? "" : template, context);
        // Filter "." / ".." / blank segments before sanitizing: SanitizeSegment would turn them into "_" folders.
        var segments = rendered.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s.Trim() is { Length: > 0 } t && t != "." && t != "..")
            .Select(PathSanitizer.SanitizeSegment);
        return string.Join('/', segments);
    }
}

public static class PathSanitizer
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private const string Invalid = "<>:\"/\\|?*";

    /// <summary>Makes one path segment valid on Windows (and Linux), preserving Unicode letters (e.g. Arabic database names).</summary>
    public static string SanitizeSegment(string value)
    {
        if (string.IsNullOrEmpty(value)) return "_";
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch < 32 || Invalid.Contains(ch)) sb.Append('_');
            else sb.Append(ch);
        }
        var s = sb.ToString().Trim().TrimEnd('.', ' ');
        if (s.Length == 0) s = "_";
        var stem = s.Split('.')[0];
        if (Reserved.Contains(stem)) s = "_" + s;
        if (s.Length > 120) s = s[..120];
        return s;
    }

    /// <summary>Returns a name that does not collide with <paramref name="exists"/>, appending _2, _3…; never overwrites.</summary>
    public static string MakeUnique(string fileNameWithoutExt, string extension, Func<string, bool> exists)
    {
        var candidate = fileNameWithoutExt + extension;
        for (var i = 2; exists(candidate); i++)
        {
            if (i > 10_000) throw new IOException("Could not find a unique file name for " + fileNameWithoutExt);
            candidate = $"{fileNameWithoutExt}_{i}{extension}";
        }
        return candidate;
    }
}
