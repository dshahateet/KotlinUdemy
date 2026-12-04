using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Engine;

/// <summary>Receives engine events (the service forwards them to connected desktop apps).</summary>
public interface IEngineEvents
{
    void JobProgress(JobProgress progress);
    void JobChanged(BackupJob job);
    void Notification(NotificationMessage message);
    void RestoreChanged(RestoreOperation operation);
}

public sealed class NullEngineEvents : IEngineEvents
{
    public void JobProgress(JobProgress progress) { }
    public void JobChanged(BackupJob job) { }
    public void Notification(NotificationMessage message) { }
    public void RestoreChanged(RestoreOperation operation) { }
}

/// <summary>Estimates achievable extra compression by sampling a file (implemented by the compression module).</summary>
public interface ICompressionSampler
{
    Task<double> EstimateSavingsPercentAsync(string file, CancellationToken ct);
}

/// <summary>Live per-job progress kept in memory; throttles event publication to ~4/s per job.</summary>
public sealed class ProgressTracker(IEngineEvents events, IClock clock)
{
    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();

    private sealed class Entry
    {
        public required BackupJob Job;
        public required string ServerName;
        public DateTimeOffset Started;
        public JobStage Stage;
        public double? Percent;
        public double? Bps;
        public long? Current;
        public string? Destination;
        public string? Message;
        public DateTimeOffset LastPublish;
        public DateTimeOffset StageStarted;
        public long StageBytesTotal;
    }

    public void Begin(BackupJob job, string serverName)
    {
        var now = clock.UtcNow;
        _entries[job.Id] = new Entry { Job = job, ServerName = serverName, Started = job.StartedUtc ?? now, Stage = job.Stage, StageStarted = now };
        Publish(job.Id, force: true);
    }

    public void Stage(Guid jobId, JobStage stage, string? message = null, long stageBytesTotal = 0, string? destination = null)
    {
        if (!_entries.TryGetValue(jobId, out var e)) return;
        e.Stage = stage; e.Percent = null; e.Bps = null; e.Current = null; e.Message = message; e.Destination = destination;
        e.StageStarted = clock.UtcNow; e.StageBytesTotal = stageBytesTotal;
        Publish(jobId, force: true);
    }

    /// <summary>Reports byte-based progress; percent is derived only when the total is known.</summary>
    public void Bytes(Guid jobId, long processed, string? destination = null)
    {
        if (!_entries.TryGetValue(jobId, out var e)) return;
        var elapsed = (clock.UtcNow - e.StageStarted).TotalSeconds;
        e.Current = processed;
        e.Bps = elapsed > 0.5 ? processed / elapsed : null;
        e.Percent = e.StageBytesTotal > 0 ? Math.Min(100, 100.0 * processed / e.StageBytesTotal) : null;
        if (destination is not null) e.Destination = destination;
        Publish(jobId, force: false);
    }

    public void Percent(Guid jobId, double percent, string? message = null)
    {
        if (!_entries.TryGetValue(jobId, out var e)) return;
        e.Percent = Math.Clamp(percent, 0, 100);
        var elapsed = (clock.UtcNow - e.StageStarted).TotalSeconds;
        if (e.StageBytesTotal > 0 && elapsed > 0.5) e.Bps = e.StageBytesTotal * (percent / 100.0) / elapsed;
        if (message is not null) e.Message = message;
        Publish(jobId, force: false);
    }

    public void End(Guid jobId)
    {
        if (_entries.TryRemove(jobId, out var e)) Publish(e, force: true);
    }

    public IReadOnlyList<JobProgress> Snapshot() => _entries.Values.Select(Build).ToList();

    private void Publish(Guid id, bool force)
    {
        if (_entries.TryGetValue(id, out var e)) Publish(e, force);
    }

    private void Publish(Entry e, bool force)
    {
        var now = clock.UtcNow;
        if (!force && (now - e.LastPublish).TotalMilliseconds < 250) return;
        e.LastPublish = now;
        events.JobProgress(Build(e));
    }

    private JobProgress Build(Entry e)
    {
        var now = clock.UtcNow;
        TimeSpan? remaining = null;
        if (e.Percent is > 0 and < 100)
        {
            var stageElapsed = now - e.StageStarted;
            remaining = TimeSpan.FromSeconds(stageElapsed.TotalSeconds * (100 - e.Percent.Value) / e.Percent.Value);
        }
        return new JobProgress(e.Job.Id, e.Job.ServerId, e.Job.DatabaseName, e.Job.PlanName, e.Job.BackupType, e.Stage, e.Job.Status,
            e.Percent, e.Bps, e.Job.BackupSizeBytes ?? e.Job.DatabaseSizeBytes, e.Current ?? e.Job.ArtifactSizeBytes, now - e.Started, remaining,
            e.Destination, e.Message);
    }
}

/// <summary>Per-database locks: at most one full/differential and one log job per database at a time (SQL Server allows a log backup concurrently with a full).</summary>
public sealed class DatabaseLockManager
{
    private readonly ConcurrentDictionary<string, byte> _held = new(StringComparer.OrdinalIgnoreCase);

    private static string Key(Guid serverId, string db, BackupType type) => $"{serverId:N}|{db}|{(type == BackupType.Log ? "log" : "data")}";

    public bool TryAcquire(Guid serverId, string db, BackupType type) => _held.TryAdd(Key(serverId, db, type), 0);
    public void Release(Guid serverId, string db, BackupType type) => _held.TryRemove(Key(serverId, db, type), out _);
    public bool IsHeld(Guid serverId, string db, BackupType type) => _held.ContainsKey(Key(serverId, db, type));

    /// <summary>Restore/benchmark operations lock the whole database.</summary>
    public bool TryAcquireExclusive(Guid serverId, string db)
    {
        if (!TryAcquire(serverId, db, BackupType.Full)) return false;
        if (!TryAcquire(serverId, db, BackupType.Log)) { Release(serverId, db, BackupType.Full); return false; }
        return true;
    }

    public void ReleaseExclusive(Guid serverId, string db)
    {
        Release(serverId, db, BackupType.Full);
        Release(serverId, db, BackupType.Log);
    }
}

/// <summary>Counting limiter whose capacity can change at runtime (settings edits apply without restart).</summary>
public sealed class DynamicLimiter(int capacity)
{
    private readonly object _gate = new();
    private int _inUse;
    public int Capacity { get; private set; } = Math.Max(1, capacity);
    public int InUse { get { lock (_gate) return _inUse; } }

    public void SetCapacity(int capacity) { lock (_gate) Capacity = Math.Max(1, capacity); }

    public bool TryEnter()
    {
        lock (_gate)
        {
            if (_inUse >= Capacity) return false;
            _inUse++;
            return true;
        }
    }

    public async Task EnterAsync(CancellationToken ct)
    {
        while (!TryEnter()) await Task.Delay(250, ct).ConfigureAwait(false);
    }

    public void Exit() { lock (_gate) _inUse = Math.Max(0, _inUse - 1); }
}

/// <summary>Translates between the folder as SQL Server sees it and as the Backup Center sees it.</summary>
public static class PathMapper
{
    public static char ServerSeparator(string serverFolder) =>
        serverFolder.Contains('\\') || serverFolder.Length >= 2 && serverFolder[1] == ':' ? '\\' : '/';

    public static string CombineServer(string serverFolder, string fileName)
    {
        var sep = ServerSeparator(serverFolder);
        return serverFolder.TrimEnd('\\', '/') + sep + fileName;
    }

    public static string ServerFolder(SqlServerRegistration s) =>
        s.ServerBackupFolder ?? throw new InvalidOperationException($"Server '{s.DisplayName}' has no backup staging folder configured.");

    public static string CenterFolder(SqlServerRegistration s) => s.StagingMode switch
    {
        StagingMode.DirectUncShare => s.CenterAccessFolder ?? s.ServerBackupFolder ?? throw new InvalidOperationException($"Server '{s.DisplayName}' has no share configured."),
        StagingMode.SameMachine => s.CenterAccessFolder ?? s.ServerBackupFolder ?? throw new InvalidOperationException($"Server '{s.DisplayName}' has no folder configured."),
        _ => s.CenterAccessFolder ?? throw new InvalidOperationException($"Server '{s.DisplayName}' has no Backup Center access path (UNC) configured for its local staging folder."),
    };

    public static string CenterPathFor(SqlServerRegistration s, string fileName) => Path.Combine(CenterFolder(s), fileName);
    public static string ServerPathFor(SqlServerRegistration s, string fileName) => CombineServer(ServerFolder(s), fileName);
}

public static class DiskSpace
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string lpDirectoryName, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);

    /// <summary>Free bytes available to the caller for a local or UNC folder; null when it cannot be determined.</summary>
    public static (long? Free, long? Total) Get(string folder)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var path = folder.EndsWith('\\') ? folder : folder + "\\";
                if (GetDiskFreeSpaceExW(path, out var free, out var total, out _)) return ((long)free, (long)total);
                return (null, null);
            }
            var full = Path.GetFullPath(folder);
            var drive = DriveInfo.GetDrives().Where(d => full.StartsWith(d.RootDirectory.FullName, StringComparison.Ordinal))
                .OrderByDescending(d => d.RootDirectory.FullName.Length).FirstOrDefault();
            return drive is null ? (null, null) : (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch { return (null, null); }
    }
}

/// <summary>Classifies failures as transient (retry) or permanent (fail fast with a clear reason).</summary>
public static class ErrorClassifier
{
    public static (bool Transient, string Category) Classify(Exception ex)
    {
        if (ex is OperationCanceledException) return (false, "Cancelled");
        if (ex is DeviceNotAvailableException) return (true, "DeviceNotAvailable");
        if (ex is UnauthorizedAccessException) return (false, "Permission");
        if (ex is InsufficientSpaceException) return (true, "Storage");
        if (ex is PlanViolationException) return (false, "Policy");
        if (ex is IntegrityException) return (true, "Integrity");
        var typeName = ex.GetType().Name;
        switch (typeName)
        {
            case "SqlOperationRefusedException": return (false, "Policy");          // a safety rule refused before anything ran
            case "SqlServerConfigurationException": return (false, "Configuration");
            case "DestinationFileExistsException": return (false, "Conflict");     // never overwrite
            case "StorageIntegrityException": return (true, "Integrity");
            case "ArtifactAuthenticationException": return (false, "Encryption");
            case "CloudAuthExpiredException": return (false, "CloudAuth");
            case "NetworkShareException": return (true, "Network");
        }
        if (typeName is "SqlException" or "SqlGatewayException")
        {
            var number = (int?)(ex.GetType().GetProperty("Number") ?? ex.GetType().GetProperty("SqlErrorNumber"))?.GetValue(ex) ?? 0;
            return number switch
            {
                18456 or 229 or 262 or 15247 or 916 => (false, "SqlPermission"),
                4208 => (false, "SqlConfiguration"),
                3035 => (false, "SqlConfiguration"),
                911 => (false, "DatabaseNotFound"),
                3201 when ex.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("(5)") => (false, "SqlServicePermission"),
                _ => (true, "Sql"),
            };
        }
        if (ex is IOException io)
        {
            const int ERROR_DISK_FULL = 112, ERROR_HANDLE_DISK_FULL = 39;
            var code = io.HResult & 0xFFFF;
            if (code is ERROR_DISK_FULL or ERROR_HANDLE_DISK_FULL) return (true, "Storage");
            return (true, "IO");
        }
        if (ex is HttpRequestException or TimeoutException) return (true, "Network");
        if (ex is ArgumentException) return (false, "BadRequest");
        if (ex is System.Security.Cryptography.CryptographicException) return (false, "Encryption");
        return (true, "Unknown");
    }
}

public sealed class InsufficientSpaceException(string message) : IOException(message);
public sealed class PlanViolationException(string message) : InvalidOperationException(message);
public sealed class IntegrityException(string message) : Exception(message);

public static class ResourceProbe
{
    public static long AvailableMemoryBytes()
    {
        var info = GC.GetGCMemoryInfo();
        var free = info.TotalAvailableMemoryBytes - info.MemoryLoadBytes;
        return Math.Max(0, free);
    }

    public static double ProcessCpuPercent(Process p, TimeSpan cpuBefore, DateTimeOffset wallStart)
    {
        try
        {
            p.Refresh();
            var cpu = (p.TotalProcessorTime - cpuBefore).TotalSeconds;
            var wall = (DateTimeOffset.UtcNow - wallStart).TotalSeconds;
            return wall <= 0 ? 0 : Math.Min(100, 100.0 * cpu / wall / Environment.ProcessorCount);
        }
        catch { return 0; }
    }
}
