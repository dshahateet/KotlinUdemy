using SkyNova.Core.Model;

namespace SkyNova.Core.Abstractions;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>Protected storage for passwords, refresh tokens, upload-session URLs and keys. Values never touch logs.</summary>
public interface ISecretStore
{
    Task SetAsync(string secretRef, string value, CancellationToken ct = default);
    Task<string?> GetAsync(string secretRef, CancellationToken ct = default);
    Task DeleteAsync(string secretRef, CancellationToken ct = default);
    Task<IReadOnlyList<string>> ListRefsAsync(CancellationToken ct = default);
}

/// <summary>Wraps data with a machine/user bound protector (DPAPI on Windows).</summary>
public interface IDataProtector
{
    byte[] Protect(ReadOnlySpan<byte> plaintext);
    byte[] Unprotect(ReadOnlySpan<byte> protectedData);
}

// ---------------- SQL Server ----------------

public sealed class ConnectionTestResult
{
    public bool Success { get; init; }
    public ServerSnapshot? Snapshot { get; init; }
    public DiagnosisResult? Diagnosis { get; init; }
}

public sealed class DiagnosisResult
{
    public string Category { get; init; } = "Unknown"; // Network, Firewall, Dns, Authentication, Permission, Certificate, Instance, Timeout
    public string Message { get; init; } = "";
    public string? TechnicalDetail { get; init; }
    public IReadOnlyList<string> Suggestions { get; init; } = Array.Empty<string>();
}

public sealed class SqlBackupRequest
{
    public required string DatabaseName { get; init; }
    public required BackupType BackupType { get; init; }
    public bool CopyOnly { get; init; }
    /// <summary>Full path as SQL Server will see it. Must end with ".bak.part" (renamed atomically after success).</summary>
    public required string ServerSidePath { get; init; }
    public bool Compression { get; init; }
    public bool Checksum { get; init; } = true;
    public string? EncryptionCertificate { get; init; }
    public string EncryptionAlgorithm { get; init; } = "AES_256";
    public int MaxTransferSize { get; init; }
    public string? Description { get; init; }
}

public sealed class SqlBackupResult
{
    public decimal? FirstLsn { get; init; }
    public decimal? LastLsn { get; init; }
    public decimal? CheckpointLsn { get; init; }
    public decimal? DatabaseBackupLsn { get; init; }
    public decimal? DifferentialBaseLsn { get; init; }
    public Guid? DifferentialBaseGuid { get; init; }
    public Guid? BackupSetGuid { get; init; }
    public Guid? FamilyGuid { get; init; }
    public long? UncompressedSize { get; init; }
    public long? CompressedSize { get; init; }
    public DateTimeOffset StartUtc { get; init; }
    public DateTimeOffset EndUtc { get; init; }
    public string? RecoveryModel { get; init; }
    public bool HasChecksum { get; init; }
    public bool Compressed { get; init; }
    public bool Encrypted { get; init; }
}

public sealed class BackupHeader
{
    public string DatabaseName { get; init; } = "";
    public string ServerName { get; init; } = "";
    public int BackupTypeCode { get; init; } // 1 full, 5 diff, 2 log
    public bool IsCopyOnly { get; init; }
    public decimal FirstLsn { get; init; }
    public decimal LastLsn { get; init; }
    public decimal CheckpointLsn { get; init; }
    public decimal DatabaseBackupLsn { get; init; }
    public decimal? DifferentialBaseLsn { get; init; }
    public Guid? DifferentialBaseGuid { get; init; }
    public Guid? BackupSetGuid { get; init; }
    public Guid? FamilyGuid { get; init; }
    public DateTime BackupStartDate { get; init; }
    public DateTime BackupFinishDate { get; init; }
    public long BackupSize { get; init; }
    public long? CompressedBackupSize { get; init; }
    public bool HasBackupChecksums { get; init; }
    public string? RecoveryModel { get; init; }
    public int SoftwareVersionMajor { get; init; }
    public int DatabaseVersion { get; init; }
    public string? Collation { get; init; }
    public bool IsEncrypted { get; init; }

    public BackupType BackupType => BackupTypeCode switch { 5 => BackupType.Differential, 2 => BackupType.Log, _ => BackupType.Full };
}

public sealed class SqlRestoreRequest
{
    public required string TargetDatabaseName { get; init; }
    /// <summary>Restore sequence (full, optional diff, logs) as server-side paths.</summary>
    public required IReadOnlyList<string> ServerSidePaths { get; init; }
    public IReadOnlyList<BackupFileEntry> FileMoves { get; init; } = Array.Empty<BackupFileEntry>();
    public string? DataFolder { get; init; }
    public string? LogFolder { get; init; }
    public DateTime? StopAt { get; init; }
    public bool LeaveRestoring { get; init; }
    /// <summary>Must be false unless the operator completed the separate overwrite approval flow.</summary>
    public bool AllowReplaceExisting { get; init; }
    public bool Checksum { get; init; } = true;
}

public sealed record SqlProgress(double Percent, string? Message);

public interface ISqlServerGateway
{
    Task<ConnectionTestResult> TestConnectionAsync(SqlServerRegistration server, CancellationToken ct);
    Task<IReadOnlyList<DatabaseInfo>> GetDatabasesAsync(SqlServerRegistration server, CancellationToken ct);
    Task<DatabaseInfo?> GetDatabaseAsync(SqlServerRegistration server, string database, CancellationToken ct);
    Task<SqlBackupResult> BackupAsync(SqlServerRegistration server, SqlBackupRequest request, IProgress<SqlProgress>? progress, CancellationToken ct);
    Task VerifyBackupAsync(SqlServerRegistration server, string serverSidePath, bool checksum, IProgress<SqlProgress>? progress, CancellationToken ct);
    Task<IReadOnlyList<BackupHeader>> ReadHeaderAsync(SqlServerRegistration server, string serverSidePath, CancellationToken ct);
    Task<IReadOnlyList<BackupFileEntry>> ReadFileListAsync(SqlServerRegistration server, string serverSidePath, CancellationToken ct);
    Task<(string? DataFolder, string? LogFolder, string? BackupFolder)> GetDefaultPathsAsync(SqlServerRegistration server, CancellationToken ct);
    Task<bool> DatabaseExistsAsync(SqlServerRegistration server, string database, CancellationToken ct);
    Task RestoreAsync(SqlServerRegistration server, SqlRestoreRequest request, IProgress<SqlProgress>? progress, CancellationToken ct);
    Task<string> RunCheckDbAsync(SqlServerRegistration server, string database, CancellationToken ct);
    /// <summary>Sets the SkyNova restore-test marker (extended property) on a database SkyNova just restored on a test server.</summary>
    Task MarkRestoreTestDatabaseAsync(SqlServerRegistration server, string database, CancellationToken ct);
    /// <summary>Drops a database ONLY if it carries the SkyNova restore-test marker and the server is flagged as a test server.</summary>
    Task DropRestoreTestDatabaseAsync(SqlServerRegistration server, string database, CancellationToken ct);
    /// <summary>Whether the database's last full non-copy-only backup exists in msdb (required base for differentials).</summary>
    Task<DateTimeOffset?> GetLastNonCopyOnlyFullAsync(SqlServerRegistration server, string database, CancellationToken ct);
}

// ---------------- Compression ----------------

public sealed class CompressionOptions
{
    public CompressionLevel Level { get; init; } = CompressionLevel.Balanced;
    public int Threads { get; init; }
    public int MaxMemoryMb { get; init; }
    public bool LowPriority { get; init; }
}

public sealed class CompressionResult
{
    public required string OutputPath { get; init; }
    public long InputBytes { get; init; }
    public long OutputBytes { get; init; }
    public TimeSpan Duration { get; init; }
    public double? CpuPercent { get; init; }
    public long? PeakMemoryBytes { get; init; }
    public string? EngineDetail { get; init; }
}

public interface ICompressionEngine
{
    ArchiveFormat Format { get; }
    /// <summary>Extension appended to the .bak file name (".7z", ".zip", ".zst", ".gz").</summary>
    string Extension { get; }
    bool IsAvailable { get; }
    string? UnavailableReason { get; }
    /// <summary>Compresses <paramref name="sourceFile"/> into <paramref name="destinationFile"/>; implementations must stream (never buffer whole files).</summary>
    Task<CompressionResult> CompressAsync(string sourceFile, string destinationFile, CompressionOptions options, IProgress<long>? bytesProcessed, CancellationToken ct);
    /// <summary>Decompresses to a file (the archive contains exactly one entry).</summary>
    Task DecompressAsync(string archiveFile, string destinationFile, IProgress<long>? bytesProcessed, CancellationToken ct);
    /// <summary>Decompresses into a hashing sink and returns SHA-256 of the payload without writing it to disk.</summary>
    Task<(string Sha256, long Length)> HashDecompressedAsync(string archiveFile, IProgress<long>? bytesProcessed, CancellationToken ct);
}

// ---------------- Encryption ----------------

public interface IArtifactEncryptor
{
    /// <summary>File extension added to encrypted artifacts.</summary>
    string Extension { get; }
    Task EncryptAsync(string sourceFile, string destinationFile, string keyId, IProgress<long>? progress, CancellationToken ct);
    Task DecryptAsync(string sourceFile, string destinationFile, IProgress<long>? progress, CancellationToken ct);
    /// <summary>Authenticates every chunk without writing plaintext to disk.</summary>
    Task VerifyAsync(string sourceFile, CancellationToken ct);
    Task<string?> ReadKeyIdAsync(string sourceFile, CancellationToken ct);
}

// ---------------- Storage ----------------

public sealed record RemoteRef(string Path, string? Id = null);

public sealed class UploadResult
{
    public required RemoteRef Remote { get; init; }
    public long Size { get; init; }
    /// <summary>Checksum reported by the provider, with its algorithm name (e.g. "sha256", "md5", "quickXorHash").</summary>
    public string? ProviderChecksum { get; init; }
    public string? ProviderChecksumAlgorithm { get; init; }
}

public sealed class VerifyResult
{
    public bool Success { get; init; }
    public string Method { get; init; } = "";
    public string? Detail { get; init; }
}

public sealed record RemoteFileInfo(RemoteRef Ref, string Name, long Size, DateTimeOffset? Modified);

public sealed class ProviderCheckResult
{
    public bool Success { get; init; }
    public string Summary { get; init; } = "";
    public IReadOnlyList<string> Details { get; init; } = Array.Empty<string>();
    public StorageSpaceInfo? Space { get; init; }
}

public sealed class DeviceNotAvailableException(string message) : Exception(message);

public interface IStorageProvider
{
    DestinationKind Kind { get; }
    Task<ProviderCheckResult> TestAsync(StorageDestination destination, CancellationToken ct);
    Task<StorageSpaceInfo> GetSpaceAsync(StorageDestination destination, CancellationToken ct);
    /// <summary>Uploads to relativeFolder/fileName under the destination root. Must write to a temporary name and commit atomically where the medium allows.</summary>
    Task<UploadResult> UploadAsync(StorageDestination destination, string localFile, string relativeFolder, string fileName,
        string? resumeState, Func<string?, Task> saveResumeState, IProgress<long>? progress, CancellationToken ct);
    Task<VerifyResult> VerifyAsync(StorageDestination destination, RemoteRef remote, long expectedSize, string expectedSha256, bool allowDownload, CancellationToken ct);
    Task DownloadAsync(StorageDestination destination, RemoteRef remote, string localFile, IProgress<long>? progress, CancellationToken ct);
    Task DeleteAsync(StorageDestination destination, RemoteRef remote, CancellationToken ct);
    /// <summary>Recursively lists files whose name ends with <paramref name="suffix"/>.</summary>
    IAsyncEnumerable<RemoteFileInfo> ListAsync(StorageDestination destination, string suffix, CancellationToken ct);
}

public interface IStorageProviderFactory
{
    IStorageProvider Get(DestinationKind kind);
}

// ---------------- Notifications ----------------

public sealed record NotificationMessage(NotificationEvent Event, Severity Severity, string Title, string Body,
    string? ServerName = null, string? DatabaseName = null, DateTimeOffset? WhenUtc = null);

public interface INotificationSender
{
    NotificationChannelKind Kind { get; }
    Task SendAsync(NotificationChannel channel, NotificationMessage message, CancellationToken ct);
}

public interface INotificationDispatcher
{
    Task PublishAsync(NotificationMessage message, IReadOnlyCollection<Guid>? channelIds, CancellationToken ct);
}
