using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Engine;

/// <summary>Bundle of the collaborators every engine component needs (keeps constructors readable).</summary>
public sealed class EngineContext(
    IServerRepository servers, IPlanRepository plans, IDestinationRepository destinations, IJobRepository jobs,
    ICatalogRepository catalog, ISettingsRepository settings, IMetricsRepository metrics, IAuditLog audit,
    ISqlServerGateway sql, IStorageProviderFactory storage, IEnumerable<ICompressionEngine> compressionEngines,
    IArtifactEncryptor encryptor, ICompressionSampler sampler, ISecretStore secrets, INotificationDispatcher notifications,
    IEngineEvents events, ProgressTracker progress, DatabaseLockManager locks, EngineLimits limits, IClock clock, ILoggerFactory loggerFactory)
{
    public EngineLimits Limits { get; } = limits;
    public IServerRepository Servers { get; } = servers;
    public IPlanRepository Plans { get; } = plans;
    public IDestinationRepository Destinations { get; } = destinations;
    public IJobRepository Jobs { get; } = jobs;
    public ICatalogRepository Catalog { get; } = catalog;
    public ISettingsRepository Settings { get; } = settings;
    public IMetricsRepository Metrics { get; } = metrics;
    public IAuditLog Audit { get; } = audit;
    public ISqlServerGateway Sql { get; } = sql;
    public IStorageProviderFactory Storage { get; } = storage;
    public IReadOnlyList<ICompressionEngine> CompressionEngines { get; } = compressionEngines.ToList();
    public IArtifactEncryptor Encryptor { get; } = encryptor;
    public ICompressionSampler Sampler { get; } = sampler;
    public ISecretStore Secrets { get; } = secrets;
    public INotificationDispatcher Notifications { get; } = notifications;
    public IEngineEvents Events { get; } = events;
    public ProgressTracker Progress { get; } = progress;
    public DatabaseLockManager Locks { get; } = locks;
    public IClock Clock { get; } = clock;
    public ILoggerFactory LoggerFactory { get; } = loggerFactory;

    public async Task<EngineSettings> GetEngineSettingsAsync(CancellationToken ct = default) =>
        await Settings.GetAsync<EngineSettings>(EngineSettings.Key, ct).ConfigureAwait(false) ?? new EngineSettings();

    public ICompressionEngine? Engine(ArchiveFormat f) => CompressionEngines.FirstOrDefault(e => e.Format == f);

    /// <summary>Writes a job log line (persisted + structured log). Never pass secrets.</summary>
    public async Task LogAsync(BackupJob job, Severity severity, string message, CancellationToken ct = default)
    {
        try
        {
            await Jobs.AppendLogAsync(new JobLogEntry { JobId = job.Id, Severity = severity, Stage = job.Stage, Message = message, TimestampUtc = Clock.UtcNow }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LoggerFactory.CreateLogger("SkyNova.Engine").LogWarning(ex, "Could not persist job log entry");
        }
        var level = severity switch { Severity.Error => LogLevel.Error, Severity.Warning => LogLevel.Warning, _ => LogLevel.Information };
        LoggerFactory.CreateLogger("SkyNova.Engine.Job").Log(level, "[{JobId}] {Database} {Stage}: {Message}", job.ShortId, job.DatabaseName, job.Stage, message);
    }

    public async Task SaveJobAsync(BackupJob job)
    {
        await Jobs.UpdateAsync(job, CancellationToken.None).ConfigureAwait(false);
        Events.JobChanged(job);
    }
}

public static class FileOps
{
    private const int Buffer = 1024 * 1024;

    public static async Task<string> Sha256Async(string path, IProgress<long>? progress, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, Buffer, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[Buffer];
        long total = 0;
        int n;
        while ((n = await fs.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buf, 0, n);
            total += n;
            progress?.Report(total);
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    /// <summary>Copies to destination via a ".part" file, hashing the bytes read; fsyncs and atomically renames. Never overwrites.</summary>
    public static async Task<(string Sha256, long Length)> CopyWithHashAsync(string source, string destination, IProgress<long>? progress, CancellationToken ct)
    {
        if (File.Exists(destination)) throw new IOException("Destination already exists: " + destination);
        var part = destination + ".part";
        if (File.Exists(part)) File.Delete(part);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        try
        {
            await using (var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, Buffer, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var dst = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, Buffer, FileOptions.Asynchronous))
            {
                var buf = new byte[Buffer];
                int n;
                while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    sha.AppendData(buf, 0, n);
                    await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    total += n;
                    progress?.Report(total);
                }
                await dst.FlushAsync(ct).ConfigureAwait(false);
                dst.Flush(flushToDisk: true);
            }
            File.Move(part, destination, overwrite: false);
        }
        catch
        {
            TryDelete(part);
            throw;
        }
        return (Convert.ToHexStringLower(sha.GetHashAndReset()), total);
    }

    public static bool TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try { if (File.Exists(path)) { File.Delete(path); return true; } }
        catch { /* best effort; orphan cleanup will retry */ }
        return false;
    }

    public static long SizeOrZero(string? path) => path is not null && File.Exists(path) ? new FileInfo(path).Length : 0;
}

/// <summary>Runtime concurrency limits (resized when engine settings change).</summary>
public sealed class EngineLimits
{
    public DynamicLimiter Backups { get; } = new(2);
    public DynamicLimiter Compression { get; } = new(1);
    public DynamicLimiter Transfers { get; } = new(3);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DynamicLimiter> _perServer = new();
    public int PerServerCapacity { get; private set; } = 1;
    /// <summary>Global transfer bandwidth cap (KB/s, 0 = unlimited), shared evenly by the concurrent transfer slots.</summary>
    public int GlobalBandwidthKBps { get; private set; }

    /// <summary>Effective cap for one transfer: the stricter of the destination's own cap and its share of the global cap.</summary>
    public int EffectiveBandwidthKBps(int destinationKBps)
    {
        var share = GlobalBandwidthKBps > 0 ? Math.Max(1, GlobalBandwidthKBps / Math.Max(1, Transfers.Capacity)) : 0;
        if (share == 0) return destinationKBps;
        return destinationKBps > 0 ? Math.Min(destinationKBps, share) : share;
    }

    public DynamicLimiter ForServer(Guid serverId) => _perServer.GetOrAdd(serverId, _ => new DynamicLimiter(PerServerCapacity));

    public void Apply(EngineSettings s)
    {
        Backups.SetCapacity(s.MaxConcurrentBackups);
        Compression.SetCapacity(s.MaxConcurrentCompressions);
        Transfers.SetCapacity(s.MaxConcurrentTransfers);
        PerServerCapacity = Math.Max(1, s.MaxConcurrentBackupsPerServer);
        GlobalBandwidthKBps = Math.Max(0, s.GlobalBandwidthKBps);
        foreach (var l in _perServer.Values) l.SetCapacity(PerServerCapacity);
    }
}
