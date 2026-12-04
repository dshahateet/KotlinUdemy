namespace SkyNova.Core.Model;

public sealed class BackupPlan
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Paused { get; set; }
    /// <summary>When set, the next due occurrence at or before this instant is skipped once.</summary>
    public DateTimeOffset? SkipNextRunUntilUtc { get; set; }
    public int Priority { get; set; } = 5; // 1 = highest
    public string TimeZoneId { get; set; } = TimeZoneInfo.Local.Id;

    public List<PlanTarget> Targets { get; set; } = new();
    public List<ScheduleRule> Schedules { get; set; } = new();
    public CompressionSettings Compression { get; set; } = new();
    public EncryptionSettings Encryption { get; set; } = new();
    public List<PlanDestination> Destinations { get; set; } = new();
    public TransferMode TransferMode { get; set; } = TransferMode.Parallel;
    public RetentionPolicy Retention { get; set; } = new();
    public VerificationSettings Verification { get; set; } = new();
    public NotificationSettings Notifications { get; set; } = new();
    public string FileNameTemplate { get; set; } = Naming.FileNameTemplate.Default;
    public RetryPolicy Retry { get; set; } = new();
    public MaintenanceWindow? MaintenanceWindow { get; set; }
    /// <summary>Catch-up policy when the service was down during a scheduled time.</summary>
    public MissedRunPolicy MissedRunPolicy { get; set; } = MissedRunPolicy.RunOnceIfWithin;
    public TimeSpan MissedRunGrace { get; set; } = TimeSpan.FromHours(6);
    /// <summary>
    /// Explicit operator consent that this plan may affect existing backup chains: transaction log backups truncate the log
    /// and continue the log chain; non-copy-only full backups become the new differential base. Without consent the engine
    /// refuses such jobs (copy-only fulls never need consent).
    /// </summary>
    public bool ChainImpactAcknowledged { get; set; }
    /// <summary>Recovery point objective for databases protected by this plan (null = global default).</summary>
    public TimeSpan? RpoOverride { get; set; }

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ModifiedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastEvaluatedUtc { get; set; }
}

public enum MissedRunPolicy { Skip = 0, RunOnceIfWithin = 1, AlwaysRunOnce = 2 }

/// <summary>Database selection for one server in a plan.</summary>
public sealed class PlanTarget
{
    public Guid ServerId { get; set; }
    public bool AllUserDatabases { get; set; }
    public bool IncludeSystemDatabases { get; set; }
    /// <summary>When AllUserDatabases is set, newly created databases are picked up automatically.</summary>
    public bool AutoIncludeNewDatabases { get; set; } = true;
    public List<string> IncludedDatabases { get; set; } = new();
    public List<string> ExcludedDatabases { get; set; } = new();
}

public sealed class ScheduleRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? Label { get; set; }
    public ScheduleKind Kind { get; set; } = ScheduleKind.Daily;
    public BackupType BackupType { get; set; } = BackupType.Full;
    /// <summary>Default true for Full: independent backups must not disturb an existing differential base.</summary>
    public bool CopyOnly { get; set; } = true;
    /// <summary>Local times of day (in the plan time zone) for Daily/Weekly/Monthly.</summary>
    public List<TimeOnly> TimesOfDay { get; set; } = new() { new TimeOnly(8, 0) };
    public List<DayOfWeek> DaysOfWeek { get; set; } = new();
    /// <summary>1..31; 0 = last day of month.</summary>
    public List<int> DaysOfMonth { get; set; } = new();
    /// <summary>Interval for EveryMinutes / EveryHours.</summary>
    public int Interval { get; set; } = 60;
    /// <summary>Optional active window for interval schedules (local time). Null = all day.</summary>
    public TimeOnly? WindowStart { get; set; }
    public TimeOnly? WindowEnd { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public bool Enabled { get; set; } = true;
}

public enum ScheduleKind { Daily = 0, Weekly = 1, Monthly = 2, EveryMinutes = 3, EveryHours = 4 }

public sealed class MaintenanceWindow
{
    /// <summary>Local start time; jobs may start only inside the window.</summary>
    public TimeOnly Start { get; set; } = new(0, 0);
    public TimeOnly End { get; set; } = new(23, 59);
    public List<DayOfWeek> Days { get; set; } = new();
}

public sealed class CompressionSettings
{
    /// <summary>Use SQL Server native backup compression when the server supports it.</summary>
    public bool UseNativeCompression { get; set; } = true;
    public ArchiveFormat Format { get; set; } = ArchiveFormat.Smart;
    public CompressionLevel Level { get; set; } = CompressionLevel.Automatic;
    /// <summary>Minimum extra saving (percent of the .bak size) required to keep the archive.</summary>
    public double MinimumAdditionalSavingsPercent { get; set; } = 5.0;
    /// <summary>0 = automatic (half the logical processors).</summary>
    public int MaxThreads { get; set; }
    /// <summary>Upper bound for compressor working memory in MB. 0 = automatic.</summary>
    public int MaxMemoryMb { get; set; }
    public bool LowPriority { get; set; } = true;
    /// <summary>MAXTRANSFERSIZE for BACKUP in bytes (0 = server default). Needed for efficient compression of TDE databases.</summary>
    public int MaxTransferSize { get; set; }
}

public sealed class EncryptionSettings
{
    /// <summary>Encrypt the final artifact with the SkyNova AES-256-GCM envelope.</summary>
    public bool EncryptArchive { get; set; }
    /// <summary>ID of the key in the key vault (never the key itself).</summary>
    public string? KeyId { get; set; }
    /// <summary>Optional SQL Server native backup encryption (requires a server certificate). Certificate name on the source server.</summary>
    public string? SqlServerCertificateName { get; set; }
    public string SqlServerAlgorithm { get; set; } = "AES_256";
}

public sealed class PlanDestination
{
    public Guid DestinationId { get; set; }
    public DestinationRole Role { get; set; } = DestinationRole.Required;
    public bool IsPrimary { get; set; }
    /// <summary>Optional per-destination retention override.</summary>
    public RetentionPolicy? RetentionOverride { get; set; }
}

public sealed class VerificationSettings
{
    public bool BackupWithChecksum { get; set; } = true;
    public bool RestoreVerifyOnly { get; set; } = true;
    public bool VerifyArchiveByDecompression { get; set; } = true;
    public bool VerifyDestinations { get; set; } = true;
    /// <summary>For cloud destinations without an equivalent checksum, download and hash.</summary>
    public bool DownloadVerifyCloudWithoutChecksum { get; set; }
}

public sealed class NotificationSettings
{
    public bool NotifyOnSuccess { get; set; }
    public bool NotifyOnFailure { get; set; } = true;
    public bool NotifyOnPartialSuccess { get; set; } = true;
    public List<Guid> ChannelIds { get; set; } = new();
}

public sealed class RetryPolicy
{
    public int MaxAttempts { get; set; } = 4;
    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromMinutes(1);
    public double BackoffFactor { get; set; } = 2.0;
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromMinutes(30);

    public TimeSpan DelayForAttempt(int attempt)
    {
        if (attempt <= 1) return InitialDelay;
        var ms = InitialDelay.TotalMilliseconds * Math.Pow(BackoffFactor, attempt - 1);
        return TimeSpan.FromMilliseconds(Math.Min(ms, MaxDelay.TotalMilliseconds));
    }
}

public sealed class RetentionPolicy
{
    /// <summary>Disabled by default: nothing is ever deleted until the user approves a policy.</summary>
    public bool Enabled { get; set; }
    public DateTimeOffset? ApprovedUtc { get; set; }
    public string? ApprovedBy { get; set; }
    public int? KeepLastCount { get; set; }
    public int? KeepLastDays { get; set; }
    // Grandfather-Father-Son
    public int? KeepDaily { get; set; }     // days with at least one kept backup
    public int? KeepWeekly { get; set; }
    public int? KeepMonthly { get; set; }
    public int? KeepYearly { get; set; }
    /// <summary>Refuse to start new backups (not delete more) if the destination would go below this.</summary>
    public long? MinimumFreeBytes { get; set; }

    public bool HasAnyRule => KeepLastCount is > 0 || KeepLastDays is > 0 || KeepDaily is > 0 || KeepWeekly is > 0 || KeepMonthly is > 0 || KeepYearly is > 0;
}
