namespace SkyNova.Security.Internal;

/// <summary>".part" + atomic rename helpers; destinations are never overwritten.</summary>
internal static class AtomicFile
{
    public const string PartSuffix = ".part";

    /// <summary>Validates that <paramref name="destination"/> does not exist and returns a fresh ".part" path.</summary>
    public static string BeginPart(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var full = Path.GetFullPath(destination);
        if (File.Exists(full) || Directory.Exists(full))
            throw new IOException($"Destination '{full}' already exists; it will not be overwritten.");
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var part = full + PartSuffix;
        if (File.Exists(part)) File.Delete(part);
        return part;
    }

    public static void Commit(string part, string destination) => File.Move(part, Path.GetFullPath(destination), overwrite: false);

    public static void TryDelete(string? path)
    {
        if (path is null) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Writes <paramref name="content"/> to a temp file next to <paramref name="path"/>, flushes it to disk and atomically replaces <paramref name="path"/>.</summary>
    public static async Task WriteAllBytesReplaceAsync(string path, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var fs = new FileStream(temp, options))
            {
                await fs.WriteAsync(content, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }
            File.Move(temp, full, overwrite: true); // atomic rename/replace on NTFS and POSIX file systems
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }
}
