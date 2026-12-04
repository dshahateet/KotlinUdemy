namespace SkyNova.Core.Model;

public enum SqlAuthMode { Windows = 0, SqlServer = 1 }

/// <summary>Maps to Microsoft.Data.SqlClient SqlConnectionEncryptOption.</summary>
public enum SqlEncryptMode { Optional = 0, Mandatory = 1, Strict = 2 }

/// <summary>
/// How the backup file produced by the SQL Server service account reaches the Backup Center.
/// BACKUP DATABASE always runs on the source server, under the SQL Server service account.
/// </summary>
public enum StagingMode
{
    /// <summary>SQL Server writes directly to a UNC share that the Backup Center can also read.</summary>
    DirectUncShare = 0,
    /// <summary>SQL Server writes to a local folder on the source server; the Backup Center reads it through an admin/regular share that maps to the same folder.</summary>
    ServerLocalFolderWithShare = 1,
    /// <summary>SQL Server is on the same machine as the Backup Center.</summary>
    SameMachine = 2,
}

public enum BackupType { Full = 0, Differential = 1, Log = 2 }

public enum ServerStatus { Unknown = 0, Online = 1, Offline = 2, Degraded = 3, Disabled = 4 }

public enum ArchiveFormat
{
    /// <summary>Keep the .bak exactly as SQL Server produced it (with or without native compression).</summary>
    None = 0,
    /// <summary>Explicit choice: rely on SQL Server native backup compression only.</summary>
    NativeOnly = 1,
    SevenZip = 2,
    Zip = 3,
    Zstd = 4,
    Gzip = 5,
    /// <summary>Let the smart advisor pick a format per backup.</summary>
    Smart = 6,
}

public enum CompressionLevel { Fastest = 0, Fast = 1, Balanced = 2, High = 3, Maximum = 4, Ultra = 5, Automatic = 6 }

public enum DestinationKind { Local = 0, Network = 1, Usb = 2, GoogleDrive = 3, OneDrive = 4 }

public enum DestinationRole { Required = 0, Optional = 1 }

public enum TransferMode { Parallel = 0, Sequential = 1 }

public enum JobStatus
{
    Queued = 0, Running = 1, WaitingForRetry = 2, WaitingForDevice = 3,
    Completed = 10, PartialSuccess = 11, Failed = 12, Cancelled = 13, Skipped = 14,
}

/// <summary>Ordered lifecycle stages. The ordinal is persisted; do not renumber.</summary>
public enum JobStage
{
    Queued = 0,
    Connecting = 1,
    PreChecking = 2,
    BackingUp = 3,
    VerifyingSqlBackup = 4,
    Staging = 5,
    Hashing = 6,
    AnalyzingCompression = 7,
    Compressing = 8,
    VerifyingArchive = 9,
    Encrypting = 10,
    Transferring = 11,
    VerifyingDestinations = 12,
    Cataloging = 13,
    Retention = 14,
    Notifying = 15,
    Done = 16,
}

public enum TransferStatus
{
    Pending = 0, InProgress = 1, Completed = 2, Verified = 3,
    Failed = 4, WaitingForDevice = 5, WaitingForRetry = 6, Skipped = 7, Deleted = 8,
}

[Flags]
public enum BackupVerificationState
{
    None = 0,
    BackupCreated = 1,
    BackupVerified = 2,       // RESTORE VERIFYONLY with CHECKSUM succeeded
    BackupCompressed = 4,
    ArchiveVerified = 8,      // decompressed stream hashed and matched SHA-256 of the .bak
    BackupEncrypted = 16,
    BackupTransferred = 32,
    DestinationVerified = 64,
    RestoreTested = 128,      // actual restore + DBCC CHECKDB on a test server
}

public enum RestoreTestResult { NotTested = 0, Passed = 1, Failed = 2 }

public enum UserRole { ReadOnlyViewer = 0, RestoreOperator = 1, BackupOperator = 2, Administrator = 3 }

public enum NotificationEvent
{
    BackupSucceeded, BackupFailed, BackupPartialSuccess, CompressionFailed, VerificationFailed,
    EncryptionFailed, TransferFailed, CloudUploadFailed, LowStorage, ServerUnreachable,
    UsbNotConnected, CloudAuthExpired, RpoExceeded, RestoreTestFailed, ServiceStopped,
    DailySummary, WeeklySummary,
}

public enum NotificationChannelKind { Email = 0, Telegram = 1, Teams = 2, Webhook = 3, WindowsToast = 4 }

public enum Severity { Info = 0, Success = 1, Warning = 2, Error = 3 }
