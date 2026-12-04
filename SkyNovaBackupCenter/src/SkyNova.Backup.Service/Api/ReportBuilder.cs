using System.Globalization;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Core.Retention;
using SkyNova.Ipc.Contracts;

namespace SkyNova.Backup.Service.Api;

/// <summary>
/// Builds the 12 report datasets from real catalog/job/audit data. Cells are invariant strings: dates are ISO-8601 UTC,
/// byte counts and numbers use the invariant culture; the desktop exporters format them per column kind.
/// </summary>
public sealed class ReportBuilder(Engine.EngineContext ctx, ProtectionEvaluator protection, DashboardBuilder dashboard, IAuditLog audit)
{
    private static string? D(DateTimeOffset? v) => v?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
    private static string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    private static string N(long v) => v.ToString(CultureInfo.InvariantCulture);

    public async Task<ReportDataset> BuildAsync(ReportRequest r)
    {
        var to = r.ToUtc ?? DateTimeOffset.UtcNow;
        var from = r.FromUtc ?? to.AddDays(-30);
        var ds = new ReportDataset { Subtitle = $"{from:yyyy-MM-dd} – {to:yyyy-MM-dd} (UTC) · {Environment.MachineName}" };
        bool Match(Guid serverId, string db) => (r.ServerId is null || r.ServerId == serverId) &&
                                               (string.IsNullOrWhiteSpace(r.DatabaseName) || db.Equals(r.DatabaseName, StringComparison.OrdinalIgnoreCase));
        var servers = (await ctx.Servers.GetAllAsync()).ToDictionary(s => s.Id);
        string Srv(Guid id) => servers.GetValueOrDefault(id)?.DisplayName ?? id.ToString()[..8];

        switch (r.Kind)
        {
            case ReportKind.BackupHistory:
            case ReportKind.FailedBackups:
            {
                var failedOnly = r.Kind == ReportKind.FailedBackups;
                ds.Title = failedOnly ? "Failed Backups" : "Backup History";
                ds.Columns = [new("Finished", "date"), new("Server"), new("Database"), new("Type"), new("Status", "status"), new("Plan"),
                    new("Database size", "bytes"), new("Final size", "bytes"), new("Duration (min)", "number"), new("Format"), new("Error")];
                var jobs = await ctx.Jobs.QueryAsync(new JobQuery
                {
                    FromUtc = from, ToUtc = to, ServerId = r.ServerId, DatabaseName = r.DatabaseName, Take = 100_000,
                    Statuses = failedOnly ? new[] { JobStatus.Failed, JobStatus.PartialSuccess } : null,
                });
                foreach (var j in jobs.Where(j => j.FinishedUtc is not null).OrderByDescending(j => j.FinishedUtc))
                    ds.Rows.Add([D(j.FinishedUtc), Srv(j.ServerId), j.DatabaseName, j.BackupType + (j.CopyOnly ? " (copy-only)" : ""), j.Status.ToString(), j.PlanName,
                        N(j.DatabaseSizeBytes ?? 0), N(j.ArtifactSizeBytes ?? 0),
                        j.StartedUtc is { } s ? N((j.FinishedUtc!.Value - s).TotalMinutes) : null, j.ArchiveFormatUsed?.ToString(), j.ErrorMessage]);
                ds.Totals = [new("Jobs", ds.Rows.Count), new("Completed", jobs.Count(j => j.Status == JobStatus.Completed)),
                    new("Partial", jobs.Count(j => j.Status == JobStatus.PartialSuccess)), new("Failed", jobs.Count(j => j.Status == JobStatus.Failed))];
                break;
            }
            case ReportKind.DatabaseProtection:
            {
                ds.Title = "Database Protection";
                ds.Columns = [new("Server"), new("Database"), new("Recovery model"), new("Size", "bytes"), new("Status", "status"), new("Plans"),
                    new("Last verified backup", "date"), new("Next scheduled", "date"), new("Detail")];
                var rows = (await protection.BuildAsync(r.ServerId)).Where(x => Match(x.Info.ServerId, x.Info.Name)).ToList();
                foreach (var x in rows.OrderBy(x => x.ServerDisplayName).ThenBy(x => x.Info.Name))
                    ds.Rows.Add([x.ServerDisplayName, x.Info.Name, x.Info.RecoveryModel, N(x.Info.TotalSizeBytes), x.Protection.ToString(), string.Join(", ", x.PlanNames),
                        D(x.LastVerifiedBackupUtc), D(x.NextScheduledUtc), x.ProtectionDetail]);
                ds.Totals = Enum.GetValues<ProtectionStatus>().Select(s => new NamedValue(s.ToString(), rows.Count(x => x.Protection == s))).ToList();
                break;
            }
            case ReportKind.ServerAvailability:
            {
                ds.Title = "Server Availability";
                ds.Columns = [new("Server"), new("Probes", "number"), new("Online", "number"), new("Availability", "percent"), new("Avg latency (ms)", "number"),
                    new("Last error"), new("Last probe", "date")];
                var samples = (await ctx.Metrics.GetAvailabilityAsync(from, r.ServerId)).Where(s => s.TimestampUtc <= to).ToList();
                foreach (var g in samples.GroupBy(s => s.ServerId))
                {
                    var online = g.Count(s => s.Online);
                    var lat = g.Where(s => s.LatencyMs is not null).Select(s => s.LatencyMs!.Value).DefaultIfEmpty(0).Average();
                    ds.Rows.Add([Srv(g.Key), N(g.Count()), N(online), N(100.0 * online / g.Count()), N(lat),
                        g.Where(s => !s.Online).OrderByDescending(s => s.TimestampUtc).FirstOrDefault()?.Error, D(g.Max(s => s.TimestampUtc))]);
                }
                break;
            }
            case ReportKind.StorageUsage:
            {
                ds.Title = "Storage Usage";
                ds.Columns = [new("Destination"), new("Type"), new("Backups stored", "number"), new("SkyNova data", "bytes"), new("Used", "bytes"), new("Free", "bytes"),
                    new("Total", "bytes"), new("Sampled", "date")];
                var samples = await ctx.Metrics.GetStorageSamplesAsync(from);
                var catalog = (await ctx.Catalog.QueryAsync(new CatalogQuery { Take = 500_000 })).Where(x => !x.IsDeleted).ToList();
                foreach (var d in await ctx.Destinations.GetAllAsync())
                {
                    var s = samples.Where(x => x.DestinationId == d.Id && x.TimestampUtc <= to).OrderByDescending(x => x.TimestampUtc).FirstOrDefault();
                    var here = catalog.Where(b => b.Locations.Any(l => l.DestinationId == d.Id && l.DeletedUtc is null)).ToList();
                    ds.Rows.Add([d.Name, d.Kind.ToString(), N(here.Count), N(here.Sum(b => b.FinalSizeBytes)),
                        s?.UsedBytes is { } u ? N(u) : null, s?.FreeBytes is { } f ? N(f) : null, s?.TotalBytes is { } t ? N(t) : null, D(s?.TimestampUtc)]);
                }
                break;
            }
            case ReportKind.CompressionSavings:
            {
                ds.Title = "Compression Savings";
                ds.Columns = [new("Server"), new("Database"), new("Original", "bytes"), new("Native backup", "bytes"), new("Final", "bytes"), new("Saved", "bytes"),
                    new("Total reduction", "percent"), new("Native", "percent"), new("Additional", "percent"), new("Format"), new("Backups", "number"), new("Saved (all backups)", "bytes")];
                var s = await dashboard.CompressionSummaryAsync(r.ServerId);
                foreach (var x in s.Databases.Where(x => Match(x.ServerId, x.DatabaseName)))
                    ds.Rows.Add([x.ServerName, x.DatabaseName, N(x.OriginalDatabaseBytes), N(x.NativeBackupBytes), N(x.FinalBytes), N(x.SavedBytes),
                        N(x.TotalRatioPercent), N(x.NativeRatioPercent), N(x.AdditionalRatioPercent), x.Format.ToString(), N(x.BackupCount), N(x.TotalSavedAllBackups)]);
                ds.Totals = [new("Original bytes", s.TotalOriginalBytes), new("Final bytes", s.TotalFinalBytes), new("Reduction %", Math.Round(s.ReductionPercent, 2))];
                break;
            }
            case ReportKind.CompressionPerformance:
            {
                ds.Title = "Compression Performance";
                ds.Columns = [new("Finished", "date"), new("Server"), new("Database"), new("Format"), new("Level"), new("Input", "bytes"), new("Output", "bytes"),
                    new("Seconds", "number"), new("MB/s", "number"), new("CPU %", "percent"), new("Peak memory", "bytes")];
                var recs = await ctx.Catalog.QueryAsync(new CatalogQuery { FromUtc = from, ToUtc = to, ServerId = r.ServerId, DatabaseName = r.DatabaseName, Take = 100_000 });
                foreach (var b in recs.Where(b => b.CompressionSeconds > 0).OrderByDescending(b => b.EndUtc))
                    ds.Rows.Add([D(b.EndUtc), b.ServerName, b.DatabaseName, b.ArchiveFormat.ToString(), b.CompressionLevel?.ToString(), N(b.BackupSizeBytes), N(b.FinalSizeBytes),
                        N(b.CompressionSeconds!.Value), N(b.BackupSizeBytes / 1048576.0 / b.CompressionSeconds!.Value),
                        b.CompressionCpuPercent is { } c ? N(c) : null, b.CompressionPeakMemoryBytes is { } m ? N(m) : null]);
                foreach (var bm in (await ctx.Metrics.GetBenchmarksAsync(null)).Where(b => b.CompletedUtc >= from && b.CompletedUtc <= to))
                    ds.Rows.Add([D(bm.CompletedUtc), "(benchmark)", bm.DatabaseName, bm.Format.ToString(), bm.Level.ToString(), N(bm.InputBytes), N(bm.OutputBytes),
                        N(bm.Seconds), bm.Seconds > 0 ? N(bm.InputBytes / 1048576.0 / bm.Seconds) : null, bm.CpuPercent is { } c2 ? N(c2) : null,
                        bm.PeakMemoryBytes is { } m2 ? N(m2) : null]);
                break;
            }
            case ReportKind.RestoreHistory:
            case ReportKind.RestoreTesting:
            {
                var tests = r.Kind == ReportKind.RestoreTesting;
                ds.Title = tests ? "Restore Testing" : "Restore History";
                ds.Columns = [new("Started", "date"), new("Target server"), new("Target database"), new("Status", "status"), new("Duration (s)", "number"),
                    new("DBCC CHECKDB"), new("Requested by"), new("Error")];
                var ops = (await ctx.Catalog.GetRestoreOperationsAsync(100_000)).Where(o => o.IsRestoreTest == tests && o.StartedUtc >= from && o.StartedUtc <= to
                                                                                            && (r.ServerId is null || o.TargetServerId == r.ServerId)).ToList();
                foreach (var o in ops.OrderByDescending(o => o.StartedUtc))
                    ds.Rows.Add([D(o.StartedUtc), Srv(o.TargetServerId), o.TargetDatabaseName, o.Status.ToString(), o.DurationSeconds is { } s ? N(s) : null,
                        o.CheckDbResult, o.RequestedBy, o.ErrorMessage]);
                ds.Totals = [new("Operations", ops.Count), new("Succeeded", ops.Count(o => o.Status == JobStatus.Completed)), new("Failed", ops.Count(o => o.Status == JobStatus.Failed))];
                break;
            }
            case ReportKind.BackupCompliance:
            {
                ds.Title = "Backup Compliance (RPO)";
                ds.Columns = [new("Server"), new("Database"), new("RPO target (h)", "number"), new("Current age (h)", "number"), new("RPO met", "status"),
                    new("Chain"), new("Copies", "number"), new("Restore tested", "status")];
                var dr = await dashboard.DisasterRecoveryAsync();
                foreach (var x in dr.Databases.Where(x => Match(x.ServerId, x.DatabaseName)))
                    ds.Rows.Add([x.ServerName, x.DatabaseName, N(x.RpoTarget.TotalHours), x.CurrentRpo is { } c ? N(c.TotalHours) : null, x.RpoMet ? "Yes" : "No",
                        x.ChainValid ? "Valid" : x.ChainDetail, N(x.Copies), x.RestoreTested ? "Yes" : "No"]);
                ds.Totals = [new("Databases", dr.Databases.Count), new("RPO met", dr.Databases.Count(x => x.RpoMet))];
                break;
            }
            case ReportKind.DisasterRecovery:
            {
                ds.Title = "Disaster Recovery Readiness (3-2-1-1-0)";
                ds.Columns = [new("Server"), new("Database"), new("Last recoverable point", "date"), new("Copies", "number"), new("Media types", "number"),
                    new("Off-site", "status"), new("Offline/immutable", "status"), new("Chain valid", "status"), new("Restore tested", "status"),
                    new("RTO target (h)", "number"), new("Last actual restore (min)", "number")];
                var dr = await dashboard.DisasterRecoveryAsync();
                foreach (var x in dr.Databases.Where(x => Match(x.ServerId, x.DatabaseName)))
                    ds.Rows.Add([x.ServerName, x.DatabaseName, D(x.LastRecoverablePointUtc), N(x.Copies), N(x.MediaTypes), Yn(x.OffsiteCopy), Yn(x.OfflineOrImmutableCopy),
                        Yn(x.ChainValid), Yn(x.RestoreTested), N(x.RtoTarget.TotalHours), x.LastActualRestoreTime is { } t ? N(t.TotalMinutes) : null]);
                ds.Totals = [new("3-2-1-1-0 score (of 5)", dr.CopiesRule321110Score)];
                ds.Subtitle += " · " + string.Join(" | ", dr.Rule32110Details);
                break;
            }
            case ReportKind.AuditLog:
            {
                ds.Title = "Audit Log";
                ds.Columns = [new("Time", "date"), new("User"), new("Action"), new("Target"), new("Detail"), new("Success", "status")];
                foreach (var a in await audit.QueryAsync(from, to, 100_000))
                    ds.Rows.Add([D(a.TimestampUtc), a.User, a.Action, a.Target, a.Detail, a.Success ? "Yes" : "No"]);
                var tampered = await audit.VerifyChainAsync();
                ds.Subtitle += tampered is null ? " · hash chain intact" : $" · WARNING: hash chain broken at entry {tampered}";
                break;
            }
            default: throw new ArgumentOutOfRangeException(nameof(r), "Unknown report.");
        }
        return ds;
        static string Yn(bool b) => b ? "Yes" : "No";
    }
}
