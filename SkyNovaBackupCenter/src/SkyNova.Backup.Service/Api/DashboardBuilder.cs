using SkyNova.Core.Abstractions;
using SkyNova.Core.Chain;
using SkyNova.Core.Model;
using SkyNova.Core.Retention;
using SkyNova.Core.Scheduling;
using SkyNova.Engine;
using SkyNova.Ipc.Contracts;

namespace SkyNova.Backup.Service.Api;

/// <summary>Computes per-database protection status from the catalog, plans and recent job results (real data only).</summary>
public sealed class ProtectionEvaluator(EngineContext ctx, TargetResolver targets)
{
    public async Task<List<DatabaseRow>> BuildAsync(Guid? serverId)
    {
        var servers = (await ctx.Servers.GetAllAsync()).ToDictionary(s => s.Id);
        var dbs = await ctx.Servers.GetDatabasesAsync(serverId);
        var settings = (await ctx.Servers.GetDatabaseSettingsAsync()).GroupBy(s => (s.ServerId, s.DatabaseName.ToLowerInvariant())).ToDictionary(g => g.Key, g => g.First());
        var plans = await ctx.Plans.GetAllAsync();
        var engineSettings = await ctx.GetEngineSettingsAsync();
        var catalogRecords = await ctx.Catalog.QueryAsync(new CatalogQuery { ServerId = serverId, FromUtc = DateTimeOffset.UtcNow.AddDays(-400), Take = 200_000 });
        var byDb = catalogRecords.GroupBy(r => (r.ServerId, r.DatabaseName.ToLowerInvariant())).ToDictionary(g => g.Key, g => g.ToList());
        // "Failing" = the most recent finished job for the database failed.
        var recentJobs = await ctx.Jobs.QueryAsync(new JobQuery { FromUtc = DateTimeOffset.UtcNow.AddDays(-3), Take = 20_000 });
        var lastFinished = recentJobs.Where(j => j.FinishedUtc is not null && j.Status is JobStatus.Completed or JobStatus.PartialSuccess or JobStatus.Failed)
            .GroupBy(j => (j.ServerId, j.DatabaseName.ToLowerInvariant()))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(j => j.FinishedUtc).First());

        var planTargets = new Dictionary<(Guid, string), List<BackupPlan>>();
        foreach (var p in plans.Where(p => p.Enabled))
            foreach (var t in await targets.ResolveAsync(p, CancellationToken.None))
            {
                var key = (t.ServerId, t.Database.ToLowerInvariant());
                if (!planTargets.TryGetValue(key, out var list)) planTargets[key] = list = new();
                list.Add(p);
            }

        var rows = new List<DatabaseRow>();
        var now = DateTimeOffset.UtcNow;
        foreach (var d in dbs.Where(d => !d.Name.Equals("tempdb", StringComparison.OrdinalIgnoreCase)))
        {
            var key = (d.ServerId, d.Name.ToLowerInvariant());
            var setting = settings.GetValueOrDefault(key) ?? new DatabaseSettings { ServerId = d.ServerId, DatabaseName = d.Name };
            var recs = byDb.GetValueOrDefault(key) ?? new();
            var planList = planTargets.GetValueOrDefault(key) ?? new();
            var lastVerified = recs.Where(RetentionPlanner.IsHealthy).Select(r => (DateTimeOffset?)r.EndUtc).Max();
            var lastAny = recs.Select(r => (DateTimeOffset?)r.EndUtc).Max();
            DateTimeOffset? next = null;
            foreach (var p in planList.Where(p => !p.Paused))
            {
                var tz = ScheduleCalculator.ResolveTimeZone(p.TimeZoneId);
                foreach (var r in p.Schedules.Where(r => r.Enabled))
                    if (ScheduleCalculator.GetNextOccurrence(r, now, tz) is { } n && (next is null || n < next)) next = n;
            }
            var rpo = planList.Select(p => p.RpoOverride).FirstOrDefault(x => x is not null) ?? engineSettings.DefaultRpo;
            var failing = lastFinished.TryGetValue(key, out var lj) && lj.Status == JobStatus.Failed;
            ProtectionStatus status; string detail;
            if (!setting.BackupEnabled) { status = ProtectionStatus.Excluded; detail = "Excluded from backup by the operator."; }
            else if (planList.Count == 0) { status = ProtectionStatus.Unprotected; detail = "Not covered by any enabled backup plan."; }
            else if (failing) { status = ProtectionStatus.Failing; detail = $"The most recent backup failed: {lj!.ErrorMessage}"; }
            else if (lastVerified is null || now - lastVerified > rpo)
            {
                status = ProtectionStatus.AtRisk;
                detail = lastVerified is null ? "No verified backup yet." : $"Newest verified backup is older than the RPO ({rpo.TotalHours:0} h).";
            }
            else { status = ProtectionStatus.Protected; detail = $"Verified backup {(now - lastVerified.Value).TotalHours:0.#} h ago."; }
            rows.Add(new DatabaseRow
            {
                Info = d, Settings = setting, ServerDisplayName = servers.GetValueOrDefault(d.ServerId)?.DisplayName ?? "?",
                LastVerifiedBackupUtc = lastVerified, LastSkyNovaBackupUtc = lastAny, NextScheduledUtc = next,
                PlanNames = planList.Select(p => p.Name).ToList(), Protection = d.ExistsOnServer ? status : ProtectionStatus.Excluded,
                ProtectionDetail = d.ExistsOnServer ? detail : "Database no longer exists on the server (history kept).",
            });
        }
        return rows;
    }
}

/// <summary>Dashboard, Compression Center and Disaster Recovery aggregates. Every number comes from the catalog, job history or live probes.</summary>
public sealed class DashboardBuilder(EngineContext ctx, ProtectionEvaluator protection, TargetResolver targets)
{
    public async Task<DashboardData> BuildAsync(bool schedulerHealthy, int running)
    {
        var now = DateTimeOffset.UtcNow;
        var servers = await ctx.Servers.GetAllAsync();
        var snaps = (await ctx.Servers.GetSnapshotsAsync()).ToDictionary(s => s.ServerId);
        var rows = await protection.BuildAsync(null);
        var jobs30 = await ctx.Jobs.QueryAsync(new JobQuery { FromUtc = now.AddDays(-30), Take = 100_000 });
        var active = await ctx.Jobs.GetActiveAsync();
        var catalog = await ctx.Catalog.QueryAsync(new CatalogQuery { FromUtc = now.AddDays(-90), Take = 200_000 });
        var allCatalog = await ctx.Catalog.QueryAsync(new CatalogQuery { Take = 500_000 });
        var plans = await ctx.Plans.GetAllAsync();
        var finished24 = jobs30.Where(j => j.FinishedUtc >= now.AddDays(-1)).ToList();

        var d = new DashboardData
        {
            TotalServers = servers.Count,
            OnlineServers = servers.Count(s => snaps.GetValueOrDefault(s.Id)?.Status == ServerStatus.Online),
            OfflineServers = servers.Count(s => snaps.GetValueOrDefault(s.Id) is { Status: ServerStatus.Offline }),
            TotalDatabases = rows.Count(r => r.Info.ExistsOnServer),
            ProtectedDatabases = rows.Count(r => r.Protection == ProtectionStatus.Protected),
            UnprotectedDatabases = rows.Count(r => r.Protection is ProtectionStatus.Unprotected or ProtectionStatus.AtRisk or ProtectionStatus.Failing),
            SuccessfulBackups24h = finished24.Count(j => j.Status == JobStatus.Completed),
            FailedBackups24h = finished24.Count(j => j.Status == JobStatus.Failed),
            PartialBackups24h = finished24.Count(j => j.Status == JobStatus.PartialSuccess),
            RunningJobs = running,
            PendingJobs = active.Count(j => j.Status != JobStatus.Running),
            LastSuccessfulBackupUtc = allCatalog.Where(RetentionPlanner.IsHealthy).Select(r => (DateTimeOffset?)r.EndUtc).Max(),
            DatabasesAtRisk = rows.Where(r => r.Protection is ProtectionStatus.AtRisk or ProtectionStatus.Failing or ProtectionStatus.Unprotected).Take(50).ToList(),
            ServiceStatus = schedulerHealthy ? "Running" : "Scheduler not ticking",
        };

        DateTimeOffset? next = null;
        foreach (var p in plans.Where(p => p.Enabled && !p.Paused))
        {
            var tz = ScheduleCalculator.ResolveTimeZone(p.TimeZoneId);
            foreach (var r in p.Schedules.Where(r => r.Enabled))
                if (ScheduleCalculator.GetNextOccurrence(r, now, tz) is { } n && (next is null || n < next)) next = n;
        }
        d.NextScheduledBackupUtc = next;

        // Compression totals over live (not deleted) catalog entries with known database size.
        var live = allCatalog.Where(r => !r.IsDeleted && r.DatabaseSizeBytes > 0).ToList();
        d.TotalOriginalBytes = live.Sum(r => r.DatabaseSizeBytes);
        d.TotalCompressedBytes = live.Sum(r => r.FinalSizeBytes);
        d.TotalSavedBytes = Math.Max(0, d.TotalOriginalBytes - d.TotalCompressedBytes);
        d.AverageCompressionPercent = live.Count == 0 ? 0 : live.Average(r => Math.Max(0, r.TotalSavedPercent));

        // Storage: last sample per destination.
        var samples = await ctx.Metrics.GetStorageSamplesAsync(now.AddDays(-90));
        var dests = (await ctx.Destinations.GetAllAsync()).ToDictionary(x => x.Id);
        var latest = samples.GroupBy(s => s.DestinationId).Select(g => g.OrderByDescending(s => s.TimestampUtc).First()).ToList();
        d.TotalStorageUsedBytes = latest.Sum(s => s.UsedBytes ?? 0);
        d.TotalStorageAvailableBytes = latest.Sum(s => s.FreeBytes ?? 0);
        d.StorageDistribution = allCatalog.Where(r => !r.IsDeleted).SelectMany(r => r.Locations.Where(l => l.DeletedUtc is null).Select(l => (l.DestinationId, r.FinalSizeBytes)))
            .GroupBy(x => x.DestinationId).Select(g => new NamedValue(dests.GetValueOrDefault(g.Key)?.Name ?? "(deleted destination)", g.Sum(x => (double)x.FinalSizeBytes))).ToList();

        // Rates and scores.
        var finished30 = jobs30.Where(j => j.Status is JobStatus.Completed or JobStatus.PartialSuccess or JobStatus.Failed).ToList();
        d.SuccessRatePercent30d = finished30.Count == 0 ? 0 : 100.0 * finished30.Count(j => j.Status == JobStatus.Completed) / finished30.Count;
        var protectable = rows.Where(r => r.Info.ExistsOnServer && r.Protection != ProtectionStatus.Excluded).ToList();
        var coverage = protectable.Count == 0 ? 0 : 100.0 * protectable.Count(r => r.Protection == ProtectionStatus.Protected) / protectable.Count;
        var availability = servers.Count == 0 ? 0 : 100.0 * d.OnlineServers / servers.Count;
        var newestByDb = allCatalog.Where(r => !r.IsDeleted && r.BackupType == BackupType.Full && RetentionPlanner.IsHealthy(r))
            .GroupBy(r => (r.ServerId, r.DatabaseName.ToLowerInvariant())).Select(g => g.OrderByDescending(r => r.EndUtc).First()).ToList();
        d.RestoreReadinessPercent = protectable.Count == 0 ? 0 :
            100.0 * protectable.Count(r => newestByDb.Any(b => b.ServerId == r.Info.ServerId && b.DatabaseName.Equals(r.Info.Name, StringComparison.OrdinalIgnoreCase)
                                                                  && b.Locations.Any(l => l.DeletedUtc is null && l.Status is TransferStatus.Verified or TransferStatus.Completed))) / protectable.Count;
        // Health score: weighted, documented in the user manual (coverage 40%, success rate 30%, server availability 20%, scheduler 10%).
        d.HealthScore = servers.Count == 0 ? 0 : Math.Round(0.4 * coverage + 0.3 * (finished30.Count == 0 ? 100 : d.SuccessRatePercent30d) + 0.2 * availability + (schedulerHealthy ? 10 : 0), 1);

        // Time series (per day, 30 days).
        var days = Enumerable.Range(0, 30).Select(i => now.UtcDateTime.Date.AddDays(-29 + i)).ToList();
        TimeSeries Daily(string name, Func<DateTime, double> f) => new(name, days.Select(day => new TimePoint(new DateTimeOffset(day, TimeSpan.Zero), f(day))).ToList());
        d.ActivityTimeline =
        [
            Daily("Succeeded", day => finished30.Count(j => j.FinishedUtc?.UtcDateTime.Date == day && j.Status == JobStatus.Completed)),
            Daily("Partial", day => finished30.Count(j => j.FinishedUtc?.UtcDateTime.Date == day && j.Status == JobStatus.PartialSuccess)),
            Daily("Failed", day => finished30.Count(j => j.FinishedUtc?.UtcDateTime.Date == day && j.Status == JobStatus.Failed)),
        ];
        var cat30 = catalog.Where(r => r.EndUtc >= now.AddDays(-30)).ToList();
        d.BackupSizeTrend =
        [
            Daily("Database", day => cat30.Where(r => r.EndUtc.UtcDateTime.Date == day).Sum(r => (double)r.DatabaseSizeBytes)),
            Daily("Final", day => cat30.Where(r => r.EndUtc.UtcDateTime.Date == day).Sum(r => (double)r.FinalSizeBytes)),
        ];
        d.CompressionSavings = [Daily("Saved", day => cat30.Where(r => r.EndUtc.UtcDateTime.Date == day).Sum(r => (double)Math.Max(0, r.DatabaseSizeBytes - r.FinalSizeBytes)))];
        d.DurationTrend = [Daily("Avg minutes", day =>
        {
            var l = finished30.Where(j => j.FinishedUtc?.UtcDateTime.Date == day && j.StartedUtc is not null).ToList();
            return l.Count == 0 ? 0 : l.Average(j => (j.FinishedUtc!.Value - j.StartedUtc!.Value).TotalMinutes);
        })];
        d.StorageGrowth = samples.GroupBy(s => s.DestinationId).Select(g => new TimeSeries(dests.GetValueOrDefault(g.Key)?.Name ?? "?",
            g.GroupBy(s => s.TimestampUtc.UtcDateTime.Date).OrderBy(x => x.Key)
             .Select(x => new TimePoint(new DateTimeOffset(x.Key, TimeSpan.Zero), x.OrderByDescending(s => s.TimestampUtc).First().UsedBytes ?? 0)).ToList())).ToList();
        d.ServerHealth =
        [
            new("Online", d.OnlineServers), new("Offline", d.OfflineServers),
            new("Unknown", servers.Count - d.OnlineServers - d.OfflineServers),
        ];
        d.Coverage = Enum.GetValues<ProtectionStatus>().Select(s => new NamedValue(s.ToString(), rows.Count(r => r.Protection == s))).ToList();
        d.CompressionPerformance = catalog.Where(r => r.CompressionSeconds > 0 && r.ArchiveFormat is not (ArchiveFormat.None or ArchiveFormat.NativeOnly))
            .GroupBy(r => r.ArchiveFormat)
            .Select(g => new NamedValue(g.Key.ToString(), g.Sum(r => (double)r.BackupSizeBytes) / 1048576.0 / g.Sum(r => r.CompressionSeconds!.Value))).ToList();
        return d;
    }

    public async Task<CompressionSummary> CompressionSummaryAsync(Guid? serverId)
    {
        var records = (await ctx.Catalog.QueryAsync(new CatalogQuery { ServerId = serverId, Take = 500_000 })).Where(r => !r.IsDeleted).ToList();
        var summary = new CompressionSummary();
        foreach (var g in records.GroupBy(r => (r.ServerId, r.DatabaseName.ToLowerInvariant())))
        {
            var latest = g.Where(r => r.BackupType == BackupType.Full).OrderByDescending(r => r.EndUtc).FirstOrDefault() ?? g.OrderByDescending(r => r.EndUtc).First();
            summary.Databases.Add(new CompressionStatRow
            {
                ServerId = latest.ServerId, ServerName = latest.ServerName, DatabaseName = latest.DatabaseName,
                OriginalDatabaseBytes = latest.DatabaseSizeBytes, NativeBackupBytes = latest.BackupSizeBytes, FinalBytes = latest.FinalSizeBytes,
                Format = latest.ArchiveFormat, Level = latest.CompressionLevel, DurationSeconds = latest.CompressionSeconds,
                BytesPerSecond = latest.CompressionSeconds > 0 ? latest.BackupSizeBytes / latest.CompressionSeconds : null,
                CpuPercent = latest.CompressionCpuPercent, PeakMemoryBytes = latest.CompressionPeakMemoryBytes, LastBackupUtc = latest.EndUtc,
                LastResult = RetentionPlanner.IsHealthy(latest) ? "Verified" : latest.Verification.ToString(),
                BackupCount = g.Count(), TotalSavedAllBackups = g.Sum(r => Math.Max(0, r.DatabaseSizeBytes - r.FinalSizeBytes)),
            });
        }
        summary.TotalOriginalBytes = summary.Databases.Sum(r => r.OriginalDatabaseBytes);
        summary.TotalNativeBytes = summary.Databases.Sum(r => r.NativeBackupBytes);
        summary.TotalFinalBytes = summary.Databases.Sum(r => r.FinalBytes);
        summary.SavedByServer = summary.Databases.GroupBy(r => r.ServerName).Select(g => new NamedValue(g.Key, g.Sum(r => (double)r.SavedBytes))).ToList();
        return summary;
    }

    /// <summary>
    /// 3-2-1-1-0 evaluation per database: 3 copies, 2 media types, 1 off-site (cloud/network), 1 offline or immutable,
    /// 0 errors (latest backup verified and restore-tested OK).
    /// </summary>
    public async Task<DrStatus> DisasterRecoveryAsync()
    {
        var settings = await ctx.GetEngineSettingsAsync();
        var dests = (await ctx.Destinations.GetAllAsync()).ToDictionary(d => d.Id);
        var plans = await ctx.Plans.GetAllAsync();
        var records = (await ctx.Catalog.QueryAsync(new CatalogQuery { Take = 500_000 })).Where(r => !r.IsDeleted).ToList();
        var restores = await ctx.Catalog.GetRestoreOperationsAsync(5000);
        var servers = (await ctx.Servers.GetAllAsync()).ToDictionary(s => s.Id);
        var status = new DrStatus
        {
            LastConfigurationBackupUtc = await ctx.Settings.GetAsync<DateTimeOffset?>(ServiceIntegrations.ConfigBackupSetting),
        };
        status.ConfigurationBackedUp = status.LastConfigurationBackupUtc is not null;
        var exported = await ctx.Settings.GetAsync<List<string>>(ServiceIntegrations.KeyExportMarkerSetting);
        var keyIdsInUse = plans.Where(p => p.Encryption.EncryptArchive && p.Encryption.KeyId is not null).Select(p => p.Encryption.KeyId!).Distinct().ToList();
        status.RecoveryKitExported = keyIdsInUse.Count == 0 || (exported is not null && keyIdsInUse.All(exported.Contains));

        var seen = new HashSet<(Guid, string)>();
        foreach (var p in plans.Where(p => p.Enabled))
        foreach (var (serverId, db) in await targets.ResolveAsync(p, CancellationToken.None))
        {
            if (!seen.Add((serverId, db.ToLowerInvariant()))) continue;
            var recs = records.Where(r => r.ServerId == serverId && r.DatabaseName.Equals(db, StringComparison.OrdinalIgnoreCase)).ToList();
            var newestFull = recs.Where(r => r.BackupType == BackupType.Full && RetentionPlanner.IsHealthy(r)).OrderByDescending(r => r.EndUtc).FirstOrDefault();
            var lastPoint = recs.Where(r => RetentionPlanner.IsHealthy(r) || r.BackupType == BackupType.Log).Select(r => (DateTimeOffset?)r.EndUtc).Max();
            var rpo = p.RpoOverride ?? settings.DefaultRpo;
            var row = new DrDatabaseStatus
            {
                ServerId = serverId, ServerName = servers.GetValueOrDefault(serverId)?.DisplayName ?? "?", DatabaseName = db,
                LastRecoverablePointUtc = lastPoint, RpoTarget = rpo, RtoTarget = settings.DefaultRto,
                CurrentRpo = lastPoint is null ? null : DateTimeOffset.UtcNow - lastPoint.Value,
            };
            row.RpoMet = row.CurrentRpo is { } c && c <= rpo;
            if (newestFull is not null)
            {
                var liveLocs = newestFull.Locations.Where(l => l.DeletedUtc is null && l.Status is TransferStatus.Verified or TransferStatus.Completed).ToList();
                row.Copies = liveLocs.Count;
                var kinds = liveLocs.Select(l => dests.GetValueOrDefault(l.DestinationId)?.Kind ?? l.Kind).ToList();
                row.MediaTypes = kinds.Select(k => k switch { DestinationKind.Local => "disk", DestinationKind.Network => "nas", DestinationKind.Usb => "removable", _ => "cloud" }).Distinct().Count();
                row.OffsiteCopy = kinds.Any(k => k is DestinationKind.GoogleDrive or DestinationKind.OneDrive);
                row.OfflineOrImmutableCopy = liveLocs.Any(l => dests.GetValueOrDefault(l.DestinationId) is { } d && (d.ImmutableStorage || d.OfflineRotation || d.Kind == DestinationKind.Usb));
                row.RestoreTested = newestFull.RestoreTest == RestoreTestResult.Passed ||
                                    recs.Any(r => r.EndUtc >= newestFull.EndUtc.AddDays(-7) && r.RestoreTest == RestoreTestResult.Passed);
                var chain = BackupChainAnalyzer.BuildRestorePlan(recs, DateTimeOffset.UtcNow, null);
                row.ChainValid = chain.IsValid;
                row.ChainDetail = chain.IsValid ? $"{chain.Sequence.Count} file(s) to restore to {chain.RecoverableToUtc:u}" : chain.Error;
                var lastRestore = restores.Where(o => o.Status == JobStatus.Completed && o.DurationSeconds is not null && recs.Any(r => r.Id == o.BackupId))
                    .OrderByDescending(o => o.FinishedUtc).FirstOrDefault();
                row.LastActualRestoreTime = lastRestore?.DurationSeconds is { } s ? TimeSpan.FromSeconds(s) : null;
            }
            else row.ChainDetail = "No verified full backup.";
            status.Databases.Add(row);
        }

        int n = status.Databases.Count;
        bool All(Func<DrDatabaseStatus, bool> f) => n > 0 && status.Databases.All(f);
        var conditions = new (bool Ok, string Text)[]
        {
            (All(x => x.Copies >= 3), "3 copies of the newest full backup"),
            (All(x => x.MediaTypes >= 2), "2 different media types"),
            (All(x => x.OffsiteCopy), "1 off-site (cloud) copy"),
            (All(x => x.OfflineOrImmutableCopy), "1 offline / immutable copy (USB rotation or immutable storage)"),
            (All(x => x.ChainValid && x.RestoreTested), "0 errors: verified chain and a passed restore test"),
        };
        status.CopiesRule321110Score = conditions.Count(c => c.Ok);
        status.Rule32110Details = conditions.Select(c => (c.Ok ? "✔ " : "✘ ") + c.Text +
            (c.Ok || n == 0 ? "" : $" — not met for {status.Databases.Count(x => !Holds(c.Text, x))} database(s)")).ToList();
        return status;

        static bool Holds(string text, DrDatabaseStatus x) => text[0] switch
        {
            '3' => x.Copies >= 3, '2' => x.MediaTypes >= 2, '0' => x.ChainValid && x.RestoreTested,
            _ => text.Contains("off-site") ? x.OffsiteCopy : x.OfflineOrImmutableCopy,
        };
    }
}
