using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SkyNova.Backup.Service.Hosting;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Core.Naming;
using SkyNova.Data;
using SkyNova.Engine;
using SkyNova.Ipc.Contracts;
using SkyNova.Ipc.Transport;
using SkyNova.Security.Policy;

namespace SkyNova.Backup.Service.Api;

/// <summary>Diagnostics Center: real checks with causes and suggested fixes, plan pre-flight tests and a redacted support package.</summary>
public sealed class DiagnosticsRunner(EngineContext ctx, SqliteDatabase db, ServicePaths paths, TargetResolver targets, Scheduler scheduler, KeyVaultFacade keys)
{
    private static async Task<DiagnosticCheck> Timed(string area, string name, string target, Func<DiagnosticCheck, Task> body)
    {
        var c = new DiagnosticCheck { Area = area, Name = name, Target = target };
        var sw = Stopwatch.StartNew();
        try { await body(c); }
        catch (Exception ex)
        {
            c.Passed = false; c.Severity = Severity.Error; c.Message = ex.Message;
        }
        c.DurationMs = sw.Elapsed.TotalMilliseconds;
        return c;
    }

    public async Task<List<DiagnosticCheck>> RunAsync()
    {
        var checks = new List<DiagnosticCheck>();
        var settings = await ctx.GetEngineSettingsAsync();

        checks.Add(await Timed("Service", "Scheduler heartbeat", Environment.MachineName, c =>
        {
            c.Passed = scheduler.Healthy; c.Severity = c.Passed ? Severity.Success : Severity.Error;
            c.Message = scheduler.LastTickUtc is { } t ? $"Last tick {t:u}" : "The scheduler has not ticked yet.";
            if (!c.Passed) c.Suggestions.Add("Restart the SkyNova.Backup.Service service and check the service log.");
            return Task.CompletedTask;
        }));
        checks.Add(await Timed("Service", "Catalog database integrity", paths.DatabaseFile, async c =>
        {
            var r = await db.IntegrityCheckAsync();
            c.Passed = r == "ok"; c.Severity = c.Passed ? Severity.Success : Severity.Error; c.Message = $"PRAGMA integrity_check: {r}";
            if (!c.Passed) c.Suggestions.Add("Stop the service, restore skynova.db from the automatic copy in the data folder, or rebuild the catalog from manifests.");
        }));
        checks.Add(await Timed("Service", "Audit hash chain", "audit", async c =>
        {
            var r = await ctx.Audit.VerifyChainAsync();
            c.Passed = r is null; c.Severity = c.Passed ? Severity.Success : Severity.Error;
            c.Message = c.Passed ? "Audit trail is intact." : $"Audit entry {r} (or a later one) was modified or removed.";
        }));
        checks.Add(await Timed("Staging", "Staging folder", settings.StagingFolder, async c =>
        {
            Directory.CreateDirectory(settings.StagingFolder);
            var probe = Path.Combine(settings.StagingFolder, $".probe-{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(probe, "x"); File.Delete(probe);
            var (free, total) = DiskSpace.Get(settings.StagingFolder);
            c.Passed = free is null || free >= settings.StagingMinimumFreeBytes;
            c.Severity = c.Passed ? Severity.Success : Severity.Warning;
            c.Message = $"Writable. Free {Engine.Format.Bytes(free ?? 0)} of {Engine.Format.Bytes(total ?? 0)}.";
            if (!c.Passed) c.Suggestions.Add($"Free space is below the configured minimum ({Engine.Format.Bytes(settings.StagingMinimumFreeBytes)}). Move staging to a larger disk in Settings.");
        }));
        foreach (var e in ctx.CompressionEngines)
            checks.Add(await Timed("Compression", $"{e.Format} engine", e.Format.ToString(), c =>
            {
                c.Passed = e.IsAvailable; c.Severity = c.Passed ? Severity.Success : (e.Format == ArchiveFormat.SevenZip ? Severity.Warning : Severity.Error);
                c.Message = c.Passed ? "Available." : e.UnavailableReason ?? "Unavailable.";
                if (!c.Passed && e.Format == ArchiveFormat.SevenZip) c.Suggestions.Add("Repair the installation (it ships 7-Zip in the tools folder) or install 7-Zip. Until then plans fall back to Zstandard.");
                return Task.CompletedTask;
            }));

        foreach (var s in await ctx.Servers.GetAllAsync())
        {
            checks.Add(await Timed("SQL Server", "Connection", s.DisplayName, async c =>
            {
                var r = await ctx.Sql.TestConnectionAsync(s, CancellationToken.None);
                c.Passed = r.Success; c.Severity = r.Success ? Severity.Success : Severity.Error;
                c.Message = r.Success ? $"{r.Snapshot?.Edition} {r.Snapshot?.ProductVersion} – {r.Snapshot?.LatencyMs:0} ms" : $"[{r.Diagnosis?.Category}] {r.Diagnosis?.Message}";
                if (r.Diagnosis is { } d) c.Suggestions.AddRange(d.Suggestions);
                if (r.Snapshot is { } snap && !snap.HasBackupPermission && !snap.IsSysAdmin)
                {
                    c.Severity = Severity.Warning;
                    c.Suggestions.Add("The login cannot back up some databases. Grant db_backupoperator in each database (sysadmin is not needed).");
                }
            }));
            if (s.StagingMode != StagingMode.SameMachine)
                checks.Add(await Timed("SQL Server", "Staging share access", s.DisplayName, async c =>
                {
                    var folder = PathMapper.CenterFolder(s);
                    Directory.CreateDirectory(folder);
                    var probe = Path.Combine(folder, $".skynova-probe-{Guid.NewGuid():N}");
                    await File.WriteAllTextAsync(probe, "x"); File.Delete(probe);
                    c.Passed = true; c.Severity = Severity.Success; c.Message = $"Service can write {folder}.";
                }));
        }

        foreach (var d in await ctx.Destinations.GetAllAsync())
            checks.Add(await Timed("Storage", "Destination", d.Name, async c =>
            {
                var r = await ctx.Storage.Get(d.Kind).TestAsync(d, CancellationToken.None);
                c.Passed = r.Success; c.Severity = r.Success ? Severity.Success : (d.Kind == DestinationKind.Usb ? Severity.Warning : Severity.Error);
                c.Message = r.Summary;
                c.Suggestions.AddRange(r.Details);
            }));

        var plans = await ctx.Plans.GetAllAsync();
        foreach (var p in plans.Where(p => p.Encryption.EncryptArchive && p.Encryption.KeyId is not null))
            checks.Add(await Timed("Security", "Encryption key", p.Name, async c =>
            {
                var ok = await keys.ExistsAsync(p.Encryption.KeyId!);
                var exported = await keys.IsExportedAsync(p.Encryption.KeyId!);
                c.Passed = ok && exported; c.Severity = !ok ? Severity.Error : exported ? Severity.Success : Severity.Warning;
                c.Message = !ok ? "The plan's encryption key is missing – encrypted backups cannot be created or restored." :
                    exported ? "Key present and included in an exported recovery kit." : "Key present but NOT included in any exported recovery kit.";
                if (!exported) c.Suggestions.Add("Export a recovery kit (Security → Encryption keys) and store it offline. Without it, encrypted backups are unrecoverable if this machine is lost.");
            }));
        return checks;
    }

    public async Task<List<PlanCheck>> TestPlanAsync(BackupPlan plan)
    {
        var checks = new List<PlanCheck>();
        void Add(string n, bool ok, string detail, Severity? sev = null) => checks.Add(new PlanCheck { Name = n, Success = ok, Severity = sev ?? (ok ? Severity.Success : Severity.Error), Detail = detail });

        var unknown = TemplateEngine.FindUnknownTokens(plan.FileNameTemplate);
        Add("File name template", unknown.Count == 0, unknown.Count == 0 ? $"Preview: {FileNameTemplate.Preview(plan.FileNameTemplate)}" : "Unknown tokens: " + string.Join(", ", unknown));
        var dbs = plan.Targets.Count == 0 ? [] : await targets.ResolveAsync(plan, CancellationToken.None);
        Add("Databases selected", dbs.Count > 0, $"{dbs.Count} database(s) resolved from the plan's targets.", dbs.Count > 0 ? null : Severity.Warning);
        Add("Schedules", plan.Schedules.Any(s => s.Enabled), plan.Schedules.Any(s => s.Enabled) ? string.Join("; ", plan.Schedules.Where(s => s.Enabled).Select(Core.Scheduling.ScheduleCalculator.Describe)) : "No enabled schedule – the plan only runs on demand.", plan.Schedules.Any(s => s.Enabled) ? null : Severity.Warning);
        var needsConsent = plan.Schedules.Any(s => s.Enabled && (s.BackupType == BackupType.Log || (s.BackupType == BackupType.Full && !s.CopyOnly)));
        if (needsConsent)
            Add("Log chain impact", plan.ChainImpactAcknowledged, plan.ChainImpactAcknowledged
                    ? "Acknowledged: this plan takes non-copy-only full and/or log backups, which become part of the databases' backup chain."
                    : "This plan takes log or non-copy-only full backups which affect existing backup chains. Acknowledge this in the plan wizard.",
                plan.ChainImpactAcknowledged ? Severity.Warning : Severity.Error);
        if (plan.Schedules.Any(s => s.Enabled && s.BackupType == BackupType.Differential) && !plan.Schedules.Any(s => s.Enabled && s.BackupType == BackupType.Full && !s.CopyOnly))
            Add("Differential base", false, "Differential backups need a non-copy-only full backup as base. Add a full (non-copy-only) schedule or make sure another tool takes one.", Severity.Warning);
        if (plan.Encryption.EncryptArchive)
        {
            var ok = plan.Encryption.KeyId is not null && await keys.ExistsAsync(plan.Encryption.KeyId);
            Add("Encryption key", ok, ok ? "Key available." : "Selected key not found.");
        }
        var engine = ctx.Engine(plan.Compression.Format is ArchiveFormat.Smart ? ArchiveFormat.Zstd : plan.Compression.Format);
        if (plan.Compression.Format is not (ArchiveFormat.None or ArchiveFormat.NativeOnly))
            Add("Compression engine", engine?.IsAvailable == true, engine?.IsAvailable == true ? $"{engine.Format} available." : $"{plan.Compression.Format} unavailable: {engine?.UnavailableReason}", engine?.IsAvailable == true ? null : Severity.Warning);
        foreach (var pd in plan.Destinations)
        {
            var d = await ctx.Destinations.GetAsync(pd.DestinationId);
            if (d is null) { Add("Destination", false, $"Destination {pd.DestinationId} no longer exists."); continue; }
            try
            {
                var r = await ctx.Storage.Get(d.Kind).TestAsync(d, CancellationToken.None);
                Add($"Destination: {d.Name} ({pd.Role})", r.Success, r.Summary, r.Success ? null : pd.Role == DestinationRole.Required ? Severity.Error : Severity.Warning);
            }
            catch (Exception ex) { Add($"Destination: {d.Name}", false, ex.Message); }
        }
        foreach (var serverId in dbs.Select(x => x.ServerId).Distinct())
        {
            var s = await ctx.Servers.GetAsync(serverId);
            if (s is null) continue;
            var r = await ctx.Sql.TestConnectionAsync(s, CancellationToken.None);
            Add($"SQL Server: {s.DisplayName}", r.Success, r.Success ? $"Connected ({r.Snapshot?.LatencyMs:0} ms)" : $"{r.Diagnosis?.Message} {string.Join(" ", r.Diagnosis?.Suggestions ?? [])}");
            if (r.Snapshot is { } snap && !snap.SupportsNativeCompression && plan.Compression.UseNativeCompression)
                Add($"Native compression: {s.DisplayName}", true, "This edition does not support native backup compression; the external archive compression will do all the work.", Severity.Info);
        }
        var settings = await ctx.GetEngineSettingsAsync();
        var (free, _) = DiskSpace.Get(settings.StagingFolder);
        Add("Staging space", free is null || free > settings.StagingMinimumFreeBytes, $"Free in staging: {Engine.Format.Bytes(free ?? 0)}", free is null || free > settings.StagingMinimumFreeBytes ? null : Severity.Warning);
        return checks;
    }

    /// <summary>
    /// Writes a support ZIP: diagnostics results, service status, recent job errors, configuration WITHOUT secrets and the
    /// last log files. All text passes through <see cref="SecretRedactor"/> with the known secret values, so passwords and
    /// tokens are removed even if they leaked into an error message.
    /// </summary>
    public async Task<string> ExportPackageAsync(string targetFolder)
    {
        if (string.IsNullOrWhiteSpace(targetFolder) || !Path.IsPathRooted(targetFolder)) throw new ArgumentException("Choose an absolute folder.");
        Directory.CreateDirectory(targetFolder);
        var file = Path.Combine(targetFolder, PathSanitizer.MakeUnique($"SkyNova-Diagnostics-{Environment.MachineName}-{DateTime.UtcNow:yyyyMMdd-HHmmss}", ".zip", n => File.Exists(Path.Combine(targetFolder, n))));
        var known = new List<string?>();
        foreach (var r in await ctx.Secrets.ListRefsAsync())
            if (!r.StartsWith("archive-key:")) known.Add(await ctx.Secrets.GetAsync(r));
        string Clean(string s) => SecretRedactor.Redact(s, known)!;

        await using var fs = new FileStream(file, FileMode.CreateNew);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        async Task Put(string name, string content)
        {
            var e = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal);
            await using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
            await w.WriteAsync(Clean(content));
        }
        var json = new JsonSerializerOptions(IpcJson.Options) { WriteIndented = true };
        await Put("diagnostics.json", JsonSerializer.Serialize(await RunAsync(), json));
        await Put("environment.txt", $"Machine: {Environment.MachineName}\nOS: {Environment.OSVersion}\n.NET: {Environment.Version}\nProcessors: {Environment.ProcessorCount}\nService started: {BackupCenterApi.StartedUtc:u}\nData: {paths.DataDirectory}\n");
        var servers = (await ctx.Servers.GetAllAsync()).Select(s => new { s.DisplayName, s.DataSource, s.AuthMode, s.Username, s.Encrypt, s.StagingMode, s.ServerBackupFolder, s.CenterAccessFolder, s.IsRestoreTestServer });
        await Put("servers.json", JsonSerializer.Serialize(servers, json));
        await Put("plans.json", JsonSerializer.Serialize(await ctx.Plans.GetAllAsync(), json));
        await Put("destinations.json", JsonSerializer.Serialize((await ctx.Destinations.GetAllAsync()).Select(d => new { d.Name, d.Kind, d.RootPath, d.VolumeLabel, d.RemoteFolderPath, d.FolderTemplate, d.Enabled }), json));
        await Put("settings.json", JsonSerializer.Serialize(await ctx.GetEngineSettingsAsync(), json));
        var jobs = await ctx.Jobs.QueryAsync(new JobQuery { FromUtc = DateTimeOffset.UtcNow.AddDays(-7), Take = 2000 });
        await Put("jobs-7d.json", JsonSerializer.Serialize(jobs.Select(j => new { j.ShortId, j.DatabaseName, j.BackupType, j.Status, j.Stage, j.Attempt, j.StartedUtc, j.FinishedUtc, j.ErrorCategory, j.ErrorMessage, j.DecisionLog }), json));
        if (Directory.Exists(paths.LogDirectory))
            foreach (var log in new DirectoryInfo(paths.LogDirectory).EnumerateFiles("*.*").OrderByDescending(f => f.LastWriteTimeUtc).Take(5))
            {
                using var s = new FileStream(log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var r = new StreamReader(s);
                await Put("logs/" + log.Name, await r.ReadToEndAsync());
            }
        return file;
    }
}

/// <summary>Small helper so diagnostics and DR code do not depend on KeyVault internals.</summary>
public sealed class KeyVaultFacade(Security.Keys.KeyVault vault, ISettingsRepository settings)
{
    public async Task<bool> ExistsAsync(string keyId) => await vault.GetKeyInfoAsync(keyId) is not null;
    public async Task<bool> IsExportedAsync(string keyId) =>
        (await settings.GetAsync<List<string>>(ServiceIntegrations.KeyExportMarkerSetting))?.Contains(keyId) == true;
}
