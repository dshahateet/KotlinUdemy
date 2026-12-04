using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkyNova.Compression;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Data;
using SkyNova.Security.DataProtection;
using SkyNova.Security.Encryption;
using SkyNova.Security.Keys;
using SkyNova.Security.Secrets;
using SkyNova.SqlServer;
using SkyNova.Storage;
using SkyNova.Storage.FileSystem;

namespace SkyNova.Engine.Tests;

public sealed class RecordingDispatcher : INotificationDispatcher
{
    public ConcurrentQueue<NotificationMessage> Messages { get; } = new();
    public Task PublishAsync(NotificationMessage message, IReadOnlyCollection<Guid>? channelIds, CancellationToken ct) { Messages.Enqueue(message); return Task.CompletedTask; }
}

public sealed class HookEvents : IEngineEvents
{
    public Action<JobProgress>? OnProgress;
    public Action<BackupJob>? OnJob;
    public void JobProgress(JobProgress progress) => OnProgress?.Invoke(progress);
    public void JobChanged(BackupJob job) => OnJob?.Invoke(job);
    public void Notification(NotificationMessage message) { }
    public void RestoreChanged(RestoreOperation operation) { }
}

public sealed class SamplerAdapter : ICompressionSampler
{
    public Task<double> EstimateSavingsPercentAsync(string file, CancellationToken ct) => CompressionSampler.EstimateSavingsPercentAsync(file, ct: ct);
}

/// <summary>
/// Real engine wired exactly like the service (SQLite catalog, file secret store, KeyVault + AES-GCM, real SQL Server
/// gateway, real compression engines, real local storage provider). Uses the lab SQL Server container; all databases
/// and files it creates are removed on dispose. Tests skip when the server is unreachable.
/// </summary>
public sealed class EngineHarness : IAsyncDisposable
{
    public static string SqlHost => Environment.GetEnvironmentVariable("SKYNOVA_IT_SQL_HOST") ?? "localhost";
    public static int SqlPort => int.Parse(Environment.GetEnvironmentVariable("SKYNOVA_IT_SQL_PORT") ?? "14333");
    public static string SqlPassword => Environment.GetEnvironmentVariable("SKYNOVA_IT_SQL_PASSWORD") ?? "SkyN0va!Test#2026";
    public static string ServerShare => Environment.GetEnvironmentVariable("SKYNOVA_IT_SERVER_SHARE") ?? "/share";
    public static string HostShare => Environment.GetEnvironmentVariable("SKYNOVA_IT_HOST_SHARE") ?? "/srv/skynova-share";

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "skynova-e2e-" + Guid.NewGuid().ToString("N")[..8]);
    public string RunId { get; } = Guid.NewGuid().ToString("N")[..8];
    public SqliteDatabase Db { get; }
    public EngineContext Ctx { get; }
    public HookEvents Events { get; } = new();
    public RecordingDispatcher Dispatcher { get; } = new();
    public KeyVault Vault { get; }
    public SqlServerRegistration Server { get; }
    public StorageDestination Destination { get; }
    public NotificationService Notify { get; }
    public TransferService Transfers { get; }
    public CatalogService Catalog { get; }
    public RetentionService Retention { get; }
    public BackupPipeline Pipeline { get; }
    public RestoreService Restore { get; }
    private readonly List<string> _databases = new();
    private readonly string _shareFolderHost;

    private EngineHarness()
    {
        Directory.CreateDirectory(Root);
        Db = new SqliteDatabase(Path.Combine(Root, "skynova.db"));
        var secrets = new FileSecretStore(Path.Combine(Root, "secrets"), new AesKeyFileDataProtector(Path.Combine(Root, "secrets", "protector.key")));
        Vault = new KeyVault(secrets);
        var clock = new SystemClock();
        var settings = new SettingsRepository(Db);
        Ctx = new EngineContext(new ServerRepository(Db), new PlanRepository(Db), new DestinationRepository(Db), new JobRepository(Db),
            new CatalogRepository(Db), settings, new MetricsRepository(Db), new AuditLog(Db),
            new SqlServerGateway(new SqlConnectionFactory(secrets), NullLogger<SqlServerGateway>.Instance),
            new StorageProviderFactory([new LocalStorageProvider()]), CompressionEngineRegistry.CreateDefault().All,
            new AesGcmArtifactEncryptor(Vault), new SamplerAdapter(), secrets, Dispatcher, Events,
            new ProgressTracker(Events, clock), new DatabaseLockManager(), new EngineLimits(), clock, NullLoggerFactory.Instance);
        Notify = new NotificationService(Ctx);
        Transfers = new TransferService(Ctx, Notify);
        Catalog = new CatalogService(Ctx);
        Retention = new RetentionService(Ctx);
        Pipeline = new BackupPipeline(Ctx, Transfers, Catalog, Retention, Notify);
        Restore = new RestoreService(Ctx, new OverwriteApprovals(clock));

        _shareFolderHost = Path.Combine(HostShare, "e2e-" + RunId);
        Server = new SqlServerRegistration
        {
            DisplayName = "E2E lab", ServerName = SqlHost, Port = SqlPort, AuthMode = SqlAuthMode.SqlServer, Username = "sa",
            PasswordSecretRef = "server:e2e:password", Encrypt = SqlEncryptMode.Mandatory, TrustServerCertificate = true,
            StagingMode = StagingMode.DirectUncShare, ServerBackupFolder = ServerShare + "/e2e-" + RunId, CenterAccessFolder = _shareFolderHost,
            IsRestoreTestServer = true,
        };
        Destination = new StorageDestination { Name = "E2E local", Kind = DestinationKind.Local, RootPath = Path.Combine(Root, "dest") };
        secrets.SetAsync(Server.PasswordSecretRef, SqlPassword).GetAwaiter().GetResult();
    }

    public static async Task<EngineHarness?> TryCreateAsync()
    {
        try
        {
            await using var c = new SqlConnection(MasterConnectionString);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await c.OpenAsync(cts.Token);
        }
        catch { return null; }
        if (!Directory.Exists(HostShare)) return null;
        var h = new EngineHarness();
        await h.Db.MigrateAsync();
        Directory.CreateDirectory(h._shareFolderHost);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(h._shareFolderHost, (UnixFileMode)0b111_111_111); // the container's mssql user must write here
        await h.Ctx.Servers.UpsertAsync(h.Server);
        await h.Ctx.Destinations.UpsertAsync(h.Destination);
        var engine = new EngineSettings { StagingFolder = Path.Combine(h.Root, "staging"), StagingMinimumFreeBytes = 0 };
        await h.Ctx.Settings.SetAsync(EngineSettings.Key, engine);
        return h;
    }

    public static string MasterConnectionString =>
        $"Server=tcp:{SqlHost},{SqlPort};User ID=sa;Password={SqlPassword};Encrypt=True;TrustServerCertificate=True;Database=master;Connect Timeout=5";

    public async Task<string> CreateDatabaseAsync(string suffix, int rows = 4000)
    {
        var name = $"SkyNovaE2E_{RunId}_{suffix}";
        _databases.Add(name);
        await ExecAsync("master", $"CREATE DATABASE [{name}]; ALTER DATABASE [{name}] SET RECOVERY FULL;");
        await ExecAsync(name, $"""
            CREATE TABLE dbo.T (Id int IDENTITY PRIMARY KEY, Txt char(800) NOT NULL);
            INSERT dbo.T (Txt) SELECT TOP ({rows}) REPLICATE('SkyNova ', 100) FROM sys.all_objects a CROSS JOIN sys.all_objects b;
            """);
        return name;
    }

    public void Track(string database) => _databases.Add(database);

    public static async Task ExecAsync(string database, string sql)
    {
        await using var c = new SqlConnection(MasterConnectionString.Replace("Database=master", $"Database={database}"));
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 300 };
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<T> ScalarAsync<T>(string database, string sql)
    {
        await using var c = new SqlConnection(MasterConnectionString.Replace("Database=master", $"Database={database}"));
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c);
        return (T)Convert.ChangeType((await cmd.ExecuteScalarAsync())!, typeof(T));
    }

    public async Task<BackupPlan> SavePlanAsync(string db, Action<BackupPlan>? configure = null)
    {
        var plan = new BackupPlan
        {
            Name = "E2E " + db,
            Targets = [new PlanTarget { ServerId = Server.Id, IncludedDatabases = [db], AutoIncludeNewDatabases = false }],
            Schedules = [new ScheduleRule { BackupType = BackupType.Full, CopyOnly = true }],
            Destinations = [new PlanDestination { DestinationId = Destination.Id, Role = DestinationRole.Required, IsPrimary = true }],
            Compression = new CompressionSettings { Format = ArchiveFormat.Zstd, Level = CompressionLevel.Balanced },
            TimeZoneId = "UTC",
        };
        configure?.Invoke(plan);
        await Ctx.Plans.UpsertAsync(plan);
        return plan;
    }

    public async Task<BackupJob> NewJobAsync(BackupPlan plan, string db, BackupType type, bool copyOnly, bool confirmed = true)
    {
        var job = new BackupJob
        {
            PlanId = plan.Id, PlanName = plan.Name, ServerId = Server.Id, DatabaseName = db, BackupType = type, CopyOnly = copyOnly,
            IsManual = true, OperatorConfirmed = confirmed,
        };
        Assert.True(await Ctx.Jobs.TryInsertAsync(job));
        return job;
    }

    /// <summary>Runs a job through the pipeline the same way JobExecutor does (persisting status at the end).</summary>
    public async Task<BackupJob> RunAsync(BackupJob job, CancellationToken ct = default)
    {
        job.Status = JobStatus.Running; job.StartedUtc ??= DateTimeOffset.UtcNow; job.Attempt++;
        await Ctx.SaveJobAsync(job);
        try
        {
            var outcome = await Pipeline.RunAsync(job, ct);
            job.Status = outcome.Status; job.ErrorMessage = outcome.Message;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            job.Status = JobStatus.Queued; // simulated crash/shutdown: resumable
            await Ctx.SaveJobAsync(job);
            return job;
        }
        catch (Exception ex)
        {
            job.Status = JobStatus.Failed; job.ErrorMessage = ex.Message; job.ErrorCategory = ErrorClassifier.Classify(ex).Category;
        }
        finally { Ctx.Progress.End(job.Id); }
        job.FinishedUtc = DateTimeOffset.UtcNow;
        await Ctx.SaveJobAsync(job);
        return (await Ctx.Jobs.GetAsync(job.Id))!;
    }

    public static Task<int> CountMsdbBackupsAsync(string db, char type) =>
        ScalarAsync<int>("master", $"SELECT COUNT(*) FROM msdb.dbo.backupset WHERE database_name = N'{db}' AND type = '{type}'");

    public async ValueTask DisposeAsync()
    {
        foreach (var db in _databases.Distinct())
        {
            try
            {
                await ExecAsync("master", $"""
                    IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END
                    EXEC msdb.dbo.sp_delete_database_backuphistory @database_name = N'{db}';
                    """);
            }
            catch { /* best effort cleanup of lab databases created by this test only */ }
        }
        SqliteConnectionPoolClear();
        try { Directory.Delete(_shareFolderHost, true); } catch { }
        try { Directory.Delete(Root, true); } catch { }
    }

    private static void SqliteConnectionPoolClear() => Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
}
