using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using SkyNova.Core.Model;

namespace SkyNova.SqlServer.Internal;

/// <summary>Parses BACKUP/RESTORE "STATS" informational messages (msg 3211: "N percent processed.").</summary>
internal static class SqlProgressParser
{
    public const int PercentProcessedMessage = 3211;

    /// <summary>Returns the percent value for a progress message, independent of the server language.</summary>
    public static double? TryParse(int number, string? message)
    {
        if (string.IsNullOrEmpty(message)) return null;
        var looksLikeProgress = number == PercentProcessedMessage
            || message.Contains("percent processed", StringComparison.OrdinalIgnoreCase);
        if (!looksLikeProgress) return null;
        var i = 0;
        while (i < message.Length && !char.IsDigit(message[i])) i++;
        var start = i;
        while (i < message.Length && char.IsDigit(message[i])) i++;
        if (i == start) return null;
        return int.TryParse(message.AsSpan(start, i - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? Math.Clamp(v, 0, 100)
            : null;
    }
}

/// <summary>Identifier/value validation and path utilities. Identifiers are only ever quoted with <see cref="QuoteName"/> or server-side QUOTENAME.</summary>
internal static class SqlNames
{
    public static readonly IReadOnlySet<string> SystemDatabases =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "master", "model", "msdb", "tempdb", "mssqlsystemresource", "distribution" };

    /// <summary>Equivalent of T-SQL QUOTENAME(name, '[') for sysname values.</summary>
    public static string QuoteName(string name)
    {
        ValidateSysname(name, nameof(name));
        return "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    public static void ValidateSysname(string? name, string paramName)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A name is required.", paramName);
        if (name.Length > 128) throw new ArgumentException("Names are limited to 128 characters.", paramName);
        if (name.Any(c => c == '\0' || char.IsControl(c))) throw new ArgumentException("Names must not contain control characters.", paramName);
    }

    public static void ValidatePath(string? path, string paramName)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A server-side path is required.", paramName);
        if (path.Length > 1024) throw new ArgumentException("The path is too long.", paramName);
        if (path.Any(c => c == '\0' || char.IsControl(c))) throw new ArgumentException("The path contains control characters.", paramName);
    }

    /// <summary>Joins a server-side folder and file name using the folder's own separator ('\' for Windows paths, '/' for Linux paths).</summary>
    public static string CombineServerPath(string folder, string fileName)
    {
        var sep = DetectSeparator(folder);
        var f = folder.TrimEnd('\\', '/');
        return f + sep + fileName; // root "/" becomes "" + "/" + name
    }

    public static char DetectSeparator(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || (path.Length >= 2 && path[1] == ':')) return '\\';
        if (path.Contains('\\')) return '\\';
        if (path.Contains('/')) return '/';
        return '\\';
    }

    /// <summary>Makes a string safe as a file name on Windows and Linux.</summary>
    public static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c) ? '_' : c);
        var s = sb.ToString().Trim().TrimEnd('.');
        return s.Length == 0 ? "file" : s;
    }
}

/// <summary>Column-name based reader access, tolerant of columns that differ between SQL Server versions.</summary>
internal sealed class RowReader
{
    private readonly SqlDataReader _r;
    private readonly Dictionary<string, int> _ordinals;

    public RowReader(SqlDataReader reader)
    {
        _r = reader;
        _ordinals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < reader.FieldCount; i++) _ordinals.TryAdd(reader.GetName(i), i);
    }

    public bool Has(string column) => _ordinals.ContainsKey(column);

    public object? Raw(string column) =>
        _ordinals.TryGetValue(column, out var i) && !_r.IsDBNull(i) ? _r.GetValue(i) : null;

    public string? String(string column) => Raw(column) is { } v ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
    public int? Int(string column) => Raw(column) is { } v ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : null;
    public long? Long(string column) => Raw(column) is { } v ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : null;
    public decimal? Decimal(string column) => Raw(column) is { } v ? Convert.ToDecimal(v, CultureInfo.InvariantCulture) : null;
    public bool? Bool(string column) => Raw(column) switch
    {
        null => null,
        bool b => b,
        string s => s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase),
        var v => Convert.ToInt32(v, CultureInfo.InvariantCulture) != 0,
    };
    public DateTime? DateTime(string column) => Raw(column) is { } v ? Convert.ToDateTime(v, CultureInfo.InvariantCulture) : null;
    public Guid? Guid(string column) => Raw(column) switch
    {
        null => null,
        Guid g => g,
        var v => System.Guid.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out var g) ? g : null,
    };
}

/// <summary>Parameter factory: every value sent to SQL Server goes through a typed SqlParameter.</summary>
internal static class Sp
{
    public static SqlParameter Name(string name, string value) =>
        new(name, SqlDbType.NVarChar, 128) { Value = value };

    public static SqlParameter Path(string name, string value) =>
        new(name, SqlDbType.NVarChar, 4000) { Value = value };

    public static SqlParameter Text(string name, string? value, int size) =>
        new(name, SqlDbType.NVarChar, size) { Value = (object?)value ?? DBNull.Value };

    public static SqlParameter Int(string name, int value) =>
        new(name, SqlDbType.Int) { Value = value };

    public static SqlParameter DateTime2(string name, DateTime value) =>
        new(name, SqlDbType.DateTime2) { Value = value, Scale = 7 };
}

/// <summary>Derives target physical file names for RESTORE ... WITH MOVE.</summary>
internal static class RestoreFilePlanner
{
    public sealed record Move(string LogicalName, string PhysicalName, string Type);

    public static IReadOnlyList<Move> Plan(
        string targetDatabase,
        IReadOnlyList<BackupFileEntry> backupFiles,
        IReadOnlyList<BackupFileEntry> overrides,
        string dataFolder,
        string logFolder)
    {
        var result = new List<Move>(backupFiles.Count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var firstData = true;
        var safeDb = SqlNames.SanitizeFileName(targetDatabase);

        foreach (var file in backupFiles)
        {
            var type = string.IsNullOrEmpty(file.Type) ? "D" : file.Type.Trim().ToUpperInvariant();
            var explicitTarget = overrides.FirstOrDefault(o =>
                string.Equals(o.LogicalName, file.LogicalName, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(o.PhysicalName));

            string physical;
            if (explicitTarget is not null)
            {
                physical = explicitTarget.PhysicalName.Trim();
                if (!used.Add(physical))
                    throw new ArgumentException($"Two database files would be restored to the same path '{physical}'.");
            }
            else
            {
                var ext = type switch
                {
                    "L" => ".ldf",
                    "D" => firstData ? ".mdf" : ".ndf",
                    _ => "", // FILESTREAM ('S') / full-text ('F') containers are folders
                };
                var folder = type == "L" ? logFolder : dataFolder;
                var stem = $"{safeDb}_{SqlNames.SanitizeFileName(file.LogicalName)}";
                physical = SqlNames.CombineServerPath(folder, stem + ext);
                for (var n = 2; !used.Add(physical); n++)
                    physical = SqlNames.CombineServerPath(folder, $"{stem}_{n}{ext}");
            }
            if (type == "D") firstData = false;
            result.Add(new Move(file.LogicalName, physical, type));
        }
        return result;
    }
}
