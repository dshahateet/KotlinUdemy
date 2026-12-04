using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Ipc.Contracts;

/// <summary>Server registration plus a plaintext password that only travels over the local, ACL-protected pipe and is stored via DPAPI.</summary>
public sealed class ServerEdit
{
    public SqlServerRegistration Server { get; set; } = new();
    /// <summary>Null = keep the stored password. Empty string = clear it.</summary>
    public string? Password { get; set; }
    public string? SharePassword { get; set; }
}

public sealed class ServerRow
{
    public SqlServerRegistration Server { get; set; } = new();
    public ServerSnapshot? Snapshot { get; set; }
    public int SelectedDatabases { get; set; }
}

public enum ProtectionStatus { Protected = 0, AtRisk = 1, Unprotected = 2, Excluded = 3, Failing = 4 }

public sealed class DatabaseRow
{
    public DatabaseInfo Info { get; set; } = new();
    public DatabaseSettings Settings { get; set; } = new();
    public string ServerDisplayName { get; set; } = "";
    public DateTimeOffset? LastVerifiedBackupUtc { get; set; }
    public DateTimeOffset? LastSkyNovaBackupUtc { get; set; }
    public DateTimeOffset? NextScheduledUtc { get; set; }
    public List<string> PlanNames { get; set; } = new();
    public ProtectionStatus Protection { get; set; }
    public string? ProtectionDetail { get; set; }
}

public sealed class BackupNowRequest
{
    public Guid ServerId { get; set; }
    public string DatabaseName { get; set; } = "";
    public BackupType BackupType { get; set; } = BackupType.Full;
    public bool CopyOnly { get; set; } = true;
    /// <summary>Plan supplying compression/destination settings. Null = the database's assigned plan or defaults.</summary>
    public Guid? PlanId { get; set; }
    /// <summary>Required for production servers: the operator must explicitly confirm the first real backup.</summary>
    public bool Confirmed { get; set; }
}

public sealed class DestinationEdit
{
    public StorageDestination Destination { get; set; } = new();
    public string? Password { get; set; }
}

public sealed class CloudAccountEdit
{
    public CloudAccount Account { get; set; } = new();
    public string? RefreshToken { get; set; }
    public string? ClientSecret { get; set; }
}

public sealed class UsbVolume
{
    public string VolumeId { get; set; } = "";
    public string? DriveLetter { get; set; }
    public string? Label { get; set; }
    public string? FileSystem { get; set; }
    public long TotalBytes { get; set; }
    public long FreeBytes { get; set; }
    public bool IsRemovable { get; set; }
}

public sealed class CloudFolder
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}

public sealed class JobDetail
{
    public BackupJob Job { get; set; } = new();
    public List<JobTransfer> Transfers { get; set; } = new();
    public List<JobLogEntry> Log { get; set; } = new();
    public string ServerDisplayName { get; set; } = "";
}

public sealed class ScheduleOccurrence
{
    public DateTimeOffset WhenUtc { get; set; }
    public Guid PlanId { get; set; }
    public string PlanName { get; set; } = "";
    public Guid RuleId { get; set; }
    public BackupType BackupType { get; set; }
    public bool CopyOnly { get; set; }
    public int DatabaseCount { get; set; }
}

public sealed class RetentionPreviewRow
{
    public Guid BackupId { get; set; }
    public string DatabaseName { get; set; } = "";
    public string ServerName { get; set; } = "";
    public string FileName { get; set; } = "";
    public DateTimeOffset EndUtc { get; set; }
    public BackupType BackupType { get; set; }
    public string DestinationName { get; set; } = "";
    public bool Keep { get; set; }
    public List<string> Reasons { get; set; } = new();
    public long SizeBytes { get; set; }
}

public sealed class PlanCheck
{
    public string Name { get; set; } = "";
    public bool Success { get; set; }
    public Severity Severity { get; set; }
    public string Detail { get; set; } = "";
}

public sealed class RestoreAnalysisRequest
{
    public Guid? BackupId { get; set; }
    public Guid? ServerId { get; set; }
    public string? DatabaseName { get; set; }
    public DateTimeOffset? PointInTimeUtc { get; set; }
    public Guid? TargetServerId { get; set; }
    /// <summary>Preferred source destination (local/network/usb/cloud). Null = fastest available.</summary>
    public Guid? PreferredDestinationId { get; set; }
}

public sealed class RestoreAnalysis
{
    public bool CanRestore { get; set; }
    public string? Error { get; set; }
    public List<BackupRecord> Sequence { get; set; } = new();
    public DateTimeOffset? RecoverableToUtc { get; set; }
    public long RequiredStagingBytes { get; set; }
    public long AvailableStagingBytes { get; set; }
    public long RequiredDataBytes { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<BackupFileEntry> Files { get; set; } = new();
    public string? DefaultDataFolder { get; set; }
    public string? DefaultLogFolder { get; set; }
}

public sealed class RestoreRequest
{
    public RestoreAnalysisRequest Source { get; set; } = new();
    public Guid TargetServerId { get; set; }
    public string TargetDatabaseName { get; set; } = "";
    public string? DataFolder { get; set; }
    public string? LogFolder { get; set; }
    public bool LeaveRestoring { get; set; }
    /// <summary>Overwriting an existing database needs the target name typed again AND an approval token from <see cref="IBackupCenterApi.RequestOverwriteApprovalAsync"/>.</summary>
    public bool OverwriteExisting { get; set; }
    public string? OverwriteConfirmationName { get; set; }
    public string? OverwriteApprovalToken { get; set; }
}

public sealed class RestoreTestConfig
{
    public bool Enabled { get; set; }
    public Guid? TestServerId { get; set; }
    public ScheduleRule Schedule { get; set; } = new() { Kind = ScheduleKind.Weekly, DaysOfWeek = { DayOfWeek.Saturday }, TimesOfDay = { new TimeOnly(2, 0) } };
    /// <summary>Databases to test (empty = rotate through all protected databases).</summary>
    public List<string> Databases { get; set; } = new();
    public bool DropAfterTest { get; set; } = true;
    public bool RunCheckDb { get; set; } = true;
}

public sealed class CompressionStatRow
{
    public Guid ServerId { get; set; }
    public string ServerName { get; set; } = "";
    public string DatabaseName { get; set; } = "";
    public long OriginalDatabaseBytes { get; set; }
    public long NativeBackupBytes { get; set; }
    public long FinalBytes { get; set; }
    public long SavedBytes => Math.Max(0, OriginalDatabaseBytes - FinalBytes);
    public double TotalRatioPercent => OriginalDatabaseBytes <= 0 ? 0 : 100.0 * SavedBytes / OriginalDatabaseBytes;
    public double NativeRatioPercent => OriginalDatabaseBytes <= 0 ? 0 : 100.0 * (1 - (double)NativeBackupBytes / OriginalDatabaseBytes);
    public double AdditionalRatioPercent => NativeBackupBytes <= 0 ? 0 : 100.0 * (1 - (double)FinalBytes / NativeBackupBytes);
    public ArchiveFormat Format { get; set; }
    public CompressionLevel? Level { get; set; }
    public double? DurationSeconds { get; set; }
    public double? BytesPerSecond { get; set; }
    public double? CpuPercent { get; set; }
    public long? PeakMemoryBytes { get; set; }
    public DateTimeOffset? LastBackupUtc { get; set; }
    public string LastResult { get; set; } = "";
    public int BackupCount { get; set; }
    public long TotalSavedAllBackups { get; set; }
}

public sealed class CompressionSummary
{
    public long TotalOriginalBytes { get; set; }
    public long TotalNativeBytes { get; set; }
    public long TotalFinalBytes { get; set; }
    public long TotalSavedBytes => Math.Max(0, TotalOriginalBytes - TotalFinalBytes);
    public double ReductionPercent => TotalOriginalBytes <= 0 ? 0 : 100.0 * TotalSavedBytes / TotalOriginalBytes;
    public List<CompressionStatRow> Databases { get; set; } = new();
    public List<NamedValue> SavedByServer { get; set; } = new();
}

public sealed class BenchmarkRequest
{
    public Guid BackupId { get; set; }
    public List<BenchmarkCandidate> Candidates { get; set; } = new();
}

public sealed record BenchmarkCandidate(ArchiveFormat Format, CompressionLevel Level);

public sealed class BenchmarkResult
{
    public Guid BenchmarkId { get; set; }
    public Guid BackupId { get; set; }
    public string DatabaseName { get; set; } = "";
    public long InputBytes { get; set; }
    public ArchiveFormat Format { get; set; }
    public CompressionLevel Level { get; set; }
    public long OutputBytes { get; set; }
    public double Seconds { get; set; }
    public double? CpuPercent { get; set; }
    public long? PeakMemoryBytes { get; set; }
    public bool Verified { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CompletedUtc { get; set; }
    public double SavingsPercent => InputBytes <= 0 ? 0 : 100.0 * (1 - (double)OutputBytes / InputBytes);
    public double MBps => Seconds <= 0 ? 0 : InputBytes / 1048576.0 / Seconds;
}

public sealed record NamedValue(string Name, double Value);
public sealed record TimePoint(DateTimeOffset Time, double Value);
public sealed record TimeSeries(string Name, List<TimePoint> Points);

public sealed class DashboardData
{
    public int TotalServers { get; set; }
    public int OnlineServers { get; set; }
    public int OfflineServers { get; set; }
    public int TotalDatabases { get; set; }
    public int ProtectedDatabases { get; set; }
    public int UnprotectedDatabases { get; set; }
    public int SuccessfulBackups24h { get; set; }
    public int FailedBackups24h { get; set; }
    public int PartialBackups24h { get; set; }
    public int RunningJobs { get; set; }
    public int PendingJobs { get; set; }
    public DateTimeOffset? LastSuccessfulBackupUtc { get; set; }
    public DateTimeOffset? NextScheduledBackupUtc { get; set; }
    public long TotalOriginalBytes { get; set; }
    public long TotalCompressedBytes { get; set; }
    public long TotalSavedBytes { get; set; }
    public double AverageCompressionPercent { get; set; }
    public long TotalStorageUsedBytes { get; set; }
    public long TotalStorageAvailableBytes { get; set; }
    public double HealthScore { get; set; }
    public double RestoreReadinessPercent { get; set; }
    public List<DatabaseRow> DatabasesAtRisk { get; set; } = new();
    public string ServiceStatus { get; set; } = "";
    public double SuccessRatePercent30d { get; set; }
    public List<TimeSeries> ActivityTimeline { get; set; } = new();      // successes / failures per day
    public List<TimeSeries> StorageGrowth { get; set; } = new();
    public List<TimeSeries> BackupSizeTrend { get; set; } = new();
    public List<TimeSeries> CompressionSavings { get; set; } = new();
    public List<TimeSeries> DurationTrend { get; set; } = new();
    public List<NamedValue> StorageDistribution { get; set; } = new();
    public List<NamedValue> ServerHealth { get; set; } = new();
    public List<NamedValue> Coverage { get; set; } = new();
    public List<NamedValue> CompressionPerformance { get; set; } = new(); // MB/s by algorithm
}

public sealed class DiagnosticCheck
{
    public string Area { get; set; } = "";
    public string Name { get; set; } = "";
    public string Target { get; set; } = "";
    public Severity Severity { get; set; }
    public bool Passed { get; set; }
    public string Message { get; set; } = "";
    public List<string> Suggestions { get; set; } = new();
    public double DurationMs { get; set; }
}

public sealed class EncryptionKeyInfo
{
    public string KeyId { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedUtc { get; set; }
    public bool RecoveryKitExported { get; set; }
    public string Fingerprint { get; set; } = "";
}

public sealed class ServiceStatusInfo
{
    public string Version { get; set; } = "";
    public DateTimeOffset StartedUtc { get; set; }
    public string MachineName { get; set; } = "";
    public string ServiceAccount { get; set; } = "";
    public int QueuedJobs { get; set; }
    public int RunningJobs { get; set; }
    public int PendingTransfers { get; set; }
    public bool SchedulerHealthy { get; set; }
    public DateTimeOffset? SchedulerLastTickUtc { get; set; }
    public string DataDirectory { get; set; } = "";
    public string StagingFolder { get; set; } = "";
    public long StagingFreeBytes { get; set; }
    public string LogDirectory { get; set; } = "";
}

public sealed class CallerInfo
{
    public string AccountName { get; set; } = "";
    public UserRole Role { get; set; }
    public bool IsLocalAdministrator { get; set; }
}

public sealed class ReportRequest
{
    public ReportKind Kind { get; set; }
    public DateTimeOffset? FromUtc { get; set; }
    public DateTimeOffset? ToUtc { get; set; }
    public Guid? ServerId { get; set; }
    public string? DatabaseName { get; set; }
}

public enum ReportKind
{
    BackupHistory, FailedBackups, DatabaseProtection, ServerAvailability, StorageUsage, CompressionSavings,
    CompressionPerformance, RestoreHistory, RestoreTesting, BackupCompliance, DisasterRecovery, AuditLog,
}

public sealed class ReportDataset
{
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public DateTimeOffset GeneratedUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<ReportColumn> Columns { get; set; } = new();
    public List<List<string?>> Rows { get; set; } = new();
    public List<NamedValue> Totals { get; set; } = new();
}

public sealed record ReportColumn(string Header, string Kind = "text", double Width = 0); // kind: text|number|bytes|date|percent|status

public sealed class CatalogRebuildReport
{
    public int ManifestsFound { get; set; }
    public int Added { get; set; }
    public int AlreadyKnown { get; set; }
    public int LocationsAdded { get; set; }
    public List<string> Errors { get; set; } = new();
}

public sealed class DrStatus
{
    public List<DrDatabaseStatus> Databases { get; set; } = new();
    public bool ConfigurationBackedUp { get; set; }
    public DateTimeOffset? LastConfigurationBackupUtc { get; set; }
    public bool RecoveryKitExported { get; set; }
    public int CopiesRule321110Score { get; set; } // 0..5 how many of the 3-2-1-1-0 conditions hold
    public List<string> Rule32110Details { get; set; } = new();
}

public sealed class DrDatabaseStatus
{
    public Guid ServerId { get; set; }
    public string ServerName { get; set; } = "";
    public string DatabaseName { get; set; } = "";
    public DateTimeOffset? LastRecoverablePointUtc { get; set; }
    public TimeSpan RpoTarget { get; set; }
    public TimeSpan? CurrentRpo { get; set; }
    public bool RpoMet { get; set; }
    public TimeSpan RtoTarget { get; set; }
    public TimeSpan? LastActualRestoreTime { get; set; }
    public bool ChainValid { get; set; }
    public string? ChainDetail { get; set; }
    public int Copies { get; set; }
    public int MediaTypes { get; set; }
    public bool OffsiteCopy { get; set; }
    public bool OfflineOrImmutableCopy { get; set; }
    public bool RestoreTested { get; set; }
}

/// <summary>Server → client push events.</summary>
public sealed class ServiceEvent
{
    public string Kind { get; set; } = ""; // "progress" | "job" | "notification" | "restore"
    public JobProgress? Progress { get; set; }
    public BackupJob? Job { get; set; }
    public NotificationMessage? Notification { get; set; }
    public RestoreOperation? Restore { get; set; }
}
