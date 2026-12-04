namespace SkyNova.Storage;

/// <summary>
/// Validates and joins destination-relative paths. A relative folder such as "Server/Db/2026-12" is split on '/' or '\'
/// and every segment is checked: no "." / "..", no rooted or drive-qualified paths, no characters invalid on Windows,
/// no reserved device names. Validation is identical on every OS so a plan behaves the same everywhere.
/// </summary>
public static class RemotePath
{
    private static readonly char[] Separators = ['/', '\\'];
    private static readonly char[] InvalidChars = ['<', '>', ':', '"', '|', '?', '*'];
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Splits and validates a relative folder. Null/empty means the destination root.</summary>
    /// <exception cref="ArgumentException">The folder is rooted or contains an invalid segment.</exception>
    public static IReadOnlyList<string> SplitRelativeFolder(string? relativeFolder)
    {
        if (string.IsNullOrWhiteSpace(relativeFolder)) return [];
        if (relativeFolder[0] is '/' or '\\' || Path.IsPathRooted(relativeFolder) ||
            (relativeFolder.Length >= 2 && relativeFolder[1] == ':'))
            throw new ArgumentException("The relative folder must not be an absolute or rooted path.", nameof(relativeFolder));

        var parts = relativeFolder.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts) ValidateSegment(p, nameof(relativeFolder));
        return parts;
    }

    /// <summary>Validates a single file name (no separators allowed).</summary>
    public static string ValidateFileName(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (fileName.IndexOfAny(Separators) >= 0)
            throw new ArgumentException("The file name must not contain path separators.", nameof(fileName));
        ValidateSegment(fileName, nameof(fileName));
        return fileName;
    }

    /// <summary>Joins validated segments and a file name with '/' (the provider-neutral remote path).</summary>
    public static string Join(IReadOnlyList<string> segments, string? fileName = null)
    {
        var all = fileName is null ? segments : [.. segments, fileName];
        return string.Join('/', all);
    }

    /// <summary>Maps a validated relative path ("a/b/c.bak") under <paramref name="root"/> and guarantees the result stays inside the root.</summary>
    public static string ToLocalPath(string root, string relativePath)
    {
        var segments = SplitRelativeFolder(relativePath);
        if (segments.Count == 0) throw new ArgumentException("The remote path is empty.", nameof(relativePath));
        var full = Path.GetFullPath(Path.Combine([root, .. segments]));
        EnsureUnderRoot(root, full);
        return full;
    }

    /// <summary>Maps validated folder segments under <paramref name="root"/>.</summary>
    public static string ToLocalDirectory(string root, IReadOnlyList<string> segments)
    {
        var full = Path.GetFullPath(segments.Count == 0 ? root : Path.Combine([root, .. segments]));
        EnsureUnderRoot(root, full);
        return full;
    }

    /// <summary>Returns the '/'-separated path of <paramref name="fullPath"/> relative to <paramref name="root"/>.</summary>
    public static string ToRelative(string root, string fullPath)
        => Path.GetRelativePath(root, fullPath).Replace('\\', '/');

    internal static void EnsureUnderRoot(string root, string full)
    {
        var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.Equals(r, cmp) && !full.StartsWith(r + Path.DirectorySeparatorChar, cmp))
            throw new ArgumentException("The path resolves outside the destination root.");
    }

    private static void ValidateSegment(string segment, string paramName)
    {
        if (segment is "." or "..")
            throw new ArgumentException("Path segments '.' and '..' are not allowed.", paramName);
        if (segment.Length > 255)
            throw new ArgumentException("A path segment is longer than 255 characters.", paramName);
        if (segment.IndexOfAny(InvalidChars) >= 0 || segment.Any(char.IsControl))
            throw new ArgumentException($"The path segment '{segment}' contains characters that are not allowed.", paramName);
        if (segment.EndsWith('.') || segment.EndsWith(' ') || segment.StartsWith(' '))
            throw new ArgumentException($"The path segment '{segment}' must not start with a space or end with a dot or space.", paramName);
        var stem = segment.Split('.')[0];
        if (ReservedNames.Contains(stem))
            throw new ArgumentException($"'{segment}' is a reserved device name on Windows.", paramName);
    }
}
