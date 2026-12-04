namespace SkyNova.Core.Model;

/// <summary>
/// A persisted unit of work: one database, one backup. The job row is the source of truth for crash recovery:
/// every stage transition is committed before the stage starts doing irreversible work.
/// </summary>
public sealed class BackupJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Short id used in file names (JobID token).</summary>
    public string ShortId => Id.ToString("N")[..8];
    public Guid? PlanId { get; set; }
    public Guid? ScheduleRuleId { get; set; }
    public string? PlanName { get; set; }
    public Guid ServerId { get; set; }
    public string DatabaseName { get; set; } = "";
    public BackupType BackupType { get; set; }
    public bool CopyOnly { get; set; }
    public bool IsManual { get; set; }
    public int Priority { get; set; } = 5;
    /// <summary>The scheduled occurrence that produced this job; unique with PlanId+RuleId+Database to prevent duplicates after restart.</summary>
    public DateTimeOffset? ScheduledForUtc { get; set; }

    public JobStatus Status { get; set; } = JobStatus.Queued;
    public JobStage Stage { get; set; } = JobStage.Queued;
    public int Attempt { get; set; }
    public DateTimeOffset? NextAttemptUtc { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedUtc { get; set; }
    public DateTimeOffset? FinishedUtc { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ErrorCategory { get; set; }
    public bool CancelRequested { get; set; }

    /// <summary>Wall-clock timestamp written into the file name; fixed when the job first starts so retries reuse it.</summary>
    public DateTimeOffset? BackupTimestampLocal { get; set; }
    public string? BaseFileName { get; set; }
    /// <summary>Path of the .bak as SQL Server writes it.</summary>
    public string? ServerSideBackupPath { get; set; }
    /// <summary>Path of the .bak as the center reads it.</summary>
    public string? CenterSideBackupPath { get; set; }
    /// <summary>Final artifact in the local staging folder (the .bak itself, or the archive, possibly encrypted).</summary>
    public string? StagedArtifactPath { get; set; }
    public string? ArtifactFileName { get; set; }

    public long? DatabaseSizeBytes { get; set; }
    public long? BackupSizeBytes { get; set; }
    public long? ArtifactSizeBytes { get; set; }
    public string? BackupSha256 { get; set; }
    public string? ArtifactSha256 { get; set; }
    public ArchiveFormat? ArchiveFormatUsed { get; set; }
    public CompressionLevel? CompressionLevelUsed { get; set; }
    public bool NativeCompressionUsed { get; set; }
    public bool Encrypted { get; set; }
    public string? EncryptionKeyId { get; set; }
    public BackupVerificationState Verification { get; set; }
    public Guid? CatalogBackupId { get; set; }
    public string? DecisionLog { get; set; }
    /// <summary>RESTORE HEADERONLY result (JSON) captured right after the backup – source of LSN chain data.</summary>
    public string? SqlHeaderJson { get; set; }
    /// <summary>RESTORE FILELISTONLY result (JSON).</summary>
    public string? FileListJson { get; set; }
    /// <summary>Uncompressed size reported by SQL Server (backup_size), used for native compression statistics.</summary>
    public long? SqlUncompressedBytes { get; set; }
    /// <summary>Backup start/finish as reported by SQL Server, converted to UTC with the server's offset.</summary>
    public DateTimeOffset? SqlStartUtc { get; set; }
    public DateTimeOffset? SqlEndUtc { get; set; }
    public double? CompressionSeconds { get; set; }
    public double? CompressionCpuPercent { get; set; }
    public long? CompressionPeakMemoryBytes { get; set; }
    /// <summary>Operator explicitly confirmed this manual job (counts as chain-impact consent for manual runs).</summary>
    public bool OperatorConfirmed { get; set; }

    // Live progress (not persisted at high frequency)
    public double? ProgressPercent { get; set; }
    public double? CurrentBytesPerSecond { get; set; }
}

public sealed class JobTransfer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid JobId { get; set; }
    public Guid DestinationId { get; set; }
    public DestinationRole Role { get; set; }
    public TransferStatus Status { get; set; } = TransferStatus.Pending;
    public int Attempt { get; set; }
    public DateTimeOffset? NextAttemptUtc { get; set; }
    public string? RemotePath { get; set; }
    public string? RemoteId { get; set; }
    public string? ManifestRemotePath { get; set; }
    public string? ManifestRemoteId { get; set; }
    /// <summary>Provider resume token (e.g. Google/OneDrive upload session URL) – stored protected.</summary>
    public string? ResumeStateSecretRef { get; set; }
    public long BytesTransferred { get; set; }
    public DateTimeOffset? StartedUtc { get; set; }
    public DateTimeOffset? FinishedUtc { get; set; }
    public string? ErrorMessage { get; set; }
    public string? VerificationDetail { get; set; }
}

public sealed class JobLogEntry
{
    public long Id { get; set; }
    public Guid JobId { get; set; }
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public Severity Severity { get; set; }
    public JobStage Stage { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>Live progress pushed to UIs over IPC.</summary>
public sealed record JobProgress(
    Guid JobId, Guid ServerId, string DatabaseName, string? PlanName, BackupType BackupType, JobStage Stage, JobStatus Status,
    double? Percent, double? BytesPerSecond, long? OriginalBytes, long? CurrentBytes, TimeSpan Elapsed, TimeSpan? Remaining,
    string? Destination, string? Message);
