using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Ipc.Contracts;

/// <summary>Minimum role required to call a method. Enforced by the pipe server with the caller's Windows identity.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequiresRoleAttribute(UserRole role) : Attribute
{
    public UserRole Role { get; } = role;
}

/// <summary>
/// The complete API exposed by SkyNova.Backup.Service to the desktop application over a local named pipe.
/// Every method is async; every argument and result is JSON-serializable.
/// </summary>
public interface IBackupCenterApi
{
    // ---- identity / service ----
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<CallerInfo> WhoAmIAsync();
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<ServiceStatusInfo> GetServiceStatusAsync();
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<DashboardData> GetDashboardAsync();

    // ---- servers ----
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<ServerRow>> GetServersAsync();
    [RequiresRole(UserRole.Administrator)] Task<SqlServerRegistration> SaveServerAsync(ServerEdit edit);
    [RequiresRole(UserRole.Administrator)] Task DeleteServerAsync(Guid serverId);
    [RequiresRole(UserRole.BackupOperator)] Task<ConnectionTestResult> TestServerAsync(ServerEdit edit);
    [RequiresRole(UserRole.BackupOperator)] Task<List<DatabaseRow>> RefreshDatabasesAsync(Guid serverId);
    [RequiresRole(UserRole.Administrator)] Task<List<PlanCheck>> TestServerStagingAsync(Guid serverId);

    // ---- databases ----
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<DatabaseRow>> GetDatabasesAsync(Guid? serverId);
    [RequiresRole(UserRole.BackupOperator)] Task SaveDatabaseSettingsAsync(DatabaseSettings settings);
    [RequiresRole(UserRole.BackupOperator)] Task<Guid> BackupNowAsync(BackupNowRequest request);

    // ---- plans ----
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<BackupPlan>> GetPlansAsync();
    [RequiresRole(UserRole.BackupOperator)] Task<BackupPlan> SavePlanAsync(BackupPlan plan);
    [RequiresRole(UserRole.Administrator)] Task DeletePlanAsync(Guid planId);
    [RequiresRole(UserRole.BackupOperator)] Task<BackupPlan> ClonePlanAsync(Guid planId, string newName);
    [RequiresRole(UserRole.BackupOperator)] Task<List<Guid>> RunPlanNowAsync(Guid planId, BackupType? backupType);
    [RequiresRole(UserRole.BackupOperator)] Task SetPlanStateAsync(Guid planId, bool enabled, bool paused);
    [RequiresRole(UserRole.BackupOperator)] Task SkipNextRunAsync(Guid planId);
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<ScheduleOccurrence>> GetCalendarAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, Guid? planId);
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<ScheduleOccurrence>> PreviewScheduleAsync(BackupPlan plan, int count);
    [RequiresRole(UserRole.BackupOperator)] Task<List<PlanCheck>> TestPlanAsync(BackupPlan plan);
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<RetentionPreviewRow>> PreviewRetentionAsync(BackupPlan plan);
    [RequiresRole(UserRole.Administrator)] Task ApproveRetentionAsync(Guid planId);

    // ---- storage ----
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<StorageDestination>> GetDestinationsAsync();
    [RequiresRole(UserRole.Administrator)] Task<StorageDestination> SaveDestinationAsync(DestinationEdit edit);
    [RequiresRole(UserRole.Administrator)] Task DeleteDestinationAsync(Guid destinationId);
    [RequiresRole(UserRole.BackupOperator)] Task<ProviderCheckResult> TestDestinationAsync(DestinationEdit edit);
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<StorageSpaceInfo> GetDestinationSpaceAsync(Guid destinationId);
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<UsbVolume>> GetUsbVolumesAsync();
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<CloudAccount>> GetCloudAccountsAsync();
    [RequiresRole(UserRole.Administrator)] Task<CloudAccount> SaveCloudAccountAsync(CloudAccountEdit edit);
    [RequiresRole(UserRole.Administrator)] Task DeleteCloudAccountAsync(Guid accountId);
    [RequiresRole(UserRole.Administrator)] Task<List<CloudFolder>> BrowseCloudFoldersAsync(Guid accountId, string? parentId);

    // ---- jobs / activity ----
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<JobProgress>> GetActiveJobsAsync();
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<BackupJob>> GetJobHistoryAsync(JobQuery query);
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<JobDetail?> GetJobAsync(Guid jobId);
    [RequiresRole(UserRole.BackupOperator)] Task CancelJobAsync(Guid jobId);
    [RequiresRole(UserRole.BackupOperator)] Task RetryJobAsync(Guid jobId);

    // ---- catalog ----
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<BackupRecord>> QueryCatalogAsync(CatalogQuery query);
    [RequiresRole(UserRole.BackupOperator)] Task SetBackupLockAsync(Guid backupId, bool locked);
    [RequiresRole(UserRole.BackupOperator)] Task<List<PlanCheck>> VerifyBackupAsync(Guid backupId, Guid? destinationId);
    [RequiresRole(UserRole.Administrator)] Task<CatalogRebuildReport> RebuildCatalogAsync(List<Guid> destinationIds);

    // ---- restore ----
    [RequiresRole(UserRole.RestoreOperator)] Task<RestoreAnalysis> AnalyzeRestoreAsync(RestoreAnalysisRequest request);
    /// <summary>Returns a one-time token (valid 10 minutes) needed to overwrite an existing database. Administrator only, audited.</summary>
    [RequiresRole(UserRole.Administrator)] Task<string> RequestOverwriteApprovalAsync(Guid targetServerId, string databaseName, string reason);
    [RequiresRole(UserRole.RestoreOperator)] Task<Guid> StartRestoreAsync(RestoreRequest request);
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<RestoreOperation>> GetRestoreHistoryAsync(int take);
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<RestoreTestConfig> GetRestoreTestConfigAsync();
    [RequiresRole(UserRole.Administrator)] Task SaveRestoreTestConfigAsync(RestoreTestConfig config);
    [RequiresRole(UserRole.RestoreOperator)] Task<Guid> RunRestoreTestNowAsync(Guid backupId);

    // ---- compression ----
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<CompressionSummary> GetCompressionSummaryAsync(Guid? serverId);
    [RequiresRole(UserRole.BackupOperator)] Task<Guid> RunBenchmarkAsync(BenchmarkRequest request);
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<BenchmarkResult>> GetBenchmarkResultsAsync(Guid? backupId);
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<string>> GetAvailableCompressionEnginesAsync();

    // ---- notifications ----
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<NotificationChannel>> GetNotificationChannelsAsync();
    [RequiresRole(UserRole.Administrator)] Task<NotificationChannel> SaveNotificationChannelAsync(NotificationChannel channel, string? secret);
    [RequiresRole(UserRole.Administrator)] Task DeleteNotificationChannelAsync(Guid channelId);
    [RequiresRole(UserRole.Administrator)] Task<PlanCheck> TestNotificationChannelAsync(Guid channelId);
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<List<NotificationMessage>> GetRecentNotificationsAsync(int take);

    // ---- diagnostics / reports / DR ----
    [RequiresRole(UserRole.BackupOperator)] Task<List<DiagnosticCheck>> RunDiagnosticsAsync();
    [RequiresRole(UserRole.Administrator)] Task<string> ExportDiagnosticPackageAsync(string targetFolder);
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<ReportDataset> GetReportAsync(ReportRequest request);
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<DrStatus> GetDisasterRecoveryStatusAsync();

    // ---- security ----
    [RequiresRole(UserRole.Administrator)] Task<List<AppUser>> GetUsersAsync();
    [RequiresRole(UserRole.Administrator)] Task SaveUserAsync(AppUser user);
    [RequiresRole(UserRole.Administrator)] Task DeleteUserAsync(string accountName);
    [RequiresRole(UserRole.Administrator)] Task<List<AuditEntry>> GetAuditAsync(DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int take);
    [RequiresRole(UserRole.Administrator)] Task<long?> VerifyAuditChainAsync();
    [RequiresRole(UserRole.Administrator)] Task<List<EncryptionKeyInfo>> GetEncryptionKeysAsync();
    [RequiresRole(UserRole.Administrator)] Task<EncryptionKeyInfo> CreateEncryptionKeyAsync(string name);
    /// <summary>Writes a recovery kit (keys wrapped with a passphrase-derived key) to <paramref name="filePath"/>.</summary>
    [RequiresRole(UserRole.Administrator)] Task ExportRecoveryKitAsync(string filePath, string passphrase);
    [RequiresRole(UserRole.Administrator)] Task<int> ImportRecoveryKitAsync(string filePath, string passphrase);

    // ---- settings / configuration DR ----
    [RequiresRole(UserRole.ReadOnlyViewer)] Task<EngineSettings> GetEngineSettingsAsync();
    [RequiresRole(UserRole.Administrator)] Task SaveEngineSettingsAsync(EngineSettings settings);
    [RequiresRole(UserRole.Administrator)] Task ExportConfigurationAsync(string filePath, string passphrase);
    [RequiresRole(UserRole.Administrator)] Task ImportConfigurationAsync(string filePath, string passphrase);
}

/// <summary>Event stream pushed by the service.</summary>
public interface IServiceEventSink
{
    event Action<ServiceEvent>? EventReceived;
}
