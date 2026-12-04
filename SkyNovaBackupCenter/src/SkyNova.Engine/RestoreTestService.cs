using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Core.Scheduling;

namespace SkyNova.Engine;

/// <summary>Persisted configuration of automated restore testing (settings key "restore-test").</summary>
public sealed class RestoreTestSettings
{
    public const string Key = "restore-test";
    public bool Enabled { get; set; }
    public Guid? TestServerId { get; set; }
    public ScheduleRule Schedule { get; set; } = new() { Kind = ScheduleKind.Weekly, DaysOfWeek = { DayOfWeek.Saturday }, TimesOfDay = { new TimeOnly(2, 0) } };
    public List<string> Databases { get; set; } = new();
    public bool DropAfterTest { get; set; } = true;
    public bool RunCheckDb { get; set; } = true;
    public DateTimeOffset? LastRunUtc { get; set; }
    public int RotationIndex { get; set; }
}

/// <summary>
/// Restores real backups on a dedicated test server under a unique temporary name (SkyNovaRT_…), runs DBCC CHECKDB,
/// records the result in the catalog and drops only the database it created itself (marker-checked by the gateway).
/// </summary>
public sealed class RestoreTestService(EngineContext ctx, RestoreService restore, NotificationService notify, ILogger<RestoreTestService> log) : BackgroundService
{
    public async Task<RestoreOperation> RunAsync(Guid backupId, string requestedBy, CancellationToken ct)
    {
        var settings = await ctx.Settings.GetAsync<RestoreTestSettings>(RestoreTestSettings.Key, ct).ConfigureAwait(false) ?? new RestoreTestSettings();
        var serverId = settings.TestServerId ?? throw new PlanViolationException("No restore-test server is configured.");
        var server = await ctx.Servers.GetAsync(serverId, ct).ConfigureAwait(false) ?? throw new PlanViolationException("The restore-test server no longer exists.");
        if (!server.IsRestoreTestServer) throw new PlanViolationException($"'{server.DisplayName}' is not flagged as a restore-test server; tests never run on production servers.");
        var record = await ctx.Catalog.GetAsync(backupId, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("Backup not found.");

        var name = $"SkyNovaRT_{Sanitize(record.DatabaseName)}_{Guid.NewGuid().ToString("N")[..8]}";
        RestoreOperation op;
        try
        {
            op = await restore.ExecuteAsync(new RestoreExecution
            {
                Source = new RestoreSourceRequest { BackupId = backupId }, TargetServerId = server.Id, TargetDatabaseName = name,
                DataFolder = server.RestoreTestDataFolder, LogFolder = server.RestoreTestLogFolder, IsRestoreTest = true, RequestedBy = requestedBy,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RecordAsync(record, RestoreTestResult.Failed, ct).ConfigureAwait(false);
            await notify.RestoreTestFailedAsync(record.ServerName, record.DatabaseName, ex.Message).ConfigureAwait(false);
            // If the database was created before the failure, it is ours: mark + drop (gateway re-checks everything).
            await TryDropAsync(server, name, settings.DropAfterTest).ConfigureAwait(false);
            throw;
        }

        await ctx.Sql.MarkRestoreTestDatabaseAsync(server, name, ct).ConfigureAwait(false);
        var passed = true;
        if (settings.RunCheckDb)
        {
            op.Stage = "DBCC CHECKDB";
            ctx.Events.RestoreChanged(op);
            try
            {
                op.CheckDbResult = await ctx.Sql.RunCheckDbAsync(server, name, ct).ConfigureAwait(false);
                passed = op.CheckDbResult.StartsWith("OK", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                op.CheckDbResult = "CHECKDB error: " + ex.Message;
                passed = false;
            }
        }
        op.Status = passed ? JobStatus.Completed : JobStatus.Failed;
        op.ErrorMessage = passed ? null : op.CheckDbResult;
        op.DroppedAfterTest = await TryDropAsync(server, name, settings.DropAfterTest).ConfigureAwait(false);
        op.Stage = passed ? "Passed" : "Failed";
        await ctx.Catalog.UpsertRestoreOperationAsync(op, CancellationToken.None).ConfigureAwait(false);
        ctx.Events.RestoreChanged(op);
        await RecordAsync(record, passed ? RestoreTestResult.Passed : RestoreTestResult.Failed, ct).ConfigureAwait(false);
        if (!passed) await notify.RestoreTestFailedAsync(record.ServerName, record.DatabaseName, op.CheckDbResult ?? "unknown").ConfigureAwait(false);
        return op;
    }

    private async Task<bool> TryDropAsync(SqlServerRegistration server, string name, bool drop)
    {
        if (!drop) return false;
        try
        {
            if (!await ctx.Sql.DatabaseExistsAsync(server, name, CancellationToken.None).ConfigureAwait(false)) return false;
            try { await ctx.Sql.MarkRestoreTestDatabaseAsync(server, name, CancellationToken.None).ConfigureAwait(false); } catch { /* may already be marked */ }
            await ctx.Sql.DropRestoreTestDatabaseAsync(server, name, CancellationToken.None).ConfigureAwait(false);
            await ctx.Audit.WriteAsync("system", "RestoreTestCleanup", $"{server.DisplayName}/{name}", "Dropped temporary restore-test database").ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not drop restore-test database {Db}", name);
            return false;
        }
    }

    private async Task RecordAsync(BackupRecord record, RestoreTestResult result, CancellationToken ct)
    {
        record.RestoreTest = result;
        record.RestoreTestedUtc = ctx.Clock.UtcNow;
        if (result == RestoreTestResult.Passed) record.Verification |= BackupVerificationState.RestoreTested;
        await ctx.Catalog.UpdateAsync(record, ct).ConfigureAwait(false);
    }

    private static string Sanitize(string s) => new(s.Where(c => char.IsLetterOrDigit(c) || c == '_').Take(60).ToArray());

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await TickAsync(stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "Restore test scheduler error"); }
            try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var s = await ctx.Settings.GetAsync<RestoreTestSettings>(RestoreTestSettings.Key, ct).ConfigureAwait(false);
        if (s is null || !s.Enabled || s.TestServerId is null) return;
        var now = ctx.Clock.UtcNow;
        var last = s.LastRunUtc ?? now.AddMinutes(-1);
        var next = ScheduleCalculator.GetNextOccurrence(s.Schedule, last, TimeZoneInfo.Local);
        if (next is null || next > now) return;
        s.LastRunUtc = now;
        await ctx.Settings.SetAsync(RestoreTestSettings.Key, s, ct).ConfigureAwait(false);

        // Pick the newest healthy full of the next database in rotation.
        var fulls = (await ctx.Catalog.QueryAsync(new CatalogQuery { BackupType = BackupType.Full, Take = 5000 }, ct).ConfigureAwait(false))
            .Where(r => s.Databases.Count == 0 || s.Databases.Contains(r.DatabaseName, StringComparer.OrdinalIgnoreCase)).ToList();
        var dbs = fulls.Select(r => (r.ServerId, r.DatabaseName)).Distinct().OrderBy(x => x.DatabaseName).ToList();
        if (dbs.Count == 0) return;
        var pick = dbs[s.RotationIndex % dbs.Count];
        s.RotationIndex++;
        await ctx.Settings.SetAsync(RestoreTestSettings.Key, s, ct).ConfigureAwait(false);
        var backup = fulls.Where(r => r.ServerId == pick.ServerId && r.DatabaseName == pick.DatabaseName).OrderByDescending(r => r.EndUtc).First();
        try { await RunAsync(backup.Id, "scheduler", ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Scheduled restore test failed for {Db}", backup.DatabaseName); }
    }
}

/// <summary>Benchmarks compression methods on an existing cataloged backup, offline (never touches SQL Server).</summary>
public sealed class BenchmarkService(EngineContext ctx, RestoreService restore, ILogger<BenchmarkService> log)
{
    public Guid Start(Guid backupId, IReadOnlyList<(ArchiveFormat Format, CompressionLevel Level)> candidates)
    {
        var id = Guid.NewGuid();
        _ = Task.Run(async () =>
        {
            try { await RunAsync(id, backupId, candidates, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { log.LogWarning(ex, "Benchmark {Id} failed", id); }
        });
        return id;
    }

    public async Task RunAsync(Guid benchmarkId, Guid backupId, IReadOnlyList<(ArchiveFormat Format, CompressionLevel Level)> candidates, CancellationToken ct)
    {
        var record = await ctx.Catalog.GetAsync(backupId, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("Backup not found.");
        var settings = await ctx.GetEngineSettingsAsync(ct).ConfigureAwait(false);
        var work = Path.Combine(settings.StagingFolder, "bench-" + benchmarkId.ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            var bak = await restore.PrepareBakAsync(record, null, work, ct).ConfigureAwait(false);
            var size = new FileInfo(bak).Length;
            foreach (var (format, level) in candidates)
            {
                var rec = new BenchmarkRecord { BenchmarkId = benchmarkId, BackupId = backupId, DatabaseName = record.DatabaseName, InputBytes = size, Format = format, Level = level };
                var engine = ctx.Engine(format);
                if (engine is null || !engine.IsAvailable)
                {
                    rec.Error = engine?.UnavailableReason ?? "Engine not installed";
                    await ctx.Metrics.AddBenchmarkAsync(rec, ct).ConfigureAwait(false);
                    continue;
                }
                var output = bak + "." + format + "." + level + engine.Extension;
                await ctx.Limits.Compression.EnterAsync(ct).ConfigureAwait(false);
                try
                {
                    var r = await engine.CompressAsync(bak, output, new CompressionOptions
                    {
                        Level = level, Threads = settings.CompressionThreads, MaxMemoryMb = settings.CompressionMaxMemoryMb, LowPriority = true,
                    }, null, ct).ConfigureAwait(false);
                    rec.OutputBytes = r.OutputBytes; rec.Seconds = r.Duration.TotalSeconds; rec.CpuPercent = r.CpuPercent; rec.PeakMemoryBytes = r.PeakMemoryBytes;
                    var expected = record.BackupSha256;
                    var (hash, _) = await engine.HashDecompressedAsync(output, null, ct).ConfigureAwait(false);
                    rec.Verified = string.IsNullOrEmpty(expected) || hash.Equals(expected, StringComparison.OrdinalIgnoreCase);
                    if (!rec.Verified) rec.Error = "Round-trip hash mismatch";
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { rec.Error = ex.Message; }
                finally
                {
                    ctx.Limits.Compression.Exit();
                    FileOps.TryDelete(output);
                }
                rec.CompletedUtc = ctx.Clock.UtcNow;
                await ctx.Metrics.AddBenchmarkAsync(rec, ct).ConfigureAwait(false);
                ctx.Events.Notification(new NotificationMessage(NotificationEvent.DailySummary, Severity.Info, "Benchmark step finished",
                    $"{record.DatabaseName}: {format}/{level} {(rec.Error ?? $"{Format.Bytes(rec.OutputBytes)} in {rec.Seconds:0.0}s")}"));
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* ignore */ }
        }
    }
}
