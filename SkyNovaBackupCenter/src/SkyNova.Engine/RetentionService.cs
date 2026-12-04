using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Core.Retention;
using SkyNova.Core.Scheduling;

namespace SkyNova.Engine;

public sealed record RetentionPreviewItem(BackupRecord Record, StorageDestination Destination, bool Keep, IReadOnlyList<string> Reasons);

/// <summary>
/// Applies approved retention policies per database and destination. Only catalog-registered files that SkyNova itself
/// wrote are ever deleted; every deletion passes <see cref="RetentionPlanner.CanDeleteLocation"/> and is audited.
/// </summary>
public sealed class RetentionService(EngineContext ctx)
{
    public static RetentionPolicy EffectivePolicy(BackupPlan plan, PlanDestination pd, StorageDestination dest) =>
        pd.RetentionOverride ?? dest.Retention ?? plan.Retention;

    public async Task<IReadOnlyList<RetentionPreviewItem>> PreviewAsync(BackupPlan plan, CancellationToken ct)
    {
        var result = new List<RetentionPreviewItem>();
        var tz = ScheduleCalculator.ResolveTimeZone(plan.TimeZoneId);
        foreach (var target in plan.Targets)
        {
            var records = await ctx.Catalog.QueryAsync(new CatalogQuery { ServerId = target.ServerId, Take = 100_000 }, ct).ConfigureAwait(false);
            foreach (var group in records.Where(r => r.PlanId == plan.Id || r.PlanId is null).GroupBy(r => r.DatabaseName, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var pd in plan.Destinations)
                {
                    var dest = await ctx.Destinations.GetAsync(pd.DestinationId, ct).ConfigureAwait(false);
                    if (dest is null) continue;
                    var onDest = group.Where(r => r.Locations.Any(l => l.DestinationId == dest.Id && l.DeletedUtc is null)).ToList();
                    // Preview shows the effect of the policy as configured, even when not yet approved.
                    var policy = EffectivePolicy(plan, pd, dest);
                    var simulated = new RetentionPolicy
                    {
                        Enabled = true, ApprovedUtc = DateTimeOffset.UtcNow, KeepLastCount = policy.KeepLastCount, KeepLastDays = policy.KeepLastDays,
                        KeepDaily = policy.KeepDaily, KeepWeekly = policy.KeepWeekly, KeepMonthly = policy.KeepMonthly, KeepYearly = policy.KeepYearly,
                    };
                    foreach (var d in RetentionPlanner.Plan(onDest, simulated, ctx.Clock.UtcNow, tz))
                        result.Add(new RetentionPreviewItem(d.Record, dest, d.Keep, d.Reasons));
                }
            }
        }
        return result;
    }

    public async Task ApplyForDatabaseAsync(BackupPlan plan, SqlServerRegistration server, string database, CancellationToken ct)
    {
        var tz = ScheduleCalculator.ResolveTimeZone(plan.TimeZoneId);
        var records = await ctx.Catalog.QueryAsync(new CatalogQuery { ServerId = server.Id, DatabaseName = database, Take = 100_000 }, ct).ConfigureAwait(false);
        // Jobs still distributing must not be touched.
        var active = (await ctx.Jobs.GetActiveAsync(ct).ConfigureAwait(false)).Select(j => j.CatalogBackupId).Where(id => id is not null).ToHashSet();
        var pending = await ctx.Jobs.GetPendingTransfersAsync(ct).ConfigureAwait(false);
        var pendingJobIds = pending.Select(p => p.JobId).ToHashSet();

        foreach (var pd in plan.Destinations)
        {
            var dest = await ctx.Destinations.GetAsync(pd.DestinationId, ct).ConfigureAwait(false);
            if (dest is null) continue;
            var policy = EffectivePolicy(plan, pd, dest);
            if (!policy.Enabled || policy.ApprovedUtc is null) continue;

            var onDest = records.Where(r => r.Locations.Any(l => l.DestinationId == dest.Id && l.DeletedUtc is null)).ToList();
            var decisions = RetentionPlanner.Plan(onDest, policy, ctx.Clock.UtcNow, tz);
            foreach (var d in decisions.Where(d => !d.Keep))
            {
                if (active.Contains(d.Record.Id) || d.Record.JobId is { } jid && pendingJobIds.Contains(jid)) continue;
                var loc = d.Record.Locations.First(l => l.DestinationId == dest.Id && l.DeletedUtc is null);
                var veto = RetentionPlanner.CanDeleteLocation(d.Record, loc, records);
                if (veto is not null) continue;
                var provider = ctx.Storage.Get(dest.Kind);
                try
                {
                    await provider.DeleteAsync(dest, new RemoteRef(loc.Path, loc.RemoteId), ct).ConfigureAwait(false);
                    if (loc.ManifestPath is not null || loc.ManifestRemoteId is not null)
                    {
                        try { await provider.DeleteAsync(dest, new RemoteRef(loc.ManifestPath ?? "", loc.ManifestRemoteId), ct).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { /* manifest removal is best-effort */ _ = ex; }
                    }
                    loc.DeletedUtc = ctx.Clock.UtcNow;
                    loc.Status = TransferStatus.Deleted;
                    await ctx.Catalog.UpsertLocationAsync(loc, ct).ConfigureAwait(false);
                    if (d.Record.Locations.All(l => l.DeletedUtc is not null))
                    {
                        d.Record.IsDeleted = true;
                        await ctx.Catalog.UpdateAsync(d.Record, ct).ConfigureAwait(false);
                    }
                    await ctx.Audit.WriteAsync("system", "RetentionDelete", $"{dest.Name}:{loc.Path}",
                        $"{d.Record.DatabaseName} {d.Record.BackupType} {d.Record.EndUtc:u}; policy approved {policy.ApprovedUtc:u} by {policy.ApprovedBy}", true, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await ctx.Audit.WriteAsync("system", "RetentionDelete", $"{dest.Name}:{loc.Path}", ex.Message, false, ct).ConfigureAwait(false);
                }
            }
        }
    }
}
