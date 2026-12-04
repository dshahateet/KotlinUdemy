using System.Text;

namespace SkyNova.SqlServer.Internal;

/// <summary>
/// All T-SQL issued by the gateway. Values are always @parameters; the only text spliced into statements are
/// fixed keywords chosen by code (never user input) and, for BACKUP ENCRYPTION, a certificate name quoted with QUOTENAME semantics.
/// </summary>
internal static class SqlStatements
{
    public const string Ping = "SELECT 1;";

    public const string ServerInfo = """
        SELECT
            CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) AS ProductVersion,
            CAST(SERVERPROPERTY('ProductLevel')   AS nvarchar(128)) AS ProductLevel,
            CAST(SERVERPROPERTY('Edition')        AS nvarchar(128)) AS Edition,
            CAST(SERVERPROPERTY('EngineEdition')  AS int)           AS EngineEdition,
            CAST(SERVERPROPERTY('MachineName')    AS nvarchar(128)) AS MachineName,
            CAST(ISNULL(IS_SRVROLEMEMBER('sysadmin'), 0) AS int)    AS IsSysAdmin,
            CAST(ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE'), 0) AS int) AS HasViewServerState,
            (SELECT COUNT(*) FROM sys.databases WHERE database_id <> 2 AND source_database_id IS NULL) AS DatabaseCount,
            (SELECT COUNT(*) FROM sys.databases WHERE database_id > 4 AND state = 0 AND source_database_id IS NULL) AS OnlineUserDatabases,
            (SELECT COUNT(*) FROM sys.databases WHERE database_id > 4 AND state = 0 AND source_database_id IS NULL
                 AND HAS_PERMS_BY_NAME(name, 'DATABASE', 'BACKUP DATABASE') = 1) AS BackupableUserDatabases,
            CAST(ISNULL(HAS_PERMS_BY_NAME(N'master', 'DATABASE', 'BACKUP DATABASE'), 0) AS int) AS CanBackupMaster,
            (SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'backup compression default') AS BackupCompressionDefault;
        """;

    public const string ServiceInfo = """
        SELECT TOP (1) service_account, status_desc
        FROM sys.dm_server_services
        WHERE servicename LIKE N'SQL Server (%';
        """;

    public const string ProductVersion = "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128));";

    /// <summary>Databases (tempdb and snapshots excluded). {0} = AG column expression (version dependent), {1} = optional name filter.</summary>
    public const string DatabasesTemplate = """
        SELECT d.database_id, d.name, d.state_desc, d.recovery_model_desc, d.compatibility_level,
               d.is_read_only, d.is_encrypted, {0} AS is_in_ag,
               ISNULL(sz.data_bytes, 0) AS data_bytes, ISNULL(sz.log_bytes, 0) AS log_bytes
        FROM sys.databases AS d
        OUTER APPLY (
            SELECT SUM(CASE WHEN mf.type = 1 THEN 0 ELSE CAST(mf.size AS bigint) END) * 8192 AS data_bytes,
                   SUM(CASE WHEN mf.type = 1 THEN CAST(mf.size AS bigint) ELSE 0 END) * 8192 AS log_bytes
            FROM sys.master_files AS mf
            WHERE mf.database_id = d.database_id
        ) AS sz
        WHERE d.database_id <> 2 AND d.source_database_id IS NULL {1}
        ORDER BY d.name;
        """;

    /// <summary>Last backup times per database, converted to UTC with backupset.time_zone (15-minute units; 127 = unknown → current server offset).</summary>
    public const string LastBackupsTemplate = """
        DECLARE @offset int = DATEPART(TZOFFSET, SYSDATETIMEOFFSET());
        SELECT d.name,
               MAX(CASE WHEN bs.type = 'D' THEN DATEADD(MINUTE, -(CASE WHEN bs.time_zone = 127 THEN @offset ELSE bs.time_zone * 15 END), bs.backup_finish_date) END) AS last_full_utc,
               MAX(CASE WHEN bs.type = 'I' THEN DATEADD(MINUTE, -(CASE WHEN bs.time_zone = 127 THEN @offset ELSE bs.time_zone * 15 END), bs.backup_finish_date) END) AS last_diff_utc,
               MAX(CASE WHEN bs.type = 'L' THEN DATEADD(MINUTE, -(CASE WHEN bs.time_zone = 127 THEN @offset ELSE bs.time_zone * 15 END), bs.backup_finish_date) END) AS last_log_utc
        FROM sys.databases AS d
        JOIN msdb.dbo.backupset AS bs
          ON bs.database_name = d.name AND DATEDIFF(SECOND, d.create_date, bs.backup_start_date) >= 0 /* msdb dates are whole seconds */ AND bs.backup_finish_date IS NOT NULL
        WHERE d.database_id <> 2 {0}
        GROUP BY d.name;
        """;

    public const string DatabaseExists = "SELECT CASE WHEN DB_ID(@db) IS NULL THEN 0 ELSE 1 END;";

    public const string LastNonCopyOnlyFull = """
        DECLARE @offset int = DATEPART(TZOFFSET, SYSDATETIMEOFFSET());
        SELECT TOP (1) DATEADD(MINUTE, -(CASE WHEN bs.time_zone = 127 THEN @offset ELSE bs.time_zone * 15 END), bs.backup_finish_date)
        FROM msdb.dbo.backupset AS bs
        JOIN sys.databases AS d ON d.name = bs.database_name
        WHERE bs.database_name = @db AND bs.type = 'D' AND bs.is_copy_only = 0
          AND bs.backup_finish_date IS NOT NULL AND DATEDIFF(SECOND, d.create_date, bs.backup_start_date) >= 0 /* msdb dates are whole seconds */
        ORDER BY bs.backup_finish_date DESC, bs.backup_set_id DESC;
        """;

    public const string BackupPrecheck = """
        SELECT d.state_desc, d.recovery_model_desc, d.is_read_only,
               CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) AS ProductVersion,
               CAST(SERVERPROPERTY('EngineEdition')  AS int)           AS EngineEdition,
               CAST(SERVERPROPERTY('Edition')        AS nvarchar(128)) AS Edition,
               (SELECT mf.differential_base_lsn FROM sys.master_files AS mf WHERE mf.database_id = d.database_id AND mf.file_id = 1) AS differential_base_lsn
        FROM sys.databases AS d
        WHERE d.name = @db;
        """;

    /// <summary>The backupset row written by our BACKUP. {0} = encryption column expression (version dependent).</summary>
    public const string BackupSetTemplate = """
        DECLARE @offset int = DATEPART(TZOFFSET, SYSDATETIMEOFFSET());
        SELECT TOP (1) bs.position, bs.type, bs.first_lsn, bs.last_lsn, bs.checkpoint_lsn, bs.database_backup_lsn,
               bs.differential_base_lsn, bs.differential_base_guid, bs.backup_set_uuid, bs.family_guid,
               bs.backup_size, bs.compressed_backup_size, bs.has_backup_checksums, bs.is_copy_only, bs.recovery_model,
               bs.backup_start_date, bs.backup_finish_date,
               CASE WHEN bs.time_zone = 127 THEN @offset ELSE bs.time_zone * 15 END AS offset_minutes,
               {0} AS key_algorithm
        FROM msdb.dbo.backupset AS bs
        JOIN msdb.dbo.backupmediafamily AS mf ON mf.media_set_id = bs.media_set_id
        WHERE bs.database_name = @db AND mf.physical_device_name = @path
        ORDER BY bs.backup_finish_date DESC, bs.backup_set_id DESC;
        """;

    public const string ServerOffset = "SELECT DATEPART(TZOFFSET, SYSDATETIMEOFFSET());";

    public const string DefaultPaths = """
        SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath')   AS nvarchar(4000)) AS DataPath,
               CAST(SERVERPROPERTY('InstanceDefaultLogPath')    AS nvarchar(4000)) AS LogPath,
               CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(4000)) AS BackupPath;
        """;

    public const string VerifyOnlyTemplate = "RESTORE VERIFYONLY FROM DISK = @path WITH {0}STATS = 5;";
    public const string HeaderOnly = "RESTORE HEADERONLY FROM DISK = @path;";
    public const string FileListOnly = "RESTORE FILELISTONLY FROM DISK = @path;";

    public const string DatabaseState = """
        SELECT d.state_desc, d.is_read_only, CASE WHEN d.database_id <= 4 THEN 1 ELSE 0 END AS is_system,
               {0} AS is_in_ag
        FROM sys.databases AS d WHERE d.name = @db;
        """;

    public const string CheckDb = "DBCC CHECKDB (@db) WITH NO_INFOMSGS, ALL_ERRORMSGS;";

    /// <summary>Adds or updates the restore-test marker inside the target database (executed in its context through [db].sys.sp_executesql).</summary>
    public const string MarkRestoreTest = """
        DECLARE @proc nvarchar(300) = QUOTENAME(@db) + N'.sys.sp_executesql';
        IF @proc IS NULL THROW 50000, N'Invalid database name.', 1;
        EXEC @proc
            N'IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND major_id = 0 AND minor_id = 0 AND name = @n)
                  EXEC sys.sp_updateextendedproperty @name = @n, @value = @v;
              ELSE
                  EXEC sys.sp_addextendedproperty @name = @n, @value = @v;',
            N'@n sysname, @v sql_variant',
            @n = @marker, @v = @value;
        """;

    public const string ReadRestoreTestMarker = """
        DECLARE @proc nvarchar(300) = QUOTENAME(@db) + N'.sys.sp_executesql';
        IF @proc IS NULL THROW 50000, N'Invalid database name.', 1;
        DECLARE @v nvarchar(100);
        EXEC @proc
            N'SELECT @v = CAST(value AS nvarchar(100)) FROM sys.extended_properties WHERE class = 0 AND major_id = 0 AND minor_id = 0 AND name = @n;',
            N'@n sysname, @v nvarchar(100) OUTPUT',
            @n = @marker, @v = @v OUTPUT;
        SELECT @v;
        """;

    /// <summary>Only used by DropRestoreTestDatabaseAsync after all safety checks passed.</summary>
    public const string DropRestoreTestDatabase = """
        DECLARE @q nvarchar(258) = QUOTENAME(@db);
        IF @q IS NULL THROW 50000, N'Invalid database name.', 1;
        DECLARE @sql nvarchar(max) = N'ALTER DATABASE ' + @q + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE;';
        EXEC sys.sp_executesql @sql;
        SET @sql = N'DROP DATABASE ' + @q + N';';
        EXEC sys.sp_executesql @sql;
        """;

    public const string RestoreMultiUser = """
        DECLARE @q nvarchar(258) = QUOTENAME(@db);
        DECLARE @sql nvarchar(max) = N'ALTER DATABASE ' + @q + N' SET MULTI_USER;';
        IF DB_ID(@db) IS NOT NULL EXEC sys.sp_executesql @sql;
        """;

    /// <summary>BACKUP DATABASE/LOG @db TO DISK = @path WITH ... (all values parameterized).</summary>
    public static string Backup(
        bool log, bool differential, bool copyOnly, bool? compression, bool checksum,
        string? encryptionAlgorithm, string? quotedCertificate, bool maxTransferSize)
    {
        var sb = new StringBuilder();
        sb.Append(log ? "BACKUP LOG @db TO DISK = @path WITH " : "BACKUP DATABASE @db TO DISK = @path WITH ");
        if (differential) sb.Append("DIFFERENTIAL, ");
        if (copyOnly) sb.Append("COPY_ONLY, ");
        if (compression == true) sb.Append("COMPRESSION, ");
        else if (compression == false) sb.Append("NO_COMPRESSION, ");
        sb.Append(checksum ? "CHECKSUM, " : "NO_CHECKSUM, ");
        if (quotedCertificate is not null)
            sb.Append("ENCRYPTION (ALGORITHM = ").Append(encryptionAlgorithm).Append(", SERVER CERTIFICATE = ").Append(quotedCertificate).Append("), ");
        if (maxTransferSize) sb.Append("MAXTRANSFERSIZE = @maxTransferSize, ");
        sb.Append("NOINIT, NOFORMAT, NAME = @name, DESCRIPTION = @description, STATS = 1;");
        return sb.ToString();
    }

    /// <summary>RESTORE DATABASE/LOG @db FROM DISK = @path WITH [MOVE @lN TO @pN, ...] [REPLACE] [CHECKSUM] [STOPAT = @stopAt] {NORECOVERY|RECOVERY}, STATS = 5.</summary>
    public static string Restore(bool log, int moveCount, bool replace, bool checksum, bool stopAt, bool recovery)
    {
        var sb = new StringBuilder();
        sb.Append(log ? "RESTORE LOG @db FROM DISK = @path WITH " : "RESTORE DATABASE @db FROM DISK = @path WITH ");
        for (var i = 0; i < moveCount; i++) sb.Append("MOVE @l").Append(i).Append(" TO @p").Append(i).Append(", ");
        if (replace) sb.Append("REPLACE, ");
        if (checksum) sb.Append("CHECKSUM, ");
        if (stopAt) sb.Append("STOPAT = @stopAt, ");
        sb.Append(recovery ? "RECOVERY, " : "NORECOVERY, ");
        sb.Append("STATS = 5;");
        return sb.ToString();
    }
}
