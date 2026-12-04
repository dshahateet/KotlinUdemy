using System.Reflection;
using SkyNova.Backup.Service.Hosting;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Chain;
using SkyNova.Core.Model;
using SkyNova.Core.Naming;
using SkyNova.Core.Retention;
using SkyNova.Core.Scheduling;
using SkyNova.Engine;
using SkyNova.Ipc.Contracts;
using SkyNova.Ipc.Transport;

namespace SkyNova.Backup.Service.Api;

/// <summary>
/// Service-side implementation of <see cref="IBackupCenterApi"/>. Role checks happen in the dispatcher; every
/// state-changing call is audited with the caller's Windows identity. Secrets received from the UI are written to
/// the protected secret store immediately and never returned.
/// </summary>
public sealed partial class BackupCenterApi(
    EngineContext ctx, Scheduler scheduler, JobExecutor executor, TargetResolver targets, RetentionService retention,
    RestoreService restore, RestoreTestService restoreTests, BenchmarkService benchmarks, CatalogService catalog,
    OverwriteApprovals approvals, IUserRepository users,
    INotificationChannelRepository channels, ServicePaths paths, ServiceIntegrations integrations, DashboardBuilder dashboard,
    ReportBuilder reports, DiagnosticsRunner diagnostics, ProtectionEvaluator protection) : IBackupCenterApi
{
    public static readonly DateTimeOffset StartedUtc = DateTimeOffset.UtcNow;
    private static string Caller => CallerScope.UserName;
    private Task Audit(string action, string? target, string? detail = null, bool success = true) =>
        ctx.Audit.WriteAsync(Caller, action, target, detail, success);

    // ------------------------------------------------------------------ identity / service

    public Task<CallerInfo> WhoAmIAsync()
    {
        var c = CallerScope.Current;
        return Task.FromResult(new CallerInfo { AccountName = c?.AccountName ?? "", Role = c?.Role ?? UserRole.ReadOnlyViewer, IsLocalAdministrator = c?.IsLocalAdministrator ?? false });
    }

    public async Task<ServiceStatusInfo> GetServiceStatusAsync()
    {
        var settings = await ctx.GetEngineSettingsAsync();
        var active = await ctx.Jobs.GetActiveAsync();
        var pending = await ctx.Jobs.GetPendingTransfersAsync();
        Directory.CreateDirectory(settings.StagingFolder);
        return new ServiceStatusInfo
        {
            Version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.0.0",
            StartedUtc = StartedUtc, MachineName = Environment.MachineName,
            ServiceAccount = OperatingSystem.IsWindows() ? System.Security.Principal.WindowsIdentity.GetCurrent().Name : Environment.UserName,
            QueuedJobs = active.Count(j => j.Status is JobStatus.Queued or JobStatus.WaitingForRetry or JobStatus.WaitingForDevice),
            RunningJobs = executor.RunningCount, PendingTransfers = pending.Count,
            SchedulerHealthy = scheduler.Healthy, SchedulerLastTickUtc = scheduler.LastTickUtc,
            DataDirectory = paths.DataDirectory, StagingFolder = settings.StagingFolder, LogDirectory = paths.LogDirectory,
            StagingFreeBytes = DiskSpace.Get(settings.StagingFolder).Free ?? 0,
        };
    }

    public Task<DashboardData> GetDashboardAsync() => dashboard.BuildAsync(scheduler.Healthy, executor.RunningCount);

    // ------------------------------------------------------------------ servers

    public async Task<List<ServerRow>> GetServersAsync()
    {
        var servers = await ctx.Servers.GetAllAsync();
        var snaps = (await ctx.Servers.GetSnapshotsAsync()).ToDictionary(s => s.ServerId);
        var rows = new List<ServerRow>();
        var dbRows = await BuildDatabaseRowsAsync(null);
        foreach (var s in servers)
            rows.Add(new ServerRow
            {
                Server = s, Snapshot = snaps.GetValueOrDefault(s.Id),
                SelectedDatabases = dbRows.Count(r => r.Info.ServerId == s.Id && r.PlanNames.Count > 0),
            });
        return rows;
    }

    private static void ValidateServer(SqlServerRegistration s)
    {
        if (string.IsNullOrWhiteSpace(s.DisplayName)) throw new ArgumentException("Display name is required.");
        if (string.IsNullOrWhiteSpace(s.ServerName) && string.IsNullOrWhiteSpace(s.IpAddress)) throw new ArgumentException("Server name or IP address is required.");
        if (s.Port is < 1 or > 65535) throw new ArgumentException("Port must be between 1 and 65535.");
        if (s.AuthMode == SqlAuthMode.SqlServer && string.IsNullOrWhiteSpace(s.Username)) throw new ArgumentException("SQL Server authentication needs a login name.");
        if (s.ConnectionTimeoutSeconds is < 1 or > 600) throw new ArgumentException("Connection timeout must be 1–600 seconds.");
        if (s.StagingMode != StagingMode.SameMachine && string.IsNullOrWhiteSpace(s.ServerBackupFolder))
            throw new ArgumentException("Configure the backup staging folder as SQL Server sees it (a UNC share or a local folder on that server).");
        if (s.StagingMode == StagingMode.ServerLocalFolderWithShare && string.IsNullOrWhiteSpace(s.CenterAccessFolder))
            throw new ArgumentException("Configure the UNC path through which the Backup Center reads the server's local staging folder.");
        foreach (var p in new[] { s.ServerBackupFolder, s.CenterAccessFolder })
            if (p is { Length: >= 2 } && p[1] == ':' && p.Length >= 3 && s.StagingMode == StagingMode.DirectUncShare)
                throw new ArgumentException("In 'Direct UNC share' mode the folder must be a UNC path (\\\\server\\share), because the service cannot see mapped drive letters.");
    }

    private async Task StoreSecretAsync(string secretRef, string? value)
    {
        if (value is null) return;
        if (value.Length == 0) await ctx.Secrets.DeleteAsync(secretRef);
        else await ctx.Secrets.SetAsync(secretRef, value);
    }

    public async Task<SqlServerRegistration> SaveServerAsync(ServerEdit edit)
    {
        var s = edit.Server;
        ValidateServer(s);
        if (s.Id == Guid.Empty) s.Id = Guid.NewGuid();
        var existing = await ctx.Servers.GetAsync(s.Id);
        s.CreatedUtc = existing?.CreatedUtc ?? DateTimeOffset.UtcNow;
        s.PasswordSecretRef = $"server:{s.Id:N}:password";
        s.ShareCredentialSecretRef = $"server:{s.Id:N}:share";
        await StoreSecretAsync(s.PasswordSecretRef, edit.Password);
        await StoreSecretAsync(s.ShareCredentialSecretRef, edit.SharePassword);
        if (existing?.IsRestoreTestServer != s.IsRestoreTestServer)
            await Audit("ServerRestoreTestFlag", s.DisplayName, s.IsRestoreTestServer ? "flagged as restore-test server" : "unflagged");
        await ctx.Servers.UpsertAsync(s);
        await Audit(existing is null ? "ServerAdded" : "ServerUpdated", s.DisplayName, s.DataSource);
        return s;
    }

    public async Task DeleteServerAsync(Guid serverId)
    {
        var s = await ctx.Servers.GetAsync(serverId) ?? throw new InvalidOperationException("Server not found.");
        var plans = (await ctx.Plans.GetAllAsync()).Where(p => p.Targets.Any(t => t.ServerId == serverId)).Select(p => p.Name).ToList();
        if (plans.Count > 0) throw new InvalidOperationException($"The server is used by plan(s): {string.Join(", ", plans)}. Remove it from those plans first.");
        await ctx.Servers.DeleteAsync(serverId);
        await ctx.Secrets.DeleteAsync($"server:{serverId:N}:password");
        await ctx.Secrets.DeleteAsync($"server:{serverId:N}:share");
        await Audit("ServerDeleted", s.DisplayName, "catalog history kept");
    }

    public async Task<ConnectionTestResult> TestServerAsync(ServerEdit edit)
    {
        var s = edit.Server;
        if (edit.Password is { Length: > 0 })
        {
            // Test with the not-yet-saved password through a temporary secret.
            var tempRef = $"temp:{Guid.NewGuid():N}";
            await ctx.Secrets.SetAsync(tempRef, edit.Password);
            var original = s.PasswordSecretRef;
            try
            {
                s.PasswordSecretRef = tempRef;
                return await ctx.Sql.TestConnectionAsync(s, CancellationToken.None);
            }
            finally
            {
                s.PasswordSecretRef = original;
                await ctx.Secrets.DeleteAsync(tempRef);
            }
        }
        if (s.Id != Guid.Empty && await ctx.Servers.GetAsync(s.Id) is { } stored) s.PasswordSecretRef = stored.PasswordSecretRef;
        var result = await ctx.Sql.TestConnectionAsync(s, CancellationToken.None);
        if (result.Snapshot is { } snap && s.Id != Guid.Empty && await ctx.Servers.GetAsync(s.Id) is not null)
        {
            snap.ServerId = s.Id;
            await ctx.Servers.SaveSnapshotAsync(snap);
        }
        return result;
    }

    public async Task<List<DatabaseRow>> RefreshDatabasesAsync(Guid serverId)
    {
        var s = await ctx.Servers.GetAsync(serverId) ?? throw new InvalidOperationException("Server not found.");
        var dbs = await ctx.Sql.GetDatabasesAsync(s, CancellationToken.None);
        await ctx.Servers.ReplaceDatabasesAsync(serverId, dbs);
        var test = await ctx.Sql.TestConnectionAsync(s, CancellationToken.None);
        if (test.Snapshot is { } snap) { snap.ServerId = serverId; await ctx.Servers.SaveSnapshotAsync(snap); }
        return await BuildDatabaseRowsAsync(serverId);
    }

    public async Task<List<PlanCheck>> TestServerStagingAsync(Guid serverId)
    {
        var s = await ctx.Servers.GetAsync(serverId) ?? throw new InvalidOperationException("Server not found.");
        var checks = new List<PlanCheck>();
        var conn = await ctx.Sql.TestConnectionAsync(s, CancellationToken.None);
        checks.Add(new PlanCheck
        {
            Name = "SQL Server connection", Success = conn.Success, Severity = conn.Success ? Severity.Success : Severity.Error,
            Detail = conn.Success ? $"{conn.Snapshot?.Edition} {conn.Snapshot?.ProductVersion}, {conn.Snapshot?.LatencyMs:0} ms" : $"{conn.Diagnosis?.Category}: {conn.Diagnosis?.Message} {string.Join(" ", conn.Diagnosis?.Suggestions ?? Array.Empty<string>())}",
        });
        if (conn.Snapshot is { } snap)
            checks.Add(new PlanCheck
            {
                Name = "BACKUP permission", Success = snap.HasBackupPermission || snap.IsSysAdmin,
                Severity = snap.HasBackupPermission || snap.IsSysAdmin ? Severity.Success : Severity.Warning,
                Detail = snap.IsSysAdmin ? "Login is sysadmin (consider db_backupoperator + least privilege)." :
                    snap.HasBackupPermission ? "Login can back up the databases (db_backupoperator or equivalent)." :
                    "Login lacks BACKUP DATABASE permission on some databases. Grant db_backupoperator in each database (sysadmin is not required). " + snap.LastError,
            });
        try
        {
            var folder = PathMapper.CenterFolder(s);
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, $".skynova-probe-{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(probe, "SkyNova staging probe");
            var back = await File.ReadAllTextAsync(probe);
            File.Delete(probe);
            var (free, total) = DiskSpace.Get(folder);
            checks.Add(new PlanCheck
            {
                Name = "Backup Center access to staging folder", Success = back.Length > 0, Severity = Severity.Success,
                Detail = $"The service account ({Environment.UserName}) can create, read and delete files in {folder}. Free: {Engine.Format.Bytes(free ?? 0)} of {Engine.Format.Bytes(total ?? 0)}.",
            });
        }
        catch (Exception ex)
        {
            checks.Add(new PlanCheck
            {
                Name = "Backup Center access to staging folder", Success = false, Severity = Severity.Error,
                Detail = $"{ex.Message} — grant the SkyNova service account Modify permission on the share and folder (both share and NTFS permissions).",
            });
        }
        checks.Add(new PlanCheck
        {
            Name = "SQL Server service account access", Success = true, Severity = Severity.Info,
            Detail = $"BACKUP runs as the SQL Server service account ({conn.Snapshot?.ServiceAccount ?? "unknown"}); it needs Modify permission on {s.ServerBackupFolder}. This is verified by the first test backup (no backup is taken by this check).",
        });
        return checks;
    }

    // ------------------------------------------------------------------ databases

    public Task<List<DatabaseRow>> GetDatabasesAsync(Guid? serverId) => BuildDatabaseRowsAsync(serverId);

    internal Task<List<DatabaseRow>> BuildDatabaseRowsAsync(Guid? serverId) => protection.BuildAsync(serverId);

    public async Task SaveDatabaseSettingsAsync(DatabaseSettings settings)
    {
        await ctx.Servers.UpsertDatabaseSettingsAsync(settings);
        await Audit("DatabaseSettings", $"{settings.ServerId}/{settings.DatabaseName}", settings.BackupEnabled ? "backup enabled" : "backup disabled");
    }

    public async Task<Guid> BackupNowAsync(BackupNowRequest request)
    {
        if (!request.Confirmed) throw new InvalidOperationException("Please confirm that a real backup will run on this server.");
        if (request.BackupType == BackupType.Full && !request.CopyOnly && request.BackupType != BackupType.Full) throw new ArgumentException();
        if (request.BackupType == BackupType.Differential && request.CopyOnly) throw new ArgumentException("Differential backups cannot be copy-only.");
        var server = await ctx.Servers.GetAsync(request.ServerId) ?? throw new InvalidOperationException("Server not found.");
        var plan = await ResolvePlanForDatabaseAsync(request.ServerId, request.DatabaseName, request.PlanId)
                   ?? throw new InvalidOperationException("No backup plan provides destinations for this database. Create a plan (or pick one) first – it defines compression, encryption and storage.");
        var job = new BackupJob
        {
            PlanId = plan.Id, PlanName = plan.Name, ServerId = server.Id, DatabaseName = request.DatabaseName, BackupType = request.BackupType,
            CopyOnly = request.BackupType == BackupType.Full && request.CopyOnly, IsManual = true, OperatorConfirmed = true, Priority = 1,
        };
        await ctx.Jobs.TryInsertAsync(job);
        ctx.Events.JobChanged(job);
        executor.Wake();
        await Audit("BackupNow", $"{server.DisplayName}/{request.DatabaseName}", $"{request.BackupType}{(job.CopyOnly ? " copy-only" : "")} via plan '{plan.Name}'");
        return job.Id;
    }

    private async Task<BackupPlan?> ResolvePlanForDatabaseAsync(Guid serverId, string db, Guid? planId)
    {
        if (planId is { } id) return await ctx.Plans.GetAsync(id);
        var setting = (await ctx.Servers.GetDatabaseSettingsAsync()).FirstOrDefault(s => s.ServerId == serverId && s.DatabaseName.Equals(db, StringComparison.OrdinalIgnoreCase));
        if (setting?.AssignedPlanId is { } assigned && await ctx.Plans.GetAsync(assigned) is { } ap) return ap;
        foreach (var p in await ctx.Plans.GetAllAsync())
            if ((await targets.ResolveAsync(p, CancellationToken.None)).Any(t => t.ServerId == serverId && t.Database.Equals(db, StringComparison.OrdinalIgnoreCase)))
                return p;
        return null;
    }

    // ------------------------------------------------------------------ plans

    public async Task<List<BackupPlan>> GetPlansAsync() => (await ctx.Plans.GetAllAsync()).ToList();

    public async Task<BackupPlan> SavePlanAsync(BackupPlan plan)
    {
        if (string.IsNullOrWhiteSpace(plan.Name)) throw new ArgumentException("Plan name is required.");
        if (plan.Targets.Count == 0) throw new ArgumentException("Select at least one server.");
        if (plan.Destinations.Count == 0) throw new ArgumentException("Select at least one storage destination.");
        if (plan.Destinations.All(d => d.Role != DestinationRole.Required)) throw new ArgumentException("At least one destination must be Required.");
        if (plan.Encryption.EncryptArchive && string.IsNullOrWhiteSpace(plan.Encryption.KeyId)) throw new ArgumentException("Select an encryption key or disable archive encryption.");
        var unknown = TemplateEngine.FindUnknownTokens(plan.FileNameTemplate);
        if (unknown.Count > 0) throw new ArgumentException("Unknown naming tokens: " + string.Join(", ", unknown));
        foreach (var r in plan.Schedules)
        {
            if (r.Kind is ScheduleKind.EveryMinutes && r.Interval < 5) throw new ArgumentException("Minimum interval is 5 minutes.");
            if (r.Kind is ScheduleKind.Daily or ScheduleKind.Weekly or ScheduleKind.Monthly && r.TimesOfDay.Count == 0) throw new ArgumentException($"Schedule '{r.Label}' needs at least one time of day.");
            if (r.BackupType != BackupType.Full) r.CopyOnly = false;
        }
        if (plan.Compression.MinimumAdditionalSavingsPercent is < 0 or > 90) throw new ArgumentException("Minimum additional saving must be between 0 and 90%.");

        if (plan.Id == Guid.Empty) plan.Id = Guid.NewGuid();
        var existing = await ctx.Plans.GetAsync(plan.Id);
        plan.CreatedUtc = existing?.CreatedUtc ?? DateTimeOffset.UtcNow;
        // Scheduling starts now for new/edited plans: never back-fill history.
        plan.LastEvaluatedUtc = existing?.LastEvaluatedUtc ?? DateTimeOffset.UtcNow;
        // Retention approval cannot be granted by saving; any rule change revokes it.
        if (existing is null || !SameRules(existing.Retention, plan.Retention))
        {
            plan.Retention.ApprovedUtc = null; plan.Retention.ApprovedBy = null;
        }
        else { plan.Retention.ApprovedUtc = existing.Retention.ApprovedUtc; plan.Retention.ApprovedBy = existing.Retention.ApprovedBy; }
        if (existing is not null && !existing.ChainImpactAcknowledged && plan.ChainImpactAcknowledged)
            await Audit("PlanChainImpactAcknowledged", plan.Name);
        await ctx.Plans.UpsertAsync(plan);
        await Audit(existing is null ? "PlanCreated" : "PlanUpdated", plan.Name, $"{plan.Schedules.Count} schedule(s), {plan.Destinations.Count} destination(s), enabled={plan.Enabled}");
        return plan;
    }

    private static bool SameRules(RetentionPolicy a, RetentionPolicy b) =>
        a.Enabled == b.Enabled && a.KeepLastCount == b.KeepLastCount && a.KeepLastDays == b.KeepLastDays && a.KeepDaily == b.KeepDaily &&
        a.KeepWeekly == b.KeepWeekly && a.KeepMonthly == b.KeepMonthly && a.KeepYearly == b.KeepYearly && a.MinimumFreeBytes == b.MinimumFreeBytes;

    public async Task DeletePlanAsync(Guid planId)
    {
        var p = await ctx.Plans.GetAsync(planId) ?? throw new InvalidOperationException("Plan not found.");
        if ((await ctx.Jobs.GetActiveAsync()).Any(j => j.PlanId == planId && j.Status == JobStatus.Running))
            throw new InvalidOperationException("The plan has running jobs. Wait for them to finish or cancel them first.");
        await ctx.Plans.DeleteAsync(planId);
        await Audit("PlanDeleted", p.Name, "backups and catalog entries are kept");
    }

    public async Task<BackupPlan> ClonePlanAsync(Guid planId, string newName)
    {
        var p = await ctx.Plans.GetAsync(planId) ?? throw new InvalidOperationException("Plan not found.");
        var json = System.Text.Json.JsonSerializer.Serialize(p);
        var clone = System.Text.Json.JsonSerializer.Deserialize<BackupPlan>(json)!;
        clone.Id = Guid.NewGuid(); clone.Name = newName; clone.Enabled = false; clone.LastEvaluatedUtc = null;
        clone.Retention.ApprovedUtc = null; clone.Retention.ApprovedBy = null; clone.ChainImpactAcknowledged = false;
        foreach (var r in clone.Schedules) r.Id = Guid.NewGuid();
        return await SavePlanAsync(clone);
    }

    public async Task<List<Guid>> RunPlanNowAsync(Guid planId, BackupType? backupType)
    {
        var p = await ctx.Plans.GetAsync(planId) ?? throw new InvalidOperationException("Plan not found.");
        var rule = p.Schedules.FirstOrDefault(r => r.Enabled && (backupType is null || r.BackupType == backupType))
                   ?? new ScheduleRule { BackupType = backupType ?? BackupType.Full, CopyOnly = true, Label = "Run now" };
        var ids = new List<Guid>();
        await scheduler.CreateJobsAsync(p, rule, null, true, CancellationToken.None, ids);
        executor.Wake();
        await Audit("PlanRunNow", p.Name, $"{rule.BackupType}: {ids.Count} job(s)");
        return ids;
    }

    public async Task SetPlanStateAsync(Guid planId, bool enabled, bool paused)
    {
        var p = await ctx.Plans.GetAsync(planId) ?? throw new InvalidOperationException("Plan not found.");
        p.Enabled = enabled; p.Paused = paused;
        if (enabled && !paused) p.LastEvaluatedUtc = DateTimeOffset.UtcNow; // resuming never back-fills missed runs
        await ctx.Plans.UpsertAsync(p);
        await Audit("PlanState", p.Name, $"enabled={enabled} paused={paused}");
    }

    public async Task SkipNextRunAsync(Guid planId)
    {
        var p = await ctx.Plans.GetAsync(planId) ?? throw new InvalidOperationException("Plan not found.");
        var tz = ScheduleCalculator.ResolveTimeZone(p.TimeZoneId);
        var next = p.Schedules.Where(r => r.Enabled).Select(r => ScheduleCalculator.GetNextOccurrence(r, DateTimeOffset.UtcNow, tz)).Where(t => t is not null).Min();
        if (next is null) throw new InvalidOperationException("The plan has no upcoming run.");
        p.SkipNextRunUntilUtc = next;
        await ctx.Plans.UpsertAsync(p);
        await Audit("PlanSkipNext", p.Name, $"{next:u}");
    }

    public async Task<List<ScheduleOccurrence>> GetCalendarAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, Guid? planId)
    {
        if (toUtc - fromUtc > TimeSpan.FromDays(62)) toUtc = fromUtc.AddDays(62);
        var result = new List<ScheduleOccurrence>();
        foreach (var p in (await ctx.Plans.GetAllAsync()).Where(p => p.Enabled && (planId is null || p.Id == planId)))
            result.AddRange(await OccurrencesAsync(p, fromUtc, toUtc, 5000));
        return result.OrderBy(o => o.WhenUtc).ToList();
    }

    private async Task<List<ScheduleOccurrence>> OccurrencesAsync(BackupPlan p, DateTimeOffset from, DateTimeOffset to, int max)
    {
        var tz = ScheduleCalculator.ResolveTimeZone(p.TimeZoneId);
        var dbCount = p.Targets.Count == 0 ? 0 : (await targets.ResolveAsync(p, CancellationToken.None)).Count;
        return p.Schedules.Where(r => r.Enabled)
            .SelectMany(r => ScheduleCalculator.GetOccurrences(r, from, to, tz, max)
                .Where(w => p.SkipNextRunUntilUtc is null || w > p.SkipNextRunUntilUtc)
                .Select(w => new ScheduleOccurrence { WhenUtc = w, PlanId = p.Id, PlanName = p.Name, RuleId = r.Id, BackupType = r.BackupType, CopyOnly = r.CopyOnly, DatabaseCount = dbCount }))
            .OrderBy(o => o.WhenUtc).Take(max).ToList();
    }

    public async Task<List<ScheduleOccurrence>> PreviewScheduleAsync(BackupPlan plan, int count) =>
        await OccurrencesAsync(plan, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(62), Math.Clamp(count, 1, 500));

    public Task<List<PlanCheck>> TestPlanAsync(BackupPlan plan) => diagnostics.TestPlanAsync(plan);

    public async Task<List<RetentionPreviewRow>> PreviewRetentionAsync(BackupPlan plan)
    {
        var items = await retention.PreviewAsync(plan, CancellationToken.None);
        return items.Select(i => new RetentionPreviewRow
        {
            BackupId = i.Record.Id, DatabaseName = i.Record.DatabaseName, ServerName = i.Record.ServerName, FileName = i.Record.FileName,
            EndUtc = i.Record.EndUtc, BackupType = i.Record.BackupType, DestinationName = i.Destination.Name, Keep = i.Keep,
            Reasons = i.Reasons.ToList(), SizeBytes = i.Record.FinalSizeBytes,
        }).OrderBy(r => r.DatabaseName).ThenByDescending(r => r.EndUtc).ToList();
    }

    public async Task ApproveRetentionAsync(Guid planId)
    {
        var p = await ctx.Plans.GetAsync(planId) ?? throw new InvalidOperationException("Plan not found.");
        if (!p.Retention.HasAnyRule) throw new InvalidOperationException("The retention policy has no rules to approve.");
        p.Retention.Enabled = true;
        p.Retention.ApprovedUtc = DateTimeOffset.UtcNow;
        p.Retention.ApprovedBy = Caller;
        await ctx.Plans.UpsertAsync(p);
        await Audit("RetentionApproved", p.Name,
            $"last={p.Retention.KeepLastCount} days={p.Retention.KeepLastDays} D/W/M/Y={p.Retention.KeepDaily}/{p.Retention.KeepWeekly}/{p.Retention.KeepMonthly}/{p.Retention.KeepYearly}");
    }

    // ------------------------------------------------------------------ jobs

    public async Task<List<JobProgress>> GetActiveJobsAsync()
    {
        var live = ctx.Progress.Snapshot().ToDictionary(p => p.JobId);
        var result = live.Values.ToList();
        foreach (var j in await ctx.Jobs.GetActiveAsync())
        {
            if (live.ContainsKey(j.Id)) continue;
            var stage = j.Status == JobStatus.WaitingForDevice ? JobStage.Transferring : j.Stage;
            result.Add(new JobProgress(j.Id, j.ServerId, j.DatabaseName, j.PlanName, j.BackupType, stage, j.Status, null, null,
                j.DatabaseSizeBytes, j.ArtifactSizeBytes, j.StartedUtc is { } s ? DateTimeOffset.UtcNow - s : TimeSpan.Zero, null, null,
                j.Status == JobStatus.WaitingForRetry ? $"Retry at {j.NextAttemptUtc:u}: {j.ErrorMessage}" : j.ErrorMessage));
        }
        // Finished jobs that still have destinations being retried
        foreach (var group in (await ctx.Jobs.GetPendingTransfersAsync()).GroupBy(t => t.JobId))
        {
            if (result.Any(r => r.JobId == group.Key)) continue;
            if (await ctx.Jobs.GetAsync(group.Key) is not { } j) continue;
            var waiting = group.Any(t => t.Status == TransferStatus.WaitingForDevice);
            result.Add(new JobProgress(j.Id, j.ServerId, j.DatabaseName, j.PlanName, j.BackupType, JobStage.Transferring,
                waiting ? JobStatus.WaitingForDevice : JobStatus.WaitingForRetry, null, null, j.DatabaseSizeBytes, j.ArtifactSizeBytes, TimeSpan.Zero, null,
                null, string.Join("; ", group.Select(t => $"{t.Status}: {t.ErrorMessage}"))));
        }
        return result;
    }

    public async Task<List<BackupJob>> GetJobHistoryAsync(JobQuery query) => (await ctx.Jobs.QueryAsync(query)).ToList();

    public async Task<JobDetail?> GetJobAsync(Guid jobId)
    {
        var j = await ctx.Jobs.GetAsync(jobId);
        if (j is null) return null;
        var server = await ctx.Servers.GetAsync(j.ServerId);
        return new JobDetail
        {
            Job = j, Transfers = (await ctx.Jobs.GetTransfersAsync(jobId)).ToList(), Log = (await ctx.Jobs.GetLogAsync(jobId)).ToList(),
            ServerDisplayName = server?.DisplayName ?? "",
        };
    }

    public async Task CancelJobAsync(Guid jobId)
    {
        var j = await ctx.Jobs.GetAsync(jobId) ?? throw new InvalidOperationException("Job not found.");
        j.CancelRequested = true;
        await ctx.Jobs.UpdateAsync(j);
        if (!executor.Cancel(jobId) && j.Status is JobStatus.Queued or JobStatus.WaitingForRetry or JobStatus.WaitingForDevice)
        {
            j.Status = JobStatus.Cancelled; j.FinishedUtc = DateTimeOffset.UtcNow;
            await ctx.SaveJobAsync(j);
        }
        foreach (var t in (await ctx.Jobs.GetTransfersAsync(jobId)).Where(t => !TransferService.IsTerminal(t)))
        {
            t.Status = TransferStatus.Skipped; t.ErrorMessage = "Cancelled by operator";
            await ctx.Jobs.UpsertTransferAsync(t);
        }
        await Audit("JobCancelled", $"{j.DatabaseName} {j.ShortId}");
    }

    public async Task RetryJobAsync(Guid jobId)
    {
        var j = await ctx.Jobs.GetAsync(jobId) ?? throw new InvalidOperationException("Job not found.");
        if (j.Status is JobStatus.Running or JobStatus.Queued) throw new InvalidOperationException("The job is already running or queued.");
        var resetTransfers = (await ctx.Jobs.GetTransfersAsync(jobId)).Where(t => t.Status is TransferStatus.Failed or TransferStatus.Skipped or TransferStatus.WaitingForRetry).ToList();
        foreach (var t in resetTransfers)
        {
            t.Status = TransferStatus.Pending; t.Attempt = 0; t.NextAttemptUtc = null; t.ErrorMessage = null;
            await ctx.Jobs.UpsertTransferAsync(t);
        }
        if (j.Status == JobStatus.PartialSuccess && j.StagedArtifactPath is not null && File.Exists(j.StagedArtifactPath))
        {
            // Backup is intact – only destinations are retried by the transfer worker.
            await Audit("JobRetryDestinations", $"{j.DatabaseName} {j.ShortId}", $"{resetTransfers.Count} destination(s)");
            return;
        }
        j.Status = JobStatus.Queued; j.Attempt = 0; j.NextAttemptUtc = null; j.CancelRequested = false; j.ErrorMessage = null; j.FinishedUtc = null;
        // Restart from the beginning if the staged artifact is gone.
        if (j.StagedArtifactPath is null || !File.Exists(j.StagedArtifactPath))
        {
            j.Stage = JobStage.Queued; j.BaseFileName = null; j.StagedArtifactPath = null; j.Verification = BackupVerificationState.None;
            j.Encrypted = false; j.CatalogBackupId = null; j.SqlHeaderJson = null;
        }
        await ctx.SaveJobAsync(j);
        executor.Wake();
        await Audit("JobRetry", $"{j.DatabaseName} {j.ShortId}", $"from stage {j.Stage}");
    }

    // ------------------------------------------------------------------ catalog

    public async Task<List<BackupRecord>> QueryCatalogAsync(CatalogQuery query) => (await ctx.Catalog.QueryAsync(query)).ToList();

    public async Task SetBackupLockAsync(Guid backupId, bool locked)
    {
        var r = await ctx.Catalog.GetAsync(backupId) ?? throw new InvalidOperationException("Backup not found.");
        r.ManualLock = locked;
        await ctx.Catalog.UpdateAsync(r);
        await Audit(locked ? "BackupLocked" : "BackupUnlocked", r.FileName);
    }

    public async Task<List<PlanCheck>> VerifyBackupAsync(Guid backupId, Guid? destinationId)
    {
        var r = await ctx.Catalog.GetAsync(backupId) ?? throw new InvalidOperationException("Backup not found.");
        var checks = new List<PlanCheck>();
        foreach (var l in r.Locations.Where(l => l.DeletedUtc is null && (destinationId is null || l.DestinationId == destinationId)))
        {
            var d = await ctx.Destinations.GetAsync(l.DestinationId);
            if (d is null) { checks.Add(new PlanCheck { Name = l.Path, Success = false, Severity = Severity.Warning, Detail = "Destination was deleted." }); continue; }
            try
            {
                var v = await ctx.Storage.Get(d.Kind).VerifyAsync(d, new RemoteRef(l.Path, l.RemoteId), r.FinalSizeBytes, r.FinalSha256, true, CancellationToken.None);
                checks.Add(new PlanCheck { Name = $"{d.Name}: {r.FileName}", Success = v.Success, Severity = v.Success ? Severity.Success : Severity.Error, Detail = $"{v.Method}: {v.Detail}" });
                if (v.Success) { l.VerifiedUtc = DateTimeOffset.UtcNow; l.Status = TransferStatus.Verified; l.VerificationMethod = v.Method; await ctx.Catalog.UpsertLocationAsync(l); }
            }
            catch (Exception ex)
            {
                checks.Add(new PlanCheck { Name = $"{d.Name}: {r.FileName}", Success = false, Severity = Severity.Error, Detail = ex.Message });
            }
        }
        await Audit("BackupVerify", r.FileName, $"{checks.Count(c => c.Success)}/{checks.Count} copies verified");
        return checks;
    }

    public async Task<CatalogRebuildReport> RebuildCatalogAsync(List<Guid> destinationIds)
    {
        var (found, added, known, locs, errors) = await catalog.RebuildAsync(destinationIds, CancellationToken.None);
        return new CatalogRebuildReport { ManifestsFound = found, Added = added, AlreadyKnown = known, LocationsAdded = locs, Errors = errors };
    }

    // ------------------------------------------------------------------ restore

    private static RestoreSourceRequest Map(RestoreAnalysisRequest r) => new()
    {
        BackupId = r.BackupId, ServerId = r.ServerId, DatabaseName = r.DatabaseName, PointInTimeUtc = r.PointInTimeUtc, PreferredDestinationId = r.PreferredDestinationId,
    };

    public async Task<RestoreAnalysis> AnalyzeRestoreAsync(RestoreAnalysisRequest request)
    {
        var a = await restore.AnalyzeAsync(Map(request), request.TargetServerId, CancellationToken.None);
        return new RestoreAnalysis
        {
            CanRestore = a.Plan.IsValid && (a.AvailableStagingBytes == 0 || a.AvailableStagingBytes >= a.RequiredStagingBytes),
            Error = a.Plan.Error, Sequence = a.Plan.Sequence.ToList(), RecoverableToUtc = a.Plan.RecoverableToUtc,
            RequiredStagingBytes = a.RequiredStagingBytes, AvailableStagingBytes = a.AvailableStagingBytes, RequiredDataBytes = a.RequiredDataBytes,
            Warnings = a.Warnings, Files = a.Plan.Sequence.FirstOrDefault()?.DatabaseFiles ?? new(),
            DefaultDataFolder = a.DefaultDataFolder, DefaultLogFolder = a.DefaultLogFolder,
        };
    }

    public async Task<string> RequestOverwriteApprovalAsync(Guid targetServerId, string databaseName, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 10) throw new ArgumentException("Give a reason (at least 10 characters) – it is recorded in the audit log.");
        var server = await ctx.Servers.GetAsync(targetServerId) ?? throw new InvalidOperationException("Server not found.");
        var token = approvals.Issue(targetServerId, databaseName, Caller);
        await Audit("RestoreOverwriteApprovalIssued", $"{server.DisplayName}/{databaseName}", reason);
        return token;
    }

    public async Task<Guid> StartRestoreAsync(RestoreRequest request)
    {
        var caller = Caller;
        var exec = new RestoreExecution
        {
            Source = Map(request.Source), TargetServerId = request.TargetServerId, TargetDatabaseName = request.TargetDatabaseName,
            DataFolder = request.DataFolder, LogFolder = request.LogFolder, LeaveRestoring = request.LeaveRestoring,
            OverwriteExisting = request.OverwriteExisting, OverwriteConfirmationName = request.OverwriteConfirmationName,
            OverwriteApprovalToken = request.OverwriteApprovalToken, RequestedBy = caller,
        };
        // Validate synchronously the parts that do not need data movement, so the UI gets immediate errors.
        var target = await ctx.Servers.GetAsync(request.TargetServerId) ?? throw new InvalidOperationException("Target server not found.");
        if (await ctx.Sql.DatabaseExistsAsync(target, request.TargetDatabaseName, CancellationToken.None) && !request.OverwriteExisting)
            throw new InvalidOperationException($"Database '{request.TargetDatabaseName}' already exists on {target.DisplayName}. Choose a new name.");
        var opId = Guid.NewGuid();
        _ = Task.Run(async () =>
        {
            try { await restore.ExecuteAsync(exec, CancellationToken.None); }
            catch (Exception ex)
            {
                ctx.Events.Notification(new NotificationMessage(NotificationEvent.BackupFailed, Severity.Error, "Restore failed",
                    $"Restore of {request.TargetDatabaseName} on {target.DisplayName} failed: {ex.Message}", target.DisplayName, request.TargetDatabaseName));
            }
        });
        return opId;
    }

    public async Task<List<RestoreOperation>> GetRestoreHistoryAsync(int take) => (await ctx.Catalog.GetRestoreOperationsAsync(Math.Clamp(take, 1, 5000))).ToList();

    public async Task<RestoreTestConfig> GetRestoreTestConfigAsync()
    {
        var s = await ctx.Settings.GetAsync<RestoreTestSettings>(RestoreTestSettings.Key) ?? new RestoreTestSettings();
        return new RestoreTestConfig { Enabled = s.Enabled, TestServerId = s.TestServerId, Schedule = s.Schedule, Databases = s.Databases, DropAfterTest = s.DropAfterTest, RunCheckDb = s.RunCheckDb };
    }

    public async Task SaveRestoreTestConfigAsync(RestoreTestConfig config)
    {
        if (config.TestServerId is { } id)
        {
            var server = await ctx.Servers.GetAsync(id) ?? throw new InvalidOperationException("Server not found.");
            if (!server.IsRestoreTestServer) throw new InvalidOperationException($"'{server.DisplayName}' is not flagged as a restore-test server. Flag it in SQL Servers first (never use a production server).");
        }
        var s = await ctx.Settings.GetAsync<RestoreTestSettings>(RestoreTestSettings.Key) ?? new RestoreTestSettings();
        s.Enabled = config.Enabled; s.TestServerId = config.TestServerId; s.Schedule = config.Schedule; s.Databases = config.Databases;
        s.DropAfterTest = config.DropAfterTest; s.RunCheckDb = config.RunCheckDb;
        s.LastRunUtc ??= DateTimeOffset.UtcNow;
        await ctx.Settings.SetAsync(RestoreTestSettings.Key, s);
        await Audit("RestoreTestConfig", null, $"enabled={s.Enabled} server={s.TestServerId}");
    }

    public Task<Guid> RunRestoreTestNowAsync(Guid backupId)
    {
        var caller = Caller;
        var id = Guid.NewGuid();
        _ = Task.Run(async () =>
        {
            try { await restoreTests.RunAsync(backupId, caller, CancellationToken.None); }
            catch (Exception ex)
            {
                ctx.Events.Notification(new NotificationMessage(NotificationEvent.RestoreTestFailed, Severity.Error, "Restore test failed", ex.Message));
            }
        });
        return Task.FromResult(id);
    }

    // ------------------------------------------------------------------ compression

    public Task<CompressionSummary> GetCompressionSummaryAsync(Guid? serverId) => dashboard.CompressionSummaryAsync(serverId);

    public async Task<Guid> RunBenchmarkAsync(BenchmarkRequest request)
    {
        if (request.Candidates.Count == 0) throw new ArgumentException("Select at least one method to benchmark.");
        var r = await ctx.Catalog.GetAsync(request.BackupId) ?? throw new InvalidOperationException("Backup not found.");
        var id = benchmarks.Start(request.BackupId, request.Candidates.Select(c => (c.Format, c.Level)).ToList());
        await Audit("CompressionBenchmark", r.FileName, string.Join(", ", request.Candidates.Select(c => $"{c.Format}/{c.Level}")));
        return id;
    }

    public async Task<List<BenchmarkResult>> GetBenchmarkResultsAsync(Guid? backupId) =>
        (await ctx.Metrics.GetBenchmarksAsync(backupId)).Select(b => new BenchmarkResult
        {
            BenchmarkId = b.BenchmarkId, BackupId = b.BackupId, DatabaseName = b.DatabaseName, InputBytes = b.InputBytes, Format = b.Format, Level = b.Level,
            OutputBytes = b.OutputBytes, Seconds = b.Seconds, CpuPercent = b.CpuPercent, PeakMemoryBytes = b.PeakMemoryBytes, Verified = b.Verified,
            Error = b.Error, CompletedUtc = b.CompletedUtc,
        }).ToList();

    public Task<List<string>> GetAvailableCompressionEnginesAsync() =>
        Task.FromResult(ctx.CompressionEngines.Select(e => e.IsAvailable ? e.Format.ToString() : $"{e.Format} (unavailable: {e.UnavailableReason})").ToList());

    // ------------------------------------------------------------------ notifications

    public async Task<List<NotificationChannel>> GetNotificationChannelsAsync() => (await channels.GetAllAsync()).ToList();

    public async Task<NotificationChannel> SaveNotificationChannelAsync(NotificationChannel channel, string? secret)
    {
        if (string.IsNullOrWhiteSpace(channel.Name)) throw new ArgumentException("Channel name is required.");
        if (channel.Id == Guid.Empty) channel.Id = Guid.NewGuid();
        channel.SecretRef = $"notify:{channel.Id:N}";
        await StoreSecretAsync(channel.SecretRef, secret);
        await channels.UpsertAsync(channel);
        await Audit("NotificationChannelSaved", channel.Name, channel.Kind.ToString());
        return channel;
    }

    public async Task DeleteNotificationChannelAsync(Guid channelId)
    {
        await channels.DeleteAsync(channelId);
        await ctx.Secrets.DeleteAsync($"notify:{channelId:N}");
        await Audit("NotificationChannelDeleted", channelId.ToString());
    }

    public async Task<PlanCheck> TestNotificationChannelAsync(Guid channelId)
    {
        var ch = (await channels.GetAllAsync()).FirstOrDefault(c => c.Id == channelId) ?? throw new InvalidOperationException("Channel not found.");
        try
        {
            await integrations.SendDirectAsync(ch, new NotificationMessage(NotificationEvent.BackupSucceeded, Severity.Info, "SkyNova test notification",
                $"This is a test message from SkyNova Backup Center on {Environment.MachineName}, sent by {Caller}.", Environment.MachineName, null, DateTimeOffset.UtcNow));
            return new PlanCheck { Name = ch.Name, Success = true, Severity = Severity.Success, Detail = "Test message sent." };
        }
        catch (Exception ex)
        {
            return new PlanCheck { Name = ch.Name, Success = false, Severity = Severity.Error, Detail = ex.Message };
        }
    }

    public async Task<List<NotificationMessage>> GetRecentNotificationsAsync(int take) => (await ctx.Metrics.GetNotificationsAsync(Math.Clamp(take, 1, 2000))).ToList();

    // ------------------------------------------------------------------ diagnostics / reports / DR

    public Task<List<DiagnosticCheck>> RunDiagnosticsAsync() => diagnostics.RunAsync();
    public Task<string> ExportDiagnosticPackageAsync(string targetFolder) => diagnostics.ExportPackageAsync(targetFolder);
    public Task<ReportDataset> GetReportAsync(ReportRequest request) => reports.BuildAsync(request);
    public Task<DrStatus> GetDisasterRecoveryStatusAsync() => dashboard.DisasterRecoveryAsync();

    // ------------------------------------------------------------------ security

    public async Task<List<AppUser>> GetUsersAsync() => (await users.GetAllAsync()).ToList();

    public async Task SaveUserAsync(AppUser user)
    {
        if (string.IsNullOrWhiteSpace(user.AccountName)) throw new ArgumentException("Account name is required (DOMAIN\\user or group:DOMAIN\\group).");
        await users.UpsertAsync(user);
        await Audit("UserRoleSet", user.AccountName, user.Role.ToString());
    }

    public async Task DeleteUserAsync(string accountName)
    {
        await users.DeleteAsync(accountName);
        await Audit("UserRemoved", accountName);
    }

    public async Task<List<AuditEntry>> GetAuditAsync(DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int take) =>
        (await ctx.Audit.QueryAsync(fromUtc, toUtc, Math.Clamp(take, 1, 100_000))).ToList();

    public async Task<long?> VerifyAuditChainAsync()
    {
        var result = await ctx.Audit.VerifyChainAsync();
        await Audit("AuditChainVerified", null, result is null ? "intact" : $"tampering detected at entry {result}", result is null);
        return result;
    }

    public Task<List<EncryptionKeyInfo>> GetEncryptionKeysAsync() => integrations.GetKeysAsync();

    public async Task<EncryptionKeyInfo> CreateEncryptionKeyAsync(string name)
    {
        var k = await integrations.CreateKeyAsync(name);
        await Audit("EncryptionKeyCreated", k.KeyId, $"{name} fingerprint {k.Fingerprint}");
        return k;
    }

    public async Task ExportRecoveryKitAsync(string filePath, string passphrase)
    {
        await integrations.ExportRecoveryKitAsync(filePath, passphrase);
        await Audit("RecoveryKitExported", filePath);
    }

    public async Task<int> ImportRecoveryKitAsync(string filePath, string passphrase)
    {
        var n = await integrations.ImportRecoveryKitAsync(filePath, passphrase);
        await Audit("RecoveryKitImported", filePath, $"{n} key(s)");
        return n;
    }

    // ------------------------------------------------------------------ settings / config DR

    public Task<EngineSettings> GetEngineSettingsAsync() => ctx.GetEngineSettingsAsync();

    public async Task SaveEngineSettingsAsync(EngineSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.StagingFolder) || !Path.IsPathRooted(settings.StagingFolder)) throw new ArgumentException("The staging folder must be an absolute local path.");
        if (settings.StagingFolder.StartsWith(@"\\")) throw new ArgumentException("The staging folder must be local to the Backup Center (fast, reliable disk), not a network share.");
        if (settings.MaxConcurrentBackups is < 1 or > 64 || settings.MaxConcurrentTransfers is < 1 or > 64 || settings.MaxConcurrentCompressions is < 1 or > 32)
            throw new ArgumentException("Concurrency limits are out of range.");
        Directory.CreateDirectory(settings.StagingFolder);
        await ctx.Settings.SetAsync(EngineSettings.Key, settings);
        ctx.Limits.Apply(settings);
        await Audit("EngineSettingsSaved", null, $"staging={settings.StagingFolder} backups={settings.MaxConcurrentBackups} compress={settings.MaxConcurrentCompressions} transfers={settings.MaxConcurrentTransfers}");
    }

    public async Task ExportConfigurationAsync(string filePath, string passphrase)
    {
        await integrations.ExportConfigurationAsync(filePath, passphrase);
        await Audit("ConfigurationExported", filePath);
    }

    public async Task ImportConfigurationAsync(string filePath, string passphrase)
    {
        await integrations.ImportConfigurationAsync(filePath, passphrase);
        await Audit("ConfigurationImported", filePath);
    }

    // ------------------------------------------------------------------ storage (integration-specific parts in ServiceIntegrations)

    public async Task<List<StorageDestination>> GetDestinationsAsync() => (await ctx.Destinations.GetAllAsync()).ToList();

    public async Task<StorageDestination> SaveDestinationAsync(DestinationEdit edit)
    {
        var d = edit.Destination;
        if (string.IsNullOrWhiteSpace(d.Name)) throw new ArgumentException("Destination name is required.");
        switch (d.Kind)
        {
            case DestinationKind.Local when string.IsNullOrWhiteSpace(d.RootPath) || !Path.IsPathRooted(d.RootPath):
                throw new ArgumentException("Choose an absolute folder path.");
            case DestinationKind.Network when d.RootPath is null || !d.RootPath.StartsWith(@"\\"):
                throw new ArgumentException("Network destinations need a UNC path (\\\\server\\share\\folder); mapped drive letters are not visible to Windows services.");
            case DestinationKind.Usb when string.IsNullOrWhiteSpace(d.VolumeId):
                throw new ArgumentException("Select the USB disk (it is identified by its volume ID, not the drive letter).");
            case DestinationKind.GoogleDrive or DestinationKind.OneDrive when d.CloudAccountId is null:
                throw new ArgumentException("Connect and select a cloud account.");
        }
        var unknown = TemplateEngine.FindUnknownTokens(d.FolderTemplate);
        if (unknown.Count > 0) throw new ArgumentException("Unknown folder tokens: " + string.Join(", ", unknown));
        if (d.ImmutableStorage && d.Kind is not (DestinationKind.Network or DestinationKind.Local))
            throw new ArgumentException("This destination type does not provide enforced immutability; leave 'Immutable' off.");
        if (d.Id == Guid.Empty) d.Id = Guid.NewGuid();
        d.CredentialSecretRef = $"dest:{d.Id:N}:password";
        await StoreSecretAsync(d.CredentialSecretRef, edit.Password);
        var existing = await ctx.Destinations.GetAsync(d.Id);
        d.CreatedUtc = existing?.CreatedUtc ?? DateTimeOffset.UtcNow;
        await ctx.Destinations.UpsertAsync(d);
        await Audit(existing is null ? "DestinationAdded" : "DestinationUpdated", d.Name, $"{d.Kind} {d.RootPath ?? d.RemoteFolderPath}");
        return d;
    }

    public async Task DeleteDestinationAsync(Guid destinationId)
    {
        var d = await ctx.Destinations.GetAsync(destinationId) ?? throw new InvalidOperationException("Destination not found.");
        var plans = (await ctx.Plans.GetAllAsync()).Where(p => p.Destinations.Any(x => x.DestinationId == destinationId)).Select(p => p.Name).ToList();
        if (plans.Count > 0) throw new InvalidOperationException($"Used by plan(s): {string.Join(", ", plans)}.");
        await ctx.Destinations.DeleteAsync(destinationId);
        await ctx.Secrets.DeleteAsync($"dest:{destinationId:N}:password");
        await Audit("DestinationDeleted", d.Name, "files on the destination were NOT deleted");
    }

    public async Task<ProviderCheckResult> TestDestinationAsync(DestinationEdit edit)
    {
        var d = edit.Destination;
        string? tempRef = null;
        if (edit.Password is { Length: > 0 })
        {
            tempRef = $"temp:{Guid.NewGuid():N}";
            await ctx.Secrets.SetAsync(tempRef, edit.Password);
            d.CredentialSecretRef = tempRef;
        }
        else if (d.Id != Guid.Empty) d.CredentialSecretRef = $"dest:{d.Id:N}:password";
        try { return await ctx.Storage.Get(d.Kind).TestAsync(d, CancellationToken.None); }
        catch (Exception ex) { return new ProviderCheckResult { Success = false, Summary = ex.Message }; }
        finally { if (tempRef is not null) await ctx.Secrets.DeleteAsync(tempRef); }
    }

    public async Task<StorageSpaceInfo> GetDestinationSpaceAsync(Guid destinationId)
    {
        var d = await ctx.Destinations.GetAsync(destinationId) ?? throw new InvalidOperationException("Destination not found.");
        try { return await ctx.Storage.Get(d.Kind).GetSpaceAsync(d, CancellationToken.None); }
        catch (Exception ex) { return new StorageSpaceInfo { Available = false, Detail = ex.Message }; }
    }

    public Task<List<UsbVolume>> GetUsbVolumesAsync() => Task.FromResult(integrations.GetUsbVolumes());

    public async Task<List<CloudAccount>> GetCloudAccountsAsync() => (await ctx.Destinations.GetCloudAccountsAsync()).ToList();

    public async Task<CloudAccount> SaveCloudAccountAsync(CloudAccountEdit edit)
    {
        var a = edit.Account;
        if (a.Provider is not (DestinationKind.GoogleDrive or DestinationKind.OneDrive)) throw new ArgumentException("Unsupported cloud provider.");
        if (string.IsNullOrWhiteSpace(a.ClientId)) throw new ArgumentException("OAuth client ID is required.");
        if (a.Id == Guid.Empty) a.Id = Guid.NewGuid();
        a.TokenSecretRef = $"cloud:{a.Id:N}:refresh";
        a.ClientSecretRef = $"cloud:{a.Id:N}:client";
        await StoreSecretAsync(a.TokenSecretRef, edit.RefreshToken);
        await StoreSecretAsync(a.ClientSecretRef, edit.ClientSecret);
        if (edit.RefreshToken is { Length: > 0 }) { a.TokenRefreshedUtc = DateTimeOffset.UtcNow; a.LastAuthError = null; }
        await ctx.Destinations.UpsertCloudAccountAsync(a);
        await Audit("CloudAccountSaved", a.DisplayName, $"{a.Provider} {a.AccountEmail}");
        return a;
    }

    public async Task DeleteCloudAccountAsync(Guid accountId)
    {
        var used = (await ctx.Destinations.GetAllAsync()).Where(d => d.CloudAccountId == accountId).Select(d => d.Name).ToList();
        if (used.Count > 0) throw new InvalidOperationException($"Used by destination(s): {string.Join(", ", used)}.");
        await ctx.Destinations.DeleteCloudAccountAsync(accountId);
        await ctx.Secrets.DeleteAsync($"cloud:{accountId:N}:refresh");
        await ctx.Secrets.DeleteAsync($"cloud:{accountId:N}:client");
        await Audit("CloudAccountDeleted", accountId.ToString());
    }

    public Task<List<CloudFolder>> BrowseCloudFoldersAsync(Guid accountId, string? parentId) => integrations.BrowseCloudFoldersAsync(accountId, parentId);
}
