namespace SkyNova.Core.Model;

/// <summary>A cataloged, completed backup. One row per database backup (not per destination).</summary>
public sealed class BackupRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? JobId { get; set; }
    public Guid? PlanId { get; set; }
    public Guid ServerId { get; set; }
    public string ServerName { get; set; } = "";
    public string InstanceName { get; set; } = "";
    public string DatabaseName { get; set; } = "";
    public BackupType BackupType { get; set; }
    public bool CopyOnly { get; set; }
    public DateTimeOffset StartUtc { get; set; }
    public DateTimeOffset EndUtc { get; set; }

    // SQL Server header metadata (RESTORE HEADERONLY / msdb)
    public decimal? FirstLsn { get; set; }
    public decimal? LastLsn { get; set; }
    public decimal? CheckpointLsn { get; set; }
    public decimal? DatabaseBackupLsn { get; set; }
    public decimal? DifferentialBaseLsn { get; set; }
    public Guid? DifferentialBaseGuid { get; set; }
    public Guid? BackupSetGuid { get; set; }
    public Guid? FamilyGuid { get; set; }
    public string? SqlServerVersion { get; set; }
    public int? DatabaseVersion { get; set; }
    public string? Collation { get; set; }
    public string? RecoveryModel { get; set; }
    /// <summary>Source server's UTC offset when the backup ran (STOPAT is expressed in that local time).</summary>
    public int? ServerUtcOffsetMinutes { get; set; }
    public bool NativeCompressed { get; set; }
    public bool SqlEncrypted { get; set; }
    public bool HasChecksum { get; set; }
    public List<BackupFileEntry> DatabaseFiles { get; set; } = new();

    public long DatabaseSizeBytes { get; set; }
    public long BackupSizeBytes { get; set; }       // the .bak as written by SQL Server
    public long FinalSizeBytes { get; set; }        // final artifact
    public long? UncompressedBackupBytes { get; set; } // backup_size from msdb (before native compression)
    public ArchiveFormat ArchiveFormat { get; set; }
    public CompressionLevel? CompressionLevel { get; set; }
    public double? CompressionSeconds { get; set; }
    public double? CompressionCpuPercent { get; set; }
    public long? CompressionPeakMemoryBytes { get; set; }
    public bool ArchiveEncrypted { get; set; }
    public string? EncryptionKeyId { get; set; }
    public string BackupSha256 { get; set; } = "";
    public string FinalSha256 { get; set; } = "";
    public string FileName { get; set; } = "";
    public string BackupFileName { get; set; } = "";

    public BackupVerificationState Verification { get; set; }
    public RestoreTestResult RestoreTest { get; set; }
    public DateTimeOffset? RestoreTestedUtc { get; set; }
    public DateTimeOffset? RetentionExpiresUtc { get; set; }
    public bool Protected { get; set; }
    public bool ManualLock { get; set; }
    public bool IsDeleted { get; set; }
    public List<BackupLocation> Locations { get; set; } = new();
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    public double TotalSavedPercent => DatabaseSizeBytes <= 0 ? 0 : 100.0 * (1 - (double)FinalSizeBytes / DatabaseSizeBytes);
}

public sealed class BackupFileEntry
{
    public string LogicalName { get; set; } = "";
    public string PhysicalName { get; set; } = "";
    public string Type { get; set; } = "D"; // D=data, L=log, S=filestream, F=full-text
    public long SizeBytes { get; set; }
    public string? FileGroupName { get; set; }
}

public sealed class BackupLocation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BackupId { get; set; }
    public Guid DestinationId { get; set; }
    public DestinationKind Kind { get; set; }
    public string Path { get; set; } = "";
    public string? RemoteId { get; set; }
    public TransferStatus Status { get; set; }
    public DateTimeOffset? VerifiedUtc { get; set; }
    public string? VerificationMethod { get; set; }
    public DateTimeOffset? DeletedUtc { get; set; }
    public long SizeBytes { get; set; }
    /// <summary>Location of the sidecar manifest written next to the artifact.</summary>
    public string? ManifestPath { get; set; }
    public string? ManifestRemoteId { get; set; }
}

/// <summary>
/// Sidecar JSON written next to every artifact (artifact name + ".manifest.json"). It is sufficient to rebuild the
/// catalog and restore without the local database. It never contains secrets or key material – only the key id.
/// </summary>
public sealed class BackupManifest
{
    public const string Extension = ".skynova.json";
    public int ManifestVersion { get; set; } = 1;
    public string Product { get; set; } = "SkyNova Backup Center";
    public Guid BackupId { get; set; }
    public string ServerName { get; set; } = "";
    public string InstanceName { get; set; } = "";
    public string DatabaseName { get; set; } = "";
    public BackupType BackupType { get; set; }
    public bool CopyOnly { get; set; }
    public DateTimeOffset StartUtc { get; set; }
    public DateTimeOffset EndUtc { get; set; }
    public decimal? FirstLsn { get; set; }
    public decimal? LastLsn { get; set; }
    public decimal? CheckpointLsn { get; set; }
    public decimal? DatabaseBackupLsn { get; set; }
    public decimal? DifferentialBaseLsn { get; set; }
    public Guid? DifferentialBaseGuid { get; set; }
    public Guid? FamilyGuid { get; set; }
    public string? SqlServerVersion { get; set; }
    public string? RecoveryModel { get; set; }
    public int? ServerUtcOffsetMinutes { get; set; }
    public List<BackupFileEntry> DatabaseFiles { get; set; } = new();
    public string BackupFileName { get; set; } = "";
    public long BackupSizeBytes { get; set; }
    public string BackupSha256 { get; set; } = "";
    public string ArtifactFileName { get; set; } = "";
    public long ArtifactSizeBytes { get; set; }
    public string ArtifactSha256 { get; set; } = "";
    public ArchiveFormat ArchiveFormat { get; set; }
    public bool NativeCompressed { get; set; }
    public bool Encrypted { get; set; }
    public string? EncryptionKeyId { get; set; }
    public long DatabaseSizeBytes { get; set; }
    public BackupVerificationState Verification { get; set; }
}

public sealed class RestoreOperation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BackupId { get; set; }
    public Guid TargetServerId { get; set; }
    public string TargetDatabaseName { get; set; } = "";
    public bool IsRestoreTest { get; set; }
    public JobStatus Status { get; set; }
    public string? Stage { get; set; }
    public DateTimeOffset StartedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedUtc { get; set; }
    public double? DurationSeconds { get; set; }
    public string? CheckDbResult { get; set; }
    public string? ErrorMessage { get; set; }
    public string? RequestedBy { get; set; }
    public bool DroppedAfterTest { get; set; }
}

public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public string User { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Target { get; set; }
    public string? Detail { get; set; }
    public bool Success { get; set; } = true;
    /// <summary>Hash chain: SHA-256(previous hash + this entry) to make tampering detectable.</summary>
    public string? ChainHash { get; set; }
}

public sealed class AppUser
{
    public string AccountName { get; set; } = ""; // DOMAIN\user or a Windows group (prefixed with "group:")
    public UserRole Role { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class NotificationChannel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public NotificationChannelKind Kind { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>Non-secret settings (SMTP host/port/from/to list, chat id, webhook URL host...). Secrets go to the secret store.</summary>
    public Dictionary<string, string> Settings { get; set; } = new();
    public string? SecretRef { get; set; }
    public List<NotificationEvent> Events { get; set; } = new();
}
