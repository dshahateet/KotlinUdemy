namespace SkyNova.Core.Model;

/// <summary>A registered SQL Server instance. Secrets are never stored here: only a reference into the secret store.</summary>
public sealed class SqlServerRegistration
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string DisplayName { get; set; } = "";
    /// <summary>Host name (DNS/NetBIOS). Either this or <see cref="IpAddress"/> is required.</summary>
    public string ServerName { get; set; } = "";
    public string? IpAddress { get; set; }
    /// <summary>Named instance, e.g. "SQLEXPRESS". Empty for the default instance.</summary>
    public string? InstanceName { get; set; }
    /// <summary>Explicit TCP port. When set, SQL Browser is bypassed (instance name is still recorded for display).</summary>
    public int? Port { get; set; }
    public SqlAuthMode AuthMode { get; set; } = SqlAuthMode.Windows;
    public string? Username { get; set; }
    /// <summary>Key in <c>ISecretStore</c> holding the SQL login password.</summary>
    public string? PasswordSecretRef { get; set; }
    public int ConnectionTimeoutSeconds { get; set; } = 15;
    public int CommandTimeoutSeconds { get; set; } = 0; // 0 = unlimited for BACKUP/RESTORE
    public SqlEncryptMode Encrypt { get; set; } = SqlEncryptMode.Mandatory;
    /// <summary>Only for lab servers with self-signed certificates. Surfaced as a security warning in the UI.</summary>
    public bool TrustServerCertificate { get; set; }
    public string? HostNameInCertificate { get; set; }
    public bool Enabled { get; set; } = true;
    public string? Group { get; set; }
    public string? Notes { get; set; }

    // ---- Backup file path mapping (see StagingMode) ----
    public StagingMode StagingMode { get; set; } = StagingMode.DirectUncShare;
    /// <summary>Folder as SQL Server sees it (e.g. "\\\\nas\\sqlstage" or "D:\\SkyNovaStage").</summary>
    public string? ServerBackupFolder { get; set; }
    /// <summary>The same folder as the Backup Center service sees it (UNC). Equal to ServerBackupFolder in DirectUncShare mode.</summary>
    public string? CenterAccessFolder { get; set; }
    /// <summary>Optional secret ref for network credentials used by the Backup Center to reach CenterAccessFolder.</summary>
    public string? ShareCredentialSecretRef { get; set; }
    public string? ShareUsername { get; set; }

    /// <summary>Marks a server that may be used as a restore-test target. Production servers must never be flagged.</summary>
    public bool IsRestoreTestServer { get; set; }
    public string? RestoreTestDataFolder { get; set; }
    public string? RestoreTestLogFolder { get; set; }

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ModifiedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>The Data Source string, without credentials.</summary>
    public string DataSource
    {
        get
        {
            var host = string.IsNullOrWhiteSpace(IpAddress) ? ServerName : IpAddress!;
            if (Port is > 0) return $"tcp:{host},{Port}";
            return string.IsNullOrWhiteSpace(InstanceName) ? host : $"{host}\\{InstanceName}";
        }
    }

    /// <summary>Folder-safe identity "Server/Instance" used in naming templates.</summary>
    public string InstanceLabel => string.IsNullOrWhiteSpace(InstanceName) ? "MSSQLSERVER" : InstanceName!;
}

/// <summary>Live facts discovered from a server; refreshed by health probes.</summary>
public sealed class ServerSnapshot
{
    public Guid ServerId { get; set; }
    public ServerStatus Status { get; set; }
    public string? ProductVersion { get; set; }
    public string? ProductLevel { get; set; }
    public string? Edition { get; set; }
    public int EngineEdition { get; set; }
    public int MajorVersion { get; set; }
    public string? MachineName { get; set; }
    public string? ServiceAccount { get; set; }
    public string? ServiceStatus { get; set; }
    public double? LatencyMs { get; set; }
    public int DatabaseCount { get; set; }
    public bool SupportsNativeCompression { get; set; }
    public bool SupportsBackupEncryption { get; set; }
    public bool SupportsCopyOnly { get; set; } = true;
    public bool IsSysAdmin { get; set; }
    public bool HasBackupPermission { get; set; }
    public bool HasViewServerState { get; set; }
    public string? DefaultBackupCompression { get; set; }
    public DateTimeOffset? LastSuccessfulConnectionUtc { get; set; }
    public DateTimeOffset CheckedUtc { get; set; } = DateTimeOffset.UtcNow;
    public string? LastError { get; set; }
}

public sealed class DatabaseInfo
{
    public Guid ServerId { get; set; }
    public string Name { get; set; } = "";
    public int DatabaseId { get; set; }
    public string State { get; set; } = "ONLINE";
    public string RecoveryModel { get; set; } = "FULL";
    public int CompatibilityLevel { get; set; }
    public bool IsSystem { get; set; }
    public bool IsReadOnly { get; set; }
    public bool IsInAvailabilityGroup { get; set; }
    public long DataSizeBytes { get; set; }
    public long LogSizeBytes { get; set; }
    public long UsedDataBytes { get; set; }
    public long TotalSizeBytes => DataSizeBytes + LogSizeBytes;
    public DateTimeOffset? LastFullBackupUtc { get; set; }
    public DateTimeOffset? LastDiffBackupUtc { get; set; }
    public DateTimeOffset? LastLogBackupUtc { get; set; }
    public bool HasEncryptionKeyTde { get; set; }
    public DateTimeOffset DiscoveredUtc { get; set; } = DateTimeOffset.UtcNow;
    public bool ExistsOnServer { get; set; } = true;
}

/// <summary>User preferences for a single database, independent of plans.</summary>
public sealed class DatabaseSettings
{
    public Guid ServerId { get; set; }
    public string DatabaseName { get; set; } = "";
    public bool BackupEnabled { get; set; } = true;
    public Guid? AssignedPlanId { get; set; }
    public string? Notes { get; set; }
}
