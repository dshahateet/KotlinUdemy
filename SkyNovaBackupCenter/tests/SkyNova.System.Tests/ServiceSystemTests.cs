using System.Diagnostics;
using Microsoft.Data.SqlClient;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Ipc.Contracts;
using SkyNova.Ipc.Transport;

namespace SkyNova.SystemTests;

/// <summary>
/// System test: starts the real SkyNova.Backup.Service executable (own data directory, own pipe name), drives it only
/// through the IPC client exactly as the desktop app does, and runs a complete scenario against the lab SQL Server:
/// register server → discover → destination → key → plan → Backup Now → job completes → catalog → dashboard → reports →
/// diagnostics → DR status → configuration export/import → restore to a new name. Skipped when the lab server or the
/// built service is not available.
/// </summary>
public sealed class ServiceSystemTests : IAsyncLifetime
{
    private static string SqlHost => Environment.GetEnvironmentVariable("SKYNOVA_IT_SQL_HOST") ?? "localhost";
    private static int SqlPort => int.Parse(Environment.GetEnvironmentVariable("SKYNOVA_IT_SQL_PORT") ?? "14333");
    private static string SqlPassword => Environment.GetEnvironmentVariable("SKYNOVA_IT_SQL_PASSWORD") ?? "SkyN0va!Test#2026";
    private static string ServerShare => Environment.GetEnvironmentVariable("SKYNOVA_IT_SERVER_SHARE") ?? "/share";
    private static string HostShare => Environment.GetEnvironmentVariable("SKYNOVA_IT_HOST_SHARE") ?? "/srv/skynova-share";
    private static string Master => $"Server=tcp:{SqlHost},{SqlPort};User ID=sa;Password={SqlPassword};Encrypt=True;TrustServerCertificate=True;Connect Timeout=5";

    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private string Root => Path.Combine(Path.GetTempPath(), "skynova-sys-" + _run);
    private string PipeName => "SkyNova.Test." + _run;
    private string Db => "SkyNovaSys_" + _run;
    private Process? _service;
    private PipeClient? _client;
    private string? _skip;
    private string? _initError;
    private readonly List<string> _dbs = new();

    private static string? FindServiceDll()
    {
        // On Linux CI the service must be built for linux-x64 (native SQLite); build/build.sh passes it here.
        if (Environment.GetEnvironmentVariable("SKYNOVA_SERVICE_DLL") is { Length: > 0 } explicitDll) return File.Exists(explicitDll) ? explicitDll : null;
        if (!OperatingSystem.IsWindows()) return null;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SkyNova.BackupCenter.sln"))) dir = dir.Parent;
        if (dir is null) return null;
        var bin = Path.Combine(dir.FullName, "src", "SkyNova.Backup.Service", "bin");
        return Directory.Exists(bin)
            ? Directory.EnumerateFiles(bin, "SkyNova.Backup.Service.dll", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
    }

    public async ValueTask InitializeAsync()
    {
        try
        {
            await using var c = new SqlConnection(Master);
            await c.OpenAsync();
            await using var cmd = new SqlCommand($"CREATE DATABASE [{Db}]; ALTER DATABASE [{Db}] SET RECOVERY FULL;", c);
            await cmd.ExecuteNonQueryAsync();
            _dbs.Add(Db);
            await using var fill = new SqlCommand($"USE [{Db}]; CREATE TABLE dbo.T (Id int IDENTITY PRIMARY KEY, Txt char(500)); INSERT dbo.T (Txt) SELECT TOP (3000) 'system test' FROM sys.all_objects a CROSS JOIN sys.all_objects b;", c);
            await fill.ExecuteNonQueryAsync();
        }
        catch (Exception ex) { _skip = "Lab SQL Server unavailable: " + ex.Message; return; }
        var dll = FindServiceDll();
        if (dll is null || !Directory.Exists(HostShare)) { _skip = "Service build or lab share not found."; return; }

        Directory.CreateDirectory(Path.Combine(HostShare, "sys-" + _run));
        File.SetUnixFileMode(Path.Combine(HostShare, "sys-" + _run), (UnixFileMode)0b111_111_111);
        var psi = new ProcessStartInfo("dotnet", $"\"{dll}\"") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.Environment["SKYNOVA_DATA_DIR"] = Root;
        psi.Environment["SKYNOVA_PIPE_NAME"] = PipeName;
        psi.Environment["DOTNET_ENVIRONMENT"] = "Development";
        _service = Process.Start(psi)!;
        _service.OutputDataReceived += (_, _) => { };
        _service.ErrorDataReceived += (_, _) => { };
        _service.BeginOutputReadLine(); _service.BeginErrorReadLine();
        _client = new PipeClient(PipeName);
        try { await _client.ConnectAsync(TimeSpan.FromSeconds(60)); }
        catch (Exception ex) { _initError = $"Service did not accept IPC connections: {ex.Message} (see {Root}/logs)"; } // fail in the test so cleanup still runs
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null) await _client.DisposeAsync();
        if (_service is { HasExited: false }) { _service.Kill(true); await _service.WaitForExitAsync(); }
        foreach (var db in _dbs)
        {
            try
            {
                await using var c = new SqlConnection(Master);
                await c.OpenAsync();
                await using var cmd = new SqlCommand($"IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END; EXEC msdb.dbo.sp_delete_database_backuphistory @database_name = N'{db}';", c);
                await cmd.ExecuteNonQueryAsync();
            }
            catch { }
        }
        try { Directory.Delete(Path.Combine(HostShare, "sys-" + _run), true); } catch { }
        try { Directory.Delete(Root, true); } catch { }
    }

    private static async Task<T> Until<T>(Func<Task<T>> get, Func<T, bool> done, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var v = await get();
            if (done(v)) return v;
            if (sw.Elapsed > timeout) return v;
            await Task.Delay(500);
        }
    }

    [Fact]
    public async Task Complete_scenario_through_ipc()
    {
        Assert.SkipWhen(_skip is not null, _skip ?? "");
        Assert.Null(_initError);
        var api = _client!.Api;

        var me = await api.WhoAmIAsync();
        Assert.Equal(UserRole.Administrator, me.Role);
        var status = await api.GetServiceStatusAsync();
        Assert.Equal(Root, status.DataDirectory);

        // Dashboard on an empty installation: real zeros, no sample data.
        var empty = await api.GetDashboardAsync();
        Assert.Equal(0, empty.TotalServers);
        Assert.Equal(0, empty.SuccessfulBackups24h);

        // Server: the password is sent once and never returned.
        var server = await api.SaveServerAsync(new ServerEdit
        {
            Server = new SqlServerRegistration
            {
                DisplayName = "Lab", ServerName = SqlHost, Port = SqlPort, AuthMode = SqlAuthMode.SqlServer, Username = "sa", TrustServerCertificate = true,
                StagingMode = StagingMode.DirectUncShare, ServerBackupFolder = $"{ServerShare}/sys-{_run}", CenterAccessFolder = Path.Combine(HostShare, "sys-" + _run),
                IsRestoreTestServer = true,
            },
            Password = SqlPassword,
        });
        var servers = await api.GetServersAsync();
        Assert.Single(servers);
        Assert.DoesNotContain(SqlPassword, System.Text.Json.JsonSerializer.Serialize(servers, IpcJson.Options));
        var conn = await api.TestServerAsync(new ServerEdit { Server = server });
        Assert.True(conn.Success, conn.Diagnosis?.Message);
        var staging = await api.TestServerStagingAsync(server.Id);
        Assert.All(staging.Where(c => c.Severity == Severity.Error), c => Assert.Fail(c.Name + ": " + c.Detail));
        var dbs = await api.RefreshDatabasesAsync(server.Id);
        Assert.Contains(dbs, d => d.Info.Name == Db);
        Assert.DoesNotContain(dbs, d => d.Info.Name == "tempdb");

        // Destination + key + plan.
        var dest = await api.SaveDestinationAsync(new DestinationEdit { Destination = new StorageDestination { Name = "Local", Kind = DestinationKind.Local, RootPath = Path.Combine(Root, "backups") } });
        var test = await api.TestDestinationAsync(new DestinationEdit { Destination = dest });
        Assert.True(test.Success, test.Summary);
        var key = await api.CreateEncryptionKeyAsync("System test key");
        var plan = await api.SavePlanAsync(new BackupPlan
        {
            Name = "System plan", TimeZoneId = "UTC",
            Targets = [new PlanTarget { ServerId = server.Id, IncludedDatabases = [Db], AutoIncludeNewDatabases = false }],
            Schedules = [new ScheduleRule { Kind = ScheduleKind.Daily, TimesOfDay = [new TimeOnly(3, 0)], BackupType = BackupType.Full, CopyOnly = true }],
            Destinations = [new PlanDestination { DestinationId = dest.Id, Role = DestinationRole.Required, IsPrimary = true }],
            Compression = new CompressionSettings { Format = ArchiveFormat.Smart, Level = CompressionLevel.Automatic },
            Encryption = new EncryptionSettings { EncryptArchive = true, KeyId = key.KeyId },
            Retention = new RetentionPolicy { Enabled = true, KeepLastCount = 1, ApprovedUtc = DateTimeOffset.UtcNow, ApprovedBy = "forged" },
        });
        Assert.Null(plan.Retention.ApprovedUtc); // approval cannot be smuggled in through SavePlan
        var checks = await api.TestPlanAsync(plan);
        Assert.DoesNotContain(checks, c => c.Severity == Severity.Error);
        Assert.NotEmpty(await api.PreviewScheduleAsync(plan, 5));

        // Backup Now requires explicit confirmation.
        await Assert.ThrowsAnyAsync<Exception>(() => api.BackupNowAsync(new BackupNowRequest { ServerId = server.Id, DatabaseName = Db }));
        var jobId = await api.BackupNowAsync(new BackupNowRequest { ServerId = server.Id, DatabaseName = Db, PlanId = plan.Id, Confirmed = true });
        var detail = await Until(() => api.GetJobAsync(jobId), d => d!.Job.Status >= JobStatus.Completed, TimeSpan.FromMinutes(3));
        Assert.True(detail!.Job.Status == JobStatus.Completed, $"{detail.Job.Status}: {detail.Job.ErrorMessage}\n{string.Join("\n", detail.Log.Select(l => l.Message))}");
        Assert.True(detail.Job.Encrypted);
        Assert.NotEmpty(detail.Log);

        var catalog = await api.QueryCatalogAsync(new CatalogQuery { DatabaseName = Db });
        var rec = Assert.Single(catalog);
        var verify = await api.VerifyBackupAsync(rec.Id, null);
        Assert.All(verify, v => Assert.True(v.Success, v.Detail));

        var dash = await api.GetDashboardAsync();
        Assert.Equal(1, dash.TotalServers);
        Assert.Equal(1, dash.SuccessfulBackups24h);
        Assert.True(dash.TotalOriginalBytes > 0);
        var comp = await api.GetCompressionSummaryAsync(null);
        Assert.Single(comp.Databases);
        Assert.NotEmpty(await api.GetAvailableCompressionEnginesAsync());

        foreach (var kind in Enum.GetValues<ReportKind>())
        {
            var report = await api.GetReportAsync(new ReportRequest { Kind = kind });
            Assert.False(string.IsNullOrEmpty(report.Title));
            Assert.NotEmpty(report.Columns);
            Assert.All(report.Rows, r => Assert.Equal(report.Columns.Count, r.Count));
        }
        Assert.NotEmpty((await api.GetReportAsync(new ReportRequest { Kind = ReportKind.BackupHistory })).Rows);
        Assert.NotEmpty((await api.GetReportAsync(new ReportRequest { Kind = ReportKind.AuditLog })).Rows);

        var diag = await api.RunDiagnosticsAsync();
        Assert.Contains(diag, d => d.Area == "SQL Server" && d.Passed);
        Assert.Contains(diag, d => d.Name == "Catalog database integrity" && d.Passed);
        var package = await api.ExportDiagnosticPackageAsync(Path.Combine(Root, "support"));
        Assert.True(File.Exists(package));
        using (var zip = System.IO.Compression.ZipFile.OpenRead(package))
            foreach (var e in zip.Entries)
            {
                using var r = new StreamReader(e.Open());
                Assert.DoesNotContain(SqlPassword, await r.ReadToEndAsync());
            }

        var dr = await api.GetDisasterRecoveryStatusAsync();
        Assert.Single(dr.Databases);
        Assert.False(dr.RecoveryKitExported);
        await api.ExportRecoveryKitAsync(Path.Combine(Root, "kit.json"), "correct horse battery staple 42");
        Assert.True((await api.GetDisasterRecoveryStatusAsync()).RecoveryKitExported);

        // Configuration export is encrypted; import keeps everything and disables plans.
        var cfg = Path.Combine(Root, "config.skynova");
        await api.ExportConfigurationAsync(cfg, "another long passphrase 2026");
        Assert.DoesNotContain(SqlPassword, await File.ReadAllTextAsync(cfg));
        await Assert.ThrowsAnyAsync<Exception>(() => api.ImportConfigurationAsync(cfg, "wrong passphrase value"));
        await api.ImportConfigurationAsync(cfg, "another long passphrase 2026");
        Assert.False((await api.GetPlansAsync()).Single().Enabled);

        // Restore to a new name; restoring over the source is refused.
        var target = Db + "_r";
        _dbs.Add(target);
        var analysis = await api.AnalyzeRestoreAsync(new RestoreAnalysisRequest { BackupId = rec.Id, TargetServerId = server.Id });
        Assert.True(analysis.CanRestore, analysis.Error);
        await Assert.ThrowsAnyAsync<Exception>(() => api.StartRestoreAsync(new RestoreRequest
            { Source = new RestoreAnalysisRequest { BackupId = rec.Id }, TargetServerId = server.Id, TargetDatabaseName = Db }));
        await api.StartRestoreAsync(new RestoreRequest { Source = new RestoreAnalysisRequest { BackupId = rec.Id }, TargetServerId = server.Id, TargetDatabaseName = target });
        var ops = await Until(() => api.GetRestoreHistoryAsync(10), o => o.Any(x => x.TargetDatabaseName == target && x.Status >= JobStatus.Completed), TimeSpan.FromMinutes(3));
        var op = ops.Single(x => x.TargetDatabaseName == target);
        Assert.True(op.Status == JobStatus.Completed, op.ErrorMessage);

        var audit = await api.GetAuditAsync(null, null, 1000);
        Assert.Contains(audit, a => a.Action == "BackupNow");
        Assert.Contains(audit, a => a.Action == "RestoreCompleted");
        Assert.Null(await api.VerifyAuditChainAsync());
    }
}
