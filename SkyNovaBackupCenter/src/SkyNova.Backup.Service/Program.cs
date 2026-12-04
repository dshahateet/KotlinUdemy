using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog;
using Serilog.Formatting.Compact;
using SkyNova.Backup.Service.Api;
using SkyNova.Backup.Service.Hosting;
using SkyNova.Compression;
using SkyNova.Compression.Engines;
using SkyNova.Core.Abstractions;
using SkyNova.Data;
using SkyNova.Engine;
using SkyNova.Ipc.Contracts;
using SkyNova.Ipc.Transport;
using SkyNova.Notifications;
using SkyNova.Notifications.Senders;
using SkyNova.Security.DataProtection;
using SkyNova.Security.Encryption;
using SkyNova.Security.Keys;
using SkyNova.Security.Secrets;
using SkyNova.SqlServer;
using SkyNova.Storage;

var paths = new ServicePaths();

// Structured logs: compact JSON, daily files, 30 days. Never log secrets (passwords travel only in the protected secret store).
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("System.Net.Http.HttpClient", Serilog.Events.LogEventLevel.Warning) // request URLs may carry upload-session tokens
    .Enrich.FromLogContext()
    .WriteTo.File(new CompactJsonFormatter(), Path.Combine(paths.LogDirectory, "service-.clef"),
        rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30, fileSizeLimitBytes: 100L * 1024 * 1024, rollOnFileSizeLimit: true, shared: true)
    .CreateLogger();

try
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddWindowsService(o => o.ServiceName = "SkyNova.Backup.Service");
    builder.Services.AddSerilog();
    builder.Services.Configure<HostOptions>(o =>
    {
        o.ShutdownTimeout = TimeSpan.FromSeconds(60); // let running stages persist their state
        o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
    });
    ConfigureServices(builder.Services, paths);

    var host = builder.Build();
    var db = host.Services.GetRequiredService<SqliteDatabase>();
    await db.MigrateAsync();
    await host.Services.GetRequiredService<IAuditLog>().WriteAsync("SYSTEM", "ServiceStarted", Environment.MachineName, $"data={paths.DataDirectory}");

    // IPC: events from the engine and Windows-notification relay go to connected desktop clients.
    var pipe = host.Services.GetRequiredService<PipeServer>();
    host.Services.GetRequiredService<PipeEngineEvents>().Attach(pipe);
    host.Services.GetRequiredService<DesktopNotificationRelay>().MessageReceived += m => pipe.Broadcast(new ServiceEvent { Kind = "toast", Notification = m });
    pipe.Start();

    await host.RunAsync();
    await host.Services.GetRequiredService<IAuditLog>().WriteAsync("SYSTEM", "ServiceStopped", Environment.MachineName, null);
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "SkyNova Backup Service terminated unexpectedly");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

static void ConfigureServices(IServiceCollection s, ServicePaths paths)
{
    s.AddSingleton(paths);
    s.AddSingleton<IClock, SystemClock>();

    // Persistence
    s.AddSingleton(_ => new SqliteDatabase(paths.DatabaseFile));
    s.AddSingleton<IServerRepository, ServerRepository>();
    s.AddSingleton<IPlanRepository, PlanRepository>();
    s.AddSingleton<IDestinationRepository, DestinationRepository>();
    s.AddSingleton<IJobRepository, JobRepository>();
    s.AddSingleton<ICatalogRepository, CatalogRepository>();
    s.AddSingleton<IAuditLog, AuditLog>();
    s.AddSingleton<ISettingsRepository, SettingsRepository>();
    s.AddSingleton<IUserRepository, UserRepository>();
    s.AddSingleton<INotificationChannelRepository, NotificationChannelRepository>();
    s.AddSingleton<IMetricsRepository, MetricsRepository>();

    // Security: DPAPI (LocalMachine) protected secret store; archive keys in the KeyVault inside it.
    s.AddSingleton(_ => DataProtectorFactory.CreateDefault(paths.SecretsDirectory));
    s.AddSingleton<ISecretStore>(sp => new FileSecretStore(paths.SecretsDirectory, sp.GetRequiredService<IDataProtector>()));
    s.AddSingleton(sp => new KeyVault(sp.GetRequiredService<ISecretStore>(), sp.GetRequiredService<IClock>()));
    s.AddSingleton<IArtifactEncryptor>(sp => new AesGcmArtifactEncryptor(sp.GetRequiredService<KeyVault>()));

    // SQL Server
    s.AddSingleton<SqlConnectionFactory>();
    s.AddSingleton<ISqlServerGateway, SqlServerGateway>();

    // Compression (7-Zip from the installed tools folder, then PATH)
    s.AddSingleton(_ => CompressionEngineRegistry.CreateDefault(new SevenZipEngineOptions { ToolsDirectory = Path.Combine(paths.ToolsDirectory, "7zip") }));
    s.AddSingleton<IEnumerable<ICompressionEngine>>(sp => sp.GetRequiredService<CompressionEngineRegistry>().All);
    s.AddSingleton<ICompressionSampler, SamplerAdapter>();

    // Storage + notifications
    s.AddSkyNovaStorage();
    s.AddSkyNovaNotifications();

    // Engine
    s.AddSingleton<PipeEngineEvents>();
    s.AddSingleton<IEngineEvents>(sp => sp.GetRequiredService<PipeEngineEvents>());
    s.AddSingleton<ProgressTracker>();
    s.AddSingleton<DatabaseLockManager>();
    s.AddSingleton<EngineLimits>();
    s.AddSingleton<EngineContext>();
    s.AddSingleton<TargetResolver>();
    s.AddSingleton<NotificationService>();
    s.AddSingleton<TransferService>();
    s.AddSingleton<CatalogService>();
    s.AddSingleton<RetentionService>();
    s.AddSingleton<BackupPipeline>();
    s.AddSingleton<OverwriteApprovals>();
    s.AddSingleton<RestoreService>();
    s.AddSingleton<BenchmarkService>();
    AddHosted<JobExecutor>(s);
    AddHosted<TransferRetryWorker>(s);
    AddHosted<Scheduler>(s);
    AddHosted<HealthMonitor>(s);
    AddHosted<StagingJanitor>(s);
    AddHosted<RestoreTestService>(s);
    AddHosted<CatalogDatabaseBackupWorker>(s);

    // API surface
    s.AddSingleton<ProtectionEvaluator>();
    s.AddSingleton<DashboardBuilder>();
    s.AddSingleton<ReportBuilder>();
    s.AddSingleton<KeyVaultFacade>();
    s.AddSingleton<DiagnosticsRunner>();
    s.AddSingleton<ServiceIntegrations>();
    s.AddSingleton<BackupCenterApi>();
    s.AddSingleton<IBackupCenterApi>(sp => sp.GetRequiredService<BackupCenterApi>());
    s.AddSingleton<ApiDispatcher>();
    s.AddSingleton<ICallerAuthorizer, CallerAuthorizer>();
    // SKYNOVA_PIPE_NAME exists for side-by-side test instances; production uses the fixed, ACL-protected name.
    s.AddSingleton(sp => new PipeServer(sp.GetRequiredService<ApiDispatcher>(), sp.GetRequiredService<ICallerAuthorizer>(), sp.GetRequiredService<ILogger<PipeServer>>())
    {
        PipeName = Environment.GetEnvironmentVariable("SKYNOVA_PIPE_NAME") is { Length: > 0 } n ? n : IpcConstants.PipeName,
    });
}

static void AddHosted<T>(IServiceCollection s) where T : class, IHostedService
{
    s.TryAddSingleton<T>();
    s.AddHostedService(sp => sp.GetRequiredService<T>());
}
