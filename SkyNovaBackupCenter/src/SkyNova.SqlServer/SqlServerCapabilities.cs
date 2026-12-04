using System.Globalization;

namespace SkyNova.SqlServer;

/// <summary>Parsed SQL Server product version (SERVERPROPERTY('ProductVersion'), e.g. "16.0.4325.4").</summary>
public readonly record struct SqlServerVersion(int Major, int Minor, int Build)
{
    public static SqlServerVersion Parse(string? productVersion)
    {
        if (string.IsNullOrWhiteSpace(productVersion)) return default;
        var parts = productVersion.Trim().Split('.');
        static int P(string[] p, int i) => i < p.Length && int.TryParse(p[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
        return new SqlServerVersion(P(parts, 0), P(parts, 1), P(parts, 2));
    }

    public override string ToString() => $"{Major}.{Minor}.{Build}";
}

/// <summary>
/// Feature support by version and edition. Pure functions; no server needed.
/// EngineEdition values (SERVERPROPERTY('EngineEdition')): 1 Personal/Desktop, 2 Standard (also Web, Business Intelligence),
/// 3 Enterprise (also Developer, Evaluation), 4 Express, 5 Azure SQL Database, 6 Azure Synapse, 8 Azure SQL Managed Instance,
/// 9 Azure SQL Edge, 11 Synapse serverless.
/// </summary>
public static class SqlServerCapabilities
{
    public const int EngineEditionStandard = 2;
    public const int EngineEditionEnterprise = 3;
    public const int EngineEditionExpress = 4;
    public const int EngineEditionAzureSqlDatabase = 5;
    public const int EngineEditionManagedInstance = 8;

    /// <summary>Human-readable product name for a major version.</summary>
    public static string ProductName(SqlServerVersion v) => v.Major switch
    {
        9 => "SQL Server 2005",
        10 => v.Minor >= 50 ? "SQL Server 2008 R2" : "SQL Server 2008",
        11 => "SQL Server 2012",
        12 => "SQL Server 2014",
        13 => "SQL Server 2016",
        14 => "SQL Server 2017",
        15 => "SQL Server 2019",
        16 => "SQL Server 2022",
        17 => "SQL Server 2025",
        _ => $"SQL Server {v}",
    };

    /// <summary>Web edition reports EngineEdition 2 (Standard); it can only be told apart by the Edition string.</summary>
    public static bool IsWebEdition(string? edition) =>
        edition is not null && edition.StartsWith("Web", StringComparison.OrdinalIgnoreCase);

    public static bool IsExpress(int engineEdition, string? edition) =>
        engineEdition == EngineEditionExpress || (edition?.Contains("Express", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>Whether native BACKUP ... TO DISK is available at all (not on Azure SQL Database / Synapse / Edge).</summary>
    public static bool SupportsNativeDiskBackup(int engineEdition) =>
        engineEdition is 1 or EngineEditionStandard or EngineEditionEnterprise or EngineEditionExpress;

    /// <summary>
    /// Native backup compression (WITH COMPRESSION): Enterprise/Developer since 2008, Standard since 2008 R2.
    /// Never on Express or Web edition (also not after 2016 SP1).
    /// </summary>
    public static bool SupportsNativeCompression(SqlServerVersion v, int engineEdition, string? edition)
    {
        if (IsExpress(engineEdition, edition) || IsWebEdition(edition)) return false;
        return engineEdition switch
        {
            EngineEditionEnterprise => v.Major >= 10,
            EngineEditionStandard => v.Major > 10 || (v.Major == 10 && v.Minor >= 50),
            EngineEditionManagedInstance => true,
            _ => false,
        };
    }

    /// <summary>Native backup encryption (WITH ENCRYPTION): SQL Server 2014+, Standard/Enterprise/Developer; not Express or Web.</summary>
    public static bool SupportsBackupEncryption(SqlServerVersion v, int engineEdition, string? edition)
    {
        if (IsExpress(engineEdition, edition) || IsWebEdition(edition)) return false;
        return engineEdition switch
        {
            EngineEditionEnterprise or EngineEditionStandard => v.Major >= 12,
            EngineEditionManagedInstance => true,
            _ => false,
        };
    }

    /// <summary>COPY_ONLY backups: SQL Server 2005+.</summary>
    public static bool SupportsCopyOnly(SqlServerVersion v) => v.Major >= 9;

    /// <summary>WITH CHECKSUM on BACKUP/RESTORE: SQL Server 2005+.</summary>
    public static bool SupportsBackupChecksum(SqlServerVersion v) => v.Major >= 9;

    /// <summary>sys.databases.replica_id (Availability Groups): SQL Server 2012+.</summary>
    public static bool SupportsAvailabilityGroups(SqlServerVersion v) => v.Major >= 11;

    /// <summary>msdb.dbo.backupset.key_algorithm / encryptor columns: SQL Server 2014+.</summary>
    public static bool HasBackupsetEncryptionColumns(SqlServerVersion v) => v.Major >= 12;

    /// <summary>SERVERPROPERTY('InstanceDefaultBackupPath'): SQL Server 2019+ (Data/Log path properties: 2012+).</summary>
    public static bool HasDefaultBackupPathProperty(SqlServerVersion v) => v.Major >= 15;

    /// <summary>Allowed values for ENCRYPTION (ALGORITHM = ...). Anything else is rejected (never concatenated into T-SQL).</summary>
    public static readonly IReadOnlySet<string> EncryptionAlgorithms =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AES_128", "AES_192", "AES_256", "TRIPLE_DES_3KEY" };
}
