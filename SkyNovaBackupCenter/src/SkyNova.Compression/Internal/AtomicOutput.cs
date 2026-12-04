namespace SkyNova.Compression.Internal;

/// <summary>
/// Helpers for the "write to <c>destination.part</c>, then atomically rename" pattern used by every engine.
/// An existing destination is never overwritten.
/// </summary>
internal static class AtomicOutput
{
    public const string PartSuffix = ".part";

    /// <summary>Validates the destination and returns the temporary ".part" path (any stale ".part" is removed).</summary>
    public static string Begin(string destinationFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFile);
        var full = Path.GetFullPath(destinationFile);
        if (File.Exists(full) || Directory.Exists(full))
            throw new IOException($"Destination '{full}' already exists; it will not be overwritten.");
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var part = full + PartSuffix;
        if (File.Exists(part)) File.Delete(part); // stale leftover from an interrupted run
        return part;
    }

    /// <summary>Atomically renames the completed ".part" file to the destination (never overwrites).</summary>
    public static void Commit(string partFile, string destinationFile)
        => File.Move(partFile, Path.GetFullPath(destinationFile), overwrite: false);

    /// <summary>Best-effort removal of a ".part" file after failure or cancellation.</summary>
    public static void TryDelete(string? partFile)
    {
        if (partFile is null) return;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (File.Exists(partFile)) File.Delete(partFile);
                return;
            }
            catch (IOException) { Thread.Sleep(50 * (attempt + 1)); }
            catch (UnauthorizedAccessException) { Thread.Sleep(50 * (attempt + 1)); }
        }
    }
}
