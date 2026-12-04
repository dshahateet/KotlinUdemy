using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SkyNova.Core.Model;
using SkyNova.Core.Scheduling;

namespace SkyNova.Engine;

/// <summary>Resolves which databases a plan targets right now.</summary>
public sealed class TargetResolver(EngineContext ctx)
{
    private static readonly HashSet<string> SystemDbs = new(StringComparer.OrdinalIgnoreCase) { "master", "model", "msdb" };

    public async Task<IReadOnlyList<(Guid ServerId, string Database)>> ResolveAsync(BackupPlan plan, CancellationToken ct)
    {
        var result = new List<(Guid, string)>();
        var settings = (await ctx.Servers.GetDatabaseSettingsAsync(ct).ConfigureAwait(false))
            .ToDictionary(s => (s.ServerId, s.DatabaseName.ToLowerInvariant()));
        foreach (var t in plan.Targets)
        {
            var server = await ctx.Servers.GetAsync(t.ServerId, ct).ConfigureAwait(false);
            if (server is null || !server.Enabled) continue;
            var dbs = (await ctx.Servers.GetDatabasesAsync(t.ServerId, ct).ConfigureAwait(false)).Where(d => d.ExistsOnServer).ToList();
            IEnumerable<DatabaseInfo> chosen;
            if (t.AllUserDatabases)
            {
                chosen = dbs.Where(d => !d.IsSystem && !SystemDbs.Contains(d.Name));
                if (!t.AutoIncludeNewDatabases && t.IncludedDatabases.Count > 0)
                    chosen = chosen.Where(d => t.IncludedDatabases.Contains(d.Name, StringComparer.OrdinalIgnoreCase));
            }
            else chosen = dbs.Where(d => t.IncludedDatabases.Contains(d.Name, StringComparer.OrdinalIgnoreCase));
            if (t.IncludeSystemDatabases) chosen = chosen.Concat(dbs.Where(d => SystemDbs.Contains(d.Name)));
            foreach (var d in chosen.DistinctBy(d => d.Name.ToLowerInvariant()))
            {
                if (d.Name.Equals("tempdb", StringComparison.OrdinalIgnoreCase)) continue;
                if (t.ExcludedDatabases.Contains(d.Name, StringComparer.OrdinalIgnoreCase)) continue;
                if (settings.TryGetValue((t.ServerId, d.Name.ToLowerInvariant()), out var s) && !s.BackupEnabled) continue;
                result.Add((t.ServerId, d.Name));
            }
        }
        return result;
    }
}

/// <summary>
/// Turns plan schedules into persisted jobs. Occurrences are de-duplicated by a unique index
/// (plan, rule, server, database, occurrence), so restarts never create duplicate backups.
/// Missed occurrences (service down) follow the plan's <see cref="MissedRunPolicy"/>.
/// </summary>
public sealed class Scheduler(EngineContext ctx, TargetResolver targets, JobExecutor executor, ILogger<Scheduler> log) : BackgroundService
{
    public DateTimeOffset? LastTickUtc { get; private set; }
    public bool Healthy => LastTickUtc is { } t && ctx.Clock.UtcNow - t < TimeSpan.FromMinutes(3);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var settings = await ctx.GetEngineSettingsAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                await TickAsync(stoppingToken).ConfigureAwait(false);
                LastTickUtc = ctx.Clock.UtcNow;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "Scheduler tick failed"); }
            try { await Task.Delay(settings.SchedulerTick, stoppingToken).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    public async Task TickAsync(CancellationToken ct)
    {
        var now = ctx.Clock.UtcNow;
        var created = 0;
        foreach (var plan in await ctx.Plans.GetAllAsync(ct).ConfigureAwait(false))
        {
            if (!plan.Enabled || plan.Paused) { await MarkEvaluated(plan, now, ct).ConfigureAwait(false); continue; }
            var tz = ScheduleCalculator.ResolveTimeZone(plan.TimeZoneId);
            var from = plan.LastEvaluatedUtc ?? now.AddSeconds(-1);
            if (from > now) from = now; // clock moved backwards
            foreach (var rule in plan.Schedules.Where(r => r.Enabled))
            {
                var due = ScheduleCalculator.GetOccurrences(rule, from, now, tz, 10_000);
                if (due.Count == 0) continue;
                var selected = SelectOccurrences(plan, due, now);
                foreach (var occurrence in selected)
                {
                    if (plan.SkipNextRunUntilUtc is { } skip && occurrence <= skip)
                    {
                        log.LogInformation("Plan {Plan}: skipping occurrence {When} (Skip next run)", plan.Name, occurrence);
                        continue;
                    }
                    created += await CreateJobsAsync(plan, rule, occurrence, false, ct).ConfigureAwait(false);
                }
            }
            if (plan.SkipNextRunUntilUtc is { } s && s <= now) plan.SkipNextRunUntilUtc = null;
            await MarkEvaluated(plan, now, ct).ConfigureAwait(false);
        }
        if (created > 0) executor.Wake();
    }

    /// <summary>Normal ticks see exactly one occurrence. After downtime several are missed: apply the policy.</summary>
    internal static IReadOnlyList<DateTimeOffset> SelectOccurrences(BackupPlan plan, IReadOnlyList<DateTimeOffset> due, DateTimeOffset now)
    {
        var onTime = due.Where(d => now - d <= TimeSpan.FromMinutes(5)).ToList();
        var missed = due.Except(onTime).ToList();
        if (missed.Count == 0) return onTime;
        var latestMissed = missed.Max();
        return plan.MissedRunPolicy switch
        {
            MissedRunPolicy.Skip => onTime,
            MissedRunPolicy.AlwaysRunOnce => onTime.Count > 0 ? onTime : new List<DateTimeOffset> { latestMissed },
            _ => onTime.Count > 0 ? onTime : now - latestMissed <= plan.MissedRunGrace ? new List<DateTimeOffset> { latestMissed } : new List<DateTimeOffset>(),
        };
    }

    private async Task MarkEvaluated(BackupPlan plan, DateTimeOffset now, CancellationToken ct)
    {
        // Re-read to avoid clobbering edits made concurrently through the API.
        var fresh = await ctx.Plans.GetAsync(plan.Id, ct).ConfigureAwait(false);
        if (fresh is null) return;
        fresh.LastEvaluatedUtc = now;
        fresh.SkipNextRunUntilUtc = plan.SkipNextRunUntilUtc is null || plan.SkipNextRunUntilUtc <= now ? null : fresh.SkipNextRunUntilUtc;
        await ctx.Plans.UpsertAsync(fresh, ct).ConfigureAwait(false);
    }

    public async Task<int> CreateJobsAsync(BackupPlan plan, ScheduleRule rule, DateTimeOffset? occurrence, bool manual, CancellationToken ct, ICollection<Guid>? createdIds = null)
    {
        var n = 0;
        foreach (var (serverId, db) in await targets.ResolveAsync(plan, ct).ConfigureAwait(false))
        {
            var job = new BackupJob
            {
                PlanId = plan.Id, PlanName = plan.Name, ScheduleRuleId = rule.Id, ServerId = serverId, DatabaseName = db,
                BackupType = rule.BackupType, CopyOnly = rule.BackupType == BackupType.Full && rule.CopyOnly,
                Priority = plan.Priority + rule.BackupType switch { BackupType.Log => -1, _ => 0 }, // logs protect RPO: slightly higher priority
                ScheduledForUtc = occurrence, IsManual = manual, CreatedUtc = ctx.Clock.UtcNow,
            };
            if (await ctx.Jobs.TryInsertAsync(job, ct).ConfigureAwait(false))
            {
                n++;
                createdIds?.Add(job.Id);
                ctx.Events.JobChanged(job);
            }
        }
        return n;
    }
}
