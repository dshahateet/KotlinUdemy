using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Storage.FileSystem;

/// <summary>
/// Shared implementation for folder-based destinations (local, UNC, USB).
/// <list type="bullet">
/// <item>Upload streams with 1 MiB buffers into <c>name.part</c>, fsyncs, then commits with an atomic no-overwrite rename.</item>
/// <item>An existing final file is never overwritten (<see cref="DestinationFileExistsException"/>).</item>
/// <item>Resume continues an existing <c>.part</c> after verifying its content against the source prefix (SHA-256).</item>
/// <item><see cref="RemoteRef.Path"/> is the '/'-separated path relative to the destination root (stable across drive-letter changes).</item>
/// </list>
/// Derived classes resolve the root folder and may wrap operations (reconnect, device-loss detection) via <see cref="ExecuteAsync{T}"/>.
/// </summary>
public abstract class FileSystemStorageProviderBase : IStorageProvider
{
    /// <summary>Copy buffer size (1 MiB).</summary>
    protected const int BufferSize = 1024 * 1024;
    internal const string PartSuffix = ".part";
    private const string ResumeKind = "file";

    protected FileSystemStorageProviderBase(ILogger? logger)
    {
        Logger = logger ?? NullLogger.Instance;
    }

    protected ILogger Logger { get; }

    public abstract DestinationKind Kind { get; }

    /// <summary>Returns the absolute destination root folder. May throw <see cref="DeviceNotAvailableException"/> or <see cref="NetworkShareException"/>.</summary>
    protected abstract Task<string> ResolveRootAsync(StorageDestination destination, CancellationToken ct);

    /// <summary>
    /// Runs a file-system operation against the resolved root. Derived classes override to add reconnect/device-loss handling.
    /// <paramref name="isTransfer"/> is true for uploads/downloads that can be resumed.
    /// </summary>
    protected virtual async Task<T> ExecuteAsync<T>(StorageDestination destination, bool isTransfer,
        Func<string, CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        var root = await ResolveRootAsync(destination, ct).ConfigureAwait(false);
        return await operation(root, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ Test / space

    public virtual async Task<ProviderCheckResult> TestAsync(StorageDestination destination, CancellationToken ct)
    {
        var details = new List<string>();
        try
        {
            return await ExecuteAsync(destination, false, async (root, c) =>
            {
                if (!Directory.Exists(root))
                {
                    Directory.CreateDirectory(root);
                    details.Add("Destination folder did not exist and was created.");
                }
                else details.Add("Destination folder exists.");

                var probe = Path.Combine(root, $".skynova-probe-{Guid.NewGuid():N}.tmp");
                var payload = RandomNumberGenerator.GetBytes(64 * 1024);
                try
                {
                    await using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
                    {
                        await fs.WriteAsync(payload, c).ConfigureAwait(false);
                        fs.Flush(true);
                    }
                    details.Add("Write test succeeded.");
                    var read = await File.ReadAllBytesAsync(probe, c).ConfigureAwait(false);
                    if (!read.AsSpan().SequenceEqual(payload))
                        return Fail("Read-back test failed: the data read differs from the data written.", details);
                    details.Add("Read-back test succeeded.");
                }
                finally
                {
                    try { File.Delete(probe); details.Add("Probe file deleted."); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { details.Add("Warning: the probe file could not be deleted (delete permission missing?)."); }
                }

                var space = DiskSpace.Get(root);
                var summary = "Destination is reachable and writable.";
                if (space is { Available: true, FreeBytes: { } free })
                {
                    details.Add($"Free space: {FormatBytes(free)} of {FormatBytes(space.TotalBytes ?? 0)}.");
                    if (destination.MinimumFreeBytes > 0 && free < destination.MinimumFreeBytes)
                    {
                        summary = $"Destination is writable, but free space ({FormatBytes(free)}) is below the configured minimum ({FormatBytes(destination.MinimumFreeBytes)}).";
                        details.Add("Warning: " + summary);
                    }
                }
                else details.Add("Free space could not be determined: " + space.Detail);

                return new ProviderCheckResult { Success = true, Summary = summary, Details = details, Space = space };
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(DescribeFailure(ex), details);
        }
    }

    public virtual Task<StorageSpaceInfo> GetSpaceAsync(StorageDestination destination, CancellationToken ct)
        => ExecuteAsync(destination, false, (root, _) => Task.FromResult(DiskSpace.Get(DiskSpace.ExistingAncestor(root))), ct);

    // ------------------------------------------------------------------ Upload

    public virtual Task<UploadResult> UploadAsync(StorageDestination destination, string localFile, string relativeFolder, string fileName,
        string? resumeState, Func<string?, Task> saveResumeState, IProgress<long>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(saveResumeState);
        var segments = RemotePath.SplitRelativeFolder(relativeFolder);
        RemotePath.ValidateFileName(fileName);
        var throttle = BandwidthThrottle.FromKBps(destination.MaxBandwidthKBps);

        // The latest state is tracked so that a retry by a derived class (e.g. after reconnecting) resumes instead of restarting.
        var currentState = resumeState;
        async Task Save(string? s)
        {
            currentState = s;
            await saveResumeState(s).ConfigureAwait(false);
        }

        return ExecuteAsync(destination, true,
            (root, c) => UploadCoreAsync(root, localFile, segments, fileName, currentState, Save, throttle, progress, c), ct);
    }

    private async Task<UploadResult> UploadCoreAsync(string root, string localFile, IReadOnlyList<string> segments, string fileName,
        string? resumeState, Func<string?, Task> saveResumeState, BandwidthThrottle? throttle, IProgress<long>? progress, CancellationToken ct)
    {
        var source = new FileInfo(localFile);
        if (!source.Exists) throw new FileNotFoundException("The local file to upload does not exist.", localFile);

        var relPath = RemotePath.Join(segments, fileName);
        var targetDir = RemotePath.ToLocalDirectory(root, segments);
        var finalPath = Path.Combine(targetDir, fileName);
        var partPath = finalPath + PartSuffix;

        if (File.Exists(finalPath))
            throw new DestinationFileExistsException($"The destination already contains '{relPath}'. Existing backups are never overwritten.");

        Directory.CreateDirectory(targetDir);

        await using var src = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var hasher = new MultiHasher(HashKinds.Sha256);
        try
        {
            long offset = 0;
            var state = ResumeState.TryParse(resumeState);
            if (state is not null && state.Matches(ResumeKind, relPath, source) && File.Exists(partPath))
            {
                var partLength = new FileInfo(partPath).Length;
                if (partLength > 0 && partLength <= source.Length)
                {
                    if (await PrefixMatchesAsync(partPath, src, partLength, hasher, ct).ConfigureAwait(false))
                    {
                        offset = partLength;
                        Logger.LogInformation("Resuming upload of {File} at {Offset} bytes.", relPath, offset);
                    }
                    else
                    {
                        Logger.LogWarning("Partial file for {File} does not match the source; restarting the copy.", relPath);
                        hasher.Dispose();
                        hasher = new MultiHasher(HashKinds.Sha256);
                    }
                }
            }

            return await CopyAsync(hasher, offset).ConfigureAwait(false);
        }
        finally
        {
            hasher.Dispose();
        }

        async Task<UploadResult> CopyAsync(MultiHasher h, long start)
        {
            var remaining = source.Length - start;
            var space = DiskSpace.Get(targetDir);
            if (space is { Available: true, FreeBytes: { } free } && free < remaining)
                throw new IOException($"Not enough free space at the destination: {FormatBytes(remaining)} required, {FormatBytes(free)} available.");

            await saveResumeState(ResumeState.For(ResumeKind, relPath, source).Serialize()).ConfigureAwait(false);

            await using (var part = new FileStream(partPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
            {
                part.SetLength(start);
                part.Position = start;
                src.Position = start;
                Stream reader = throttle is null ? src : new ThrottledStream(src, throttle, leaveOpen: true);
                var buffer = new byte[BufferSize];
                var position = start;
                progress?.Report(position);
                while (true)
                {
                    var n = await reader.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (n == 0) break;
                    h.Append(buffer.AsSpan(0, n));
                    await part.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    position += n;
                    progress?.Report(position);
                }

                await part.FlushAsync(ct).ConfigureAwait(false);
                part.Flush(flushToDisk: true);
                if (part.Length != source.Length)
                    throw new IOException("The local file changed while it was being copied.");
            }

            try
            {
                File.Move(partPath, finalPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(finalPath))
            {
                throw new DestinationFileExistsException($"The destination already contains '{relPath}'. Existing backups are never overwritten.");
            }

            await saveResumeState(null).ConfigureAwait(false);
            var hashes = h.GetResults();
            return new UploadResult
            {
                Remote = new RemoteRef(relPath),
                Size = source.Length,
                ProviderChecksum = hashes.Sha256Hex,
                ProviderChecksumAlgorithm = "sha256",
            };
        }
    }

    /// <summary>Hashes the existing partial file and the same-length source prefix; on match the source prefix stays in <paramref name="hasher"/>.</summary>
    private static async Task<bool> PrefixMatchesAsync(string partPath, FileStream src, long length, MultiHasher hasher, CancellationToken ct)
    {
        using var partHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var srcHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var part = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var a = new byte[BufferSize];
        var b = new byte[BufferSize];
        src.Position = 0;
        long done = 0;
        while (done < length)
        {
            var want = (int)Math.Min(BufferSize, length - done);
            await part.ReadExactlyAsync(a.AsMemory(0, want), ct).ConfigureAwait(false);
            await src.ReadExactlyAsync(b.AsMemory(0, want), ct).ConfigureAwait(false);
            partHash.AppendData(a, 0, want);
            srcHash.AppendData(b, 0, want);
            hasher.Append(b.AsSpan(0, want));
            done += want;
        }
        return CryptographicOperations.FixedTimeEquals(partHash.GetHashAndReset(), srcHash.GetHashAndReset());
    }

    // ------------------------------------------------------------------ Verify / download / delete / list

    public virtual Task<VerifyResult> VerifyAsync(StorageDestination destination, RemoteRef remote, long expectedSize, string expectedSha256,
        bool allowDownload, CancellationToken ct)
        => ExecuteAsync(destination, false, async (root, c) =>
        {
            var path = MapRemote(root, remote);
            var fi = new FileInfo(path);
            if (!fi.Exists) return new VerifyResult { Success = false, Method = "sha256", Detail = "The file does not exist at the destination." };
            if (fi.Length != expectedSize)
                return new VerifyResult { Success = false, Method = "size", Detail = $"Size mismatch: expected {expectedSize} bytes, found {fi.Length}." };

            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, c).ConfigureAwait(false));
            var ok = string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
            return new VerifyResult
            {
                Success = ok,
                Method = "sha256",
                Detail = ok ? "Size and SHA-256 match." : "SHA-256 mismatch: the destination copy is corrupt.",
            };
        }, ct);

    public virtual Task DownloadAsync(StorageDestination destination, RemoteRef remote, string localFile, IProgress<long>? progress, CancellationToken ct)
        => ExecuteAsync(destination, true, async (root, c) =>
        {
            var path = MapRemote(root, remote);
            if (File.Exists(localFile)) throw new IOException("The local target file already exists.");
            var part = localFile + PartSuffix;
            await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
            {
                var buffer = new byte[BufferSize];
                long total = 0;
                int n;
                while ((n = await input.ReadAsync(buffer, c).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), c).ConfigureAwait(false);
                    total += n;
                    progress?.Report(total);
                }
                output.Flush(true);
            }
            File.Move(part, localFile, overwrite: false);
            return true;
        }, ct);

    public virtual Task DeleteAsync(StorageDestination destination, RemoteRef remote, CancellationToken ct)
        => ExecuteAsync(destination, false, (root, _) =>
        {
            var path = MapRemote(root, remote);
            if (Directory.Exists(path)) throw new InvalidOperationException("Refusing to delete a directory; only backup files can be deleted.");
            if (File.Exists(path)) File.Delete(path);
            return Task.FromResult(true);
        }, ct);

    public virtual async IAsyncEnumerable<RemoteFileInfo> ListAsync(StorageDestination destination, string suffix,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var files = await ExecuteAsync(destination, false, (root, c) =>
        {
            var list = new List<RemoteFileInfo>();
            if (!Directory.Exists(root)) return Task.FromResult(list);
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
            foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", options))
            {
                c.ThrowIfCancellationRequested();
                if (!f.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                if (f.Name.EndsWith(PartSuffix, StringComparison.OrdinalIgnoreCase) && !suffix.EndsWith(PartSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new RemoteFileInfo(new RemoteRef(RemotePath.ToRelative(root, f.FullName)), f.Name, f.Length, f.LastWriteTimeUtc));
            }
            return Task.FromResult(list);
        }, ct).ConfigureAwait(false);

        foreach (var f in files) yield return f;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Maps a <see cref="RemoteRef"/> (relative path; absolute paths are accepted only inside the root) to a local path.</summary>
    protected static string MapRemote(string root, RemoteRef remote)
    {
        ArgumentNullException.ThrowIfNull(remote);
        if (Path.IsPathFullyQualified(remote.Path))
        {
            var full = Path.GetFullPath(remote.Path);
            RemotePath.EnsureUnderRoot(root, full);
            return full;
        }
        return RemotePath.ToLocalPath(root, remote.Path);
    }

    /// <summary>User-facing description of a failure (no secrets).</summary>
    protected virtual string DescribeFailure(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Access denied. Grant the service account (LocalSystem or the configured gMSA) modify permission on the destination folder.",
        DirectoryNotFoundException => "The destination folder or one of its parents does not exist and could not be created.",
        _ => ex.Message,
    };

    private static ProviderCheckResult Fail(string summary, List<string> details)
        => new() { Success = false, Summary = summary, Details = details };

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:0.##} {units[i]}";
    }
}
