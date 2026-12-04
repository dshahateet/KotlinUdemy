using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Core.Retention;

namespace SkyNova.Engine;

/// <summary>
/// Periodic health work: server availability probes, database discovery (new/removed databases), storage space
/// sampling + low-space alerts, RPO monitoring, and history pruning.
/// </summary>
public sealed class HealthMonitor(EngineContext ctx, NotificationService notify, ILogger<HealthMonitor> log) : BackgroundService
{
    private DateTimeOffset _lastDiscovery = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;
    private readonly Dictionary<Guid, bool> _lastOnline = new();
    private readonly HashSet<string> _rpoAlerted = new();
    private readonly HashSet<Guid> _lowSpaceAlerted = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            var settings = await ctx.GetEngineSettingsAsync(stoppingToken).ConfigureAwait(false);
            try { await RunOnceAsync(settings, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "Health monitor error"); }
            try { await Task.Delay(settings.HealthProbeInterval, stoppingToken).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    public async Task RunOnceAsync(EngineSettings settings, CancellationToken ct)
    {
        var now = ctx.Clock.UtcNow;
        var discover = now - _lastDiscovery >= settings.DatabaseDiscoveryInterval;
        foreach (var server in (await ctx.Servers.GetAllAsync(ct).ConfigureAwait(false)).Where(s => s.Enabled))
        {
            var result = await ctx.Sql.TestConnectionAsync(server, ct).ConfigureAwait(false);
            var previous = await ctx.Servers.GetSnapshotAsync(server.Id, ct).ConfigureAwait(false);
            var snap = result.Snapshot ?? new ServerSnapshot { ServerId = server.Id, Status = ServerStatus.Offline };
            snap.ServerId = server.Id;
            if (!result.Success)
            {
                snap.Status = ServerStatus.Offline;
                snap.LastError = result.Diagnosis?.Message;
                snap.LastSuccessfulConnectionUtc = previous?.LastSuccessfulConnectionUtc;
                // keep last known facts for display
                snap.ProductVersion ??= previous?.ProductVersion; snap.Edition ??= previous?.Edition; snap.DatabaseCount = previous?.DatabaseCount ?? 0;
                snap.SupportsNativeCompression = previous?.SupportsNativeCompression ?? false; snap.SupportsBackupEncryption = previous?.SupportsBackupEncryption ?? false;
            }
            await ctx.Servers.SaveSnapshotAsync(snap, ct).ConfigureAwait(false);
            await ctx.Metrics.AddAvailabilityAsync(new AvailabilitySample(server.Id, now, result.Success, snap.LatencyMs, result.Diagnosis?.Message), ct).ConfigureAwait(false);
            if (_lastOnline.TryGetValue(server.Id, out var wasOnline) && wasOnline && !result.Success)
                await notify.ServerUnreachableAsync(server, result.Diagnosis?.Message ?? "unknown error").ConfigureAwait(false);
            _lastOnline[server.Id] = result.Success;

            if (discover && result.Success)
            {
                try
                {
                    var dbs = await ctx.Sql.GetDatabasesAsync(server, ct).ConfigureAwait(false);
                    await ctx.Servers.ReplaceDatabasesAsync(server.Id, dbs, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Database discovery failed for {Server}", server.DisplayName); }
            }
        }
        if (discover) _lastDiscovery = now;

        foreach (var dest in (await ctx.Destinations.GetAllAsync(ct).ConfigureAwait(false)).Where(d => d.Enabled))
        {
            try
            {
                var space = await ctx.Storage.Get(dest.Kind).GetSpaceAsync(dest, ct).ConfigureAwait(false);
                if (!space.Available) continue;
                await ctx.Metrics.AddStorageSampleAsync(new StorageSample(dest.Id, now, space.UsedBytes ?? (space.TotalBytes - space.FreeBytes), space.FreeBytes, space.TotalBytes), ct).ConfigureAwait(false);
                if (space.FreeBytes is { } free && free < dest.MinimumFreeBytes)
                {
                    if (_lowSpaceAlerted.Add(dest.Id)) await notify.LowStorageAsync(dest, free, dest.MinimumFreeBytes).ConfigureAwait(false);
                }
                else _lowSpaceAlerted.Remove(dest.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogDebug(ex, "Space probe failed for {Dest}", dest.Name); }
        }

        await CheckRpoAsync(settings, ct).ConfigureAwait(false);

        if (now - _lastPrune > TimeSpan.FromDays(1))
        {
            await ctx.Metrics.PruneAsync(now.AddDays(-Math.Max(30, settings.KeepJobHistoryDays)), ct).ConfigureAwait(false);
            _lastPrune = now;
        }
    }

    private async Task CheckRpoAsync(EngineSettings settings, CancellationToken ct)
    {
        var plans = await ctx.Plans.GetAllAsync(ct).ConfigureAwait(false);
        var resolver = new TargetResolver(ctx);
        var catalog = await ctx.Catalog.QueryAsync(new CatalogQuery { FromUtc = ctx.Clock.UtcNow.AddDays(-60), Take = 200_000 }, ct).ConfigureAwait(false);
        foreach (var plan in plans.Where(p => p.Enabled && !p.Paused))
        {
            var rpo = plan.RpoOverride ?? settings.DefaultRpo;
            foreach (var (serverId, db) in await resolver.ResolveAsync(plan, ct).ConfigureAwait(false))
            {
                // Recovery points: verified backups of any type (log backups extend the recoverable point).
                var newest = catalog.Where(r => r.ServerId == serverId && r.DatabaseName.Equals(db, StringComparison.OrdinalIgnoreCase)
                                                && (RetentionPlanner.IsHealthy(r) || r.BackupType == BackupType.Log))
                    .Select(r => (DateTimeOffset?)r.EndUtc).Max();
                var key = $"{serverId}|{db}";
                var age = newest is null ? TimeSpan.MaxValue : ctx.Clock.UtcNow - newest.Value;
                // Grace: a plan younger than its RPO cannot be late yet.
                if (newest is null && ctx.Clock.UtcNow - plan.CreatedUtc < rpo) continue;
                if (age > rpo)
                {
                    if (_rpoAlerted.Add(key))
                    {
                        var server = await ctx.Servers.GetAsync(serverId, ct).ConfigureAwait(false);
                        await notify.RpoExceededAsync(server?.DisplayName ?? serverId.ToString(), db, age == TimeSpan.MaxValue ? rpo : age, rpo).ConfigureAwait(false);
                    }
                }
                else _rpoAlerted.Remove(key);
            }
        }
    }
}

/// <summary>
/// Staging hygiene: removes leftovers of crashed operations (".part" files, abandoned restore/benchmark folders)
/// but never touches files referenced by unfinished jobs. Runs at start and hourly.
/// </summary>
public sealed class StagingJanitor(EngineContext ctx, ILogger<StagingJanitor> log) : BackgroundService
{
    public sealed record OrphanReport(int Files, long Bytes, List<string> Paths);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await CleanAsync(dryRun: false, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "Staging cleanup failed"); }
            try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    public async Task<OrphanReport> CleanAsync(bool dryRun, CancellationToken ct)
    {
        var settings = await ctx.GetEngineSettingsAsync(ct).ConfigureAwait(false);
        var root = settings.StagingFolder;
        var report = new OrphanReport(0, 0, new List<string>());
        if (!Directory.Exists(root)) return report;

        // Every job that is not finished, or finished but still has pending transfers, owns its folder.
        var active = await ctx.Jobs.GetActiveAsync(ct).ConfigureAwait(false);
        var pending = await ctx.Jobs.GetPendingTransfersAsync(ct).ConfigureAwait(false);
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var j in active) owned.Add(j.ShortId);
        foreach (var jobId in pending.Select(p => p.JobId).Distinct())
            if (await ctx.Jobs.GetAsync(jobId, ct).ConfigureAwait(false) is { } j) owned.Add(j.ShortId);
        var recentCutoff = DateTime.UtcNow.AddHours(-6);

        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(dir);
            if (owned.Contains(name)) continue;
            var info = new DirectoryInfo(dir);
            if (info.LastWriteTimeUtc > recentCutoff) continue; // could belong to an operation that just started
            var isOurs = name.Length == 8 && name.All(Uri.IsHexDigit) || name.StartsWith("restore-") || name.StartsWith("bench-");
            if (!isOurs) continue;
            // A finished job whose required destinations failed keeps its artifact: never delete the only copy.
            if (name.Length == 8)
            {
                var failedJob = (await ctx.Jobs.GetRecentAsync(5000, null, ct).ConfigureAwait(false)).FirstOrDefault(j => j.ShortId == name);
                if (failedJob is not null && failedJob.Status is JobStatus.Failed or JobStatus.PartialSuccess &&
                    !(await ctx.Jobs.GetTransfersAsync(failedJob.Id, ct).ConfigureAwait(false)).Any(TransferService.IsSucceeded))
                    continue;
            }
            foreach (var f in info.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                report.Paths.Add(f.FullName);
                report = report with { Files = report.Files + 1, Bytes = report.Bytes + f.Length };
            }
            if (!dryRun)
            {
                try { Directory.Delete(dir, true); log.LogInformation("Removed orphaned staging folder {Dir}", dir); }
                catch (Exception ex) { log.LogWarning(ex, "Could not remove {Dir}", dir); }
            }
        }
        return report;
    }
}
