using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.SqlServer.Internal;

namespace SkyNova.SqlServer;

/// <summary>
/// SQL Server access for backup, verification, restore and restore testing.
/// Safety: never uses xp_cmdshell or sp_configure, never changes recovery models, never overwrites a database unless
/// <see cref="SqlRestoreRequest.AllowReplaceExisting"/> is set, and only drops databases created by the restore-test path.
/// All identifiers and values are passed as parameters (BACKUP/RESTORE/DBCC accept @variables) or quoted with QUOTENAME.
/// </summary>
public sealed class SqlServerGateway : ISqlServerGateway
{
    /// <summary>Required name prefix of every restore-test database.</summary>
    public const string RestoreTestPrefix = "SkyNovaRT_";
    /// <summary>Database-level extended property set by <see cref="MarkRestoreTestDatabaseAsync"/>.</summary>
    public const string RestoreTestMarkerName = "SkyNova.RestoreTest";
    public const string RestoreTestMarkerValue = "1";

    private const int MetadataTimeoutSeconds = 120;

    private readonly SqlConnectionFactory _factory;
    private readonly ILogger<SqlServerGateway> _logger;

    public SqlServerGateway(SqlConnectionFactory factory, ILogger<SqlServerGateway> logger)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // =====================================================================================================
    // Connection test
    // =====================================================================================================

    /// <inheritdoc />
    public Task<ConnectionTestResult> TestConnectionAsync(SqlServerRegistration server, CancellationToken ct) =>
        TestConnectionCoreAsync(server, usePlaintextPassword: false, plaintextPassword: null, ct);

    /// <summary>
    /// Tests a connection with an explicit plaintext password (server editor, before the password is saved).
    /// The password is used for this call only and never logged.
    /// </summary>
    public Task<ConnectionTestResult> TestConnectionAsync(SqlServerRegistration server, string? plaintextPassword, CancellationToken ct) =>
        TestConnectionCoreAsync(server, usePlaintextPassword: true, plaintextPassword, ct);

    private async Task<ConnectionTestResult> TestConnectionCoreAsync(SqlServerRegistration server, bool usePlaintextPassword, string? plaintextPassword, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        var started = DateTimeOffset.UtcNow;
        try
        {
            var builder = usePlaintextPassword ? _factory.Build(server, plaintextPassword) : await _factory.BuildAsync(server, ct).ConfigureAwait(false);
            // A non-pooled connection: real latency, and no cached pool error ("blocking period") after the operator fixes a setting.
            builder.Pooling = false;

            var sw = Stopwatch.StartNew();
            await using var conn = await SqlConnectionFactory.OpenAsync(builder, ct).ConfigureAwait(false);
            await using (var ping = Command(conn, SqlStatements.Ping, 30))
                await ping.ExecuteScalarAsync(ct).ConfigureAwait(false);
            sw.Stop();

            var snapshot = new ServerSnapshot
            {
                ServerId = server.Id,
                Status = ServerStatus.Online,
                LatencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                CheckedUtc = DateTimeOffset.UtcNow,
                LastSuccessfulConnectionUtc = DateTimeOffset.UtcNow,
                SupportsCopyOnly = true,
            };

            await using (var cmd = Command(conn, SqlStatements.ServerInfo, 30))
            await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var r = new RowReader(reader);
                    snapshot.ProductVersion = r.String("ProductVersion");
                    snapshot.ProductLevel = r.String("ProductLevel");
                    snapshot.Edition = r.String("Edition");
                    snapshot.EngineEdition = r.Int("EngineEdition") ?? 0;
                    snapshot.MachineName = r.String("MachineName");
                    snapshot.IsSysAdmin = r.Int("IsSysAdmin") == 1;
                    snapshot.HasViewServerState = r.Int("HasViewServerState") == 1;
                    snapshot.DatabaseCount = r.Int("DatabaseCount") ?? 0;
                    var onlineUser = r.Int("OnlineUserDatabases") ?? 0;
                    var backupable = r.Int("BackupableUserDatabases") ?? 0;
                    var canMaster = r.Int("CanBackupMaster") == 1;
                    // Meaningful = can back up every online user database (or master when there are none); sysadmin always can.
                    snapshot.HasBackupPermission = snapshot.IsSysAdmin || (onlineUser > 0 ? backupable == onlineUser : canMaster);
                    snapshot.DefaultBackupCompression = r.Int("BackupCompressionDefault") switch { 1 => "On", 0 => "Off", _ => null };

                    var version = SqlServerVersion.Parse(snapshot.ProductVersion);
                    snapshot.MajorVersion = version.Major;
                    snapshot.SupportsNativeCompression = SqlServerCapabilities.SupportsNativeCompression(version, snapshot.EngineEdition, snapshot.Edition);
                    snapshot.SupportsBackupEncryption = SqlServerCapabilities.SupportsBackupEncryption(version, snapshot.EngineEdition, snapshot.Edition);
                    snapshot.SupportsCopyOnly = SqlServerCapabilities.SupportsCopyOnly(version);
                    if (!snapshot.HasBackupPermission)
                        snapshot.LastError = onlineUser > 0
                            ? $"The login can back up {backupable} of {onlineUser} online user databases (BACKUP DATABASE permission / db_backupoperator missing on the others)."
                            : "The login has no BACKUP DATABASE permission.";
                }
            }

            if (snapshot.HasViewServerState)
            {
                try
                {
                    await using var svc = Command(conn, SqlStatements.ServiceInfo, 30);
                    await using var reader = await svc.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    if (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var r = new RowReader(reader);
                        snapshot.ServiceAccount = r.String("service_account");
                        snapshot.ServiceStatus = r.String("status_desc");
                    }
                }
                catch (SqlException ex)
                {
                    _logger.LogDebug("sys.dm_server_services not readable on {Server}: {Error}", server.DisplayName, ex.Message);
                }
            }

            _logger.LogInformation("Connection test to {Server} ({DataSource}) succeeded in {Latency} ms: {Version} {Edition}",
                server.DisplayName, server.DataSource, snapshot.LatencyMs, snapshot.ProductVersion, snapshot.Edition);
            return new ConnectionTestResult { Success = true, Snapshot = snapshot };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var diagnosis = await SqlErrorDiagnoser.DiagnoseAsync(ex, server, ct).ConfigureAwait(false);
            _logger.LogWarning("Connection test to {Server} ({DataSource}) failed: {Category}: {Message}",
                server.DisplayName, server.DataSource, diagnosis.Category, diagnosis.Message);
            var offline = DiagnosisCategories.IsConnectivity(diagnosis.Category) || diagnosis.Category == DiagnosisCategories.Certificate;
            return new ConnectionTestResult
            {
                Success = false,
                Diagnosis = diagnosis,
                Snapshot = new ServerSnapshot
                {
                    ServerId = server.Id,
                    Status = offline ? ServerStatus.Offline : ServerStatus.Degraded,
                    CheckedUtc = started,
                    LastError = diagnosis.Message,
                },
            };
        }
    }

    // =====================================================================================================
    // Discovery
    // =====================================================================================================

    /// <inheritdoc />
    public Task<IReadOnlyList<DatabaseInfo>> GetDatabasesAsync(SqlServerRegistration server, CancellationToken ct) =>
        RunAsync(server, "Database discovery", conn => QueryDatabasesAsync(conn, server, null, ct), ct);

    /// <inheritdoc />
    public async Task<DatabaseInfo?> GetDatabaseAsync(SqlServerRegistration server, string database, CancellationToken ct)
    {
        SqlNames.ValidateSysname(database, nameof(database));
        var list = await RunAsync(server, "Database discovery", conn => QueryDatabasesAsync(conn, server, database, ct), ct).ConfigureAwait(false);
        return list.Count > 0 ? list[0] : null;
    }

    private async Task<IReadOnlyList<DatabaseInfo>> QueryDatabasesAsync(SqlConnection conn, SqlServerRegistration server, string? only, CancellationToken ct)
    {
        var version = await GetVersionAsync(conn, ct).ConfigureAwait(false);
        var agExpr = SqlServerCapabilities.SupportsAvailabilityGroups(version) ? "CASE WHEN d.replica_id IS NULL THEN 0 ELSE 1 END" : "0";
        var filter = only is null ? "" : "AND d.name = @db";
        var result = new List<DatabaseInfo>();
        var now = DateTimeOffset.UtcNow;

        await using (var cmd = Command(conn, string.Format(CultureInfo.InvariantCulture, SqlStatements.DatabasesTemplate, agExpr, filter), MetadataTimeoutSeconds))
        {
            if (only is not null) cmd.Parameters.Add(Sp.Name("@db", only));
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var r = new RowReader(reader);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = r.Int("database_id") ?? 0;
                result.Add(new DatabaseInfo
                {
                    ServerId = server.Id,
                    DatabaseId = id,
                    Name = r.String("name") ?? "",
                    State = r.String("state_desc") ?? "UNKNOWN",
                    RecoveryModel = r.String("recovery_model_desc") ?? "",
                    CompatibilityLevel = r.Int("compatibility_level") ?? 0,
                    IsReadOnly = r.Bool("is_read_only") ?? false,
                    HasEncryptionKeyTde = r.Bool("is_encrypted") ?? false,
                    IsInAvailabilityGroup = r.Int("is_in_ag") == 1,
                    IsSystem = id <= 4,
                    DataSizeBytes = r.Long("data_bytes") ?? 0,
                    LogSizeBytes = r.Long("log_bytes") ?? 0,
                    UsedDataBytes = 0, // not available server-wide without switching database context
                    DiscoveredUtc = now,
                    ExistsOnServer = true,
                });
            }
        }

        // Backup history is optional (msdb access may be denied for least-privilege logins).
        try
        {
            await using var hist = Command(conn, string.Format(CultureInfo.InvariantCulture, SqlStatements.LastBackupsTemplate, filter), MetadataTimeoutSeconds);
            if (only is not null) hist.Parameters.Add(Sp.Name("@db", only));
            await using var reader = await hist.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var r = new RowReader(reader);
            var byName = result.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!byName.TryGetValue(r.String("name") ?? "", out var db)) continue;
                db.LastFullBackupUtc = AsUtc(r.DateTime("last_full_utc"));
                db.LastDiffBackupUtc = AsUtc(r.DateTime("last_diff_utc"));
                db.LastLogBackupUtc = AsUtc(r.DateTime("last_log_utc"));
            }
        }
        catch (SqlException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Backup history (msdb) is not readable on {Server}: {Error}", server.DisplayName, ex.Message);
        }
        return result;
    }

    /// <inheritdoc />
    public Task<bool> DatabaseExistsAsync(SqlServerRegistration server, string database, CancellationToken ct)
    {
        SqlNames.ValidateSysname(database, nameof(database));
        return RunAsync(server, "Database lookup", conn => ExistsAsync(conn, database, ct), ct);
    }

    private static async Task<bool> ExistsAsync(SqlConnection conn, string database, CancellationToken ct)
    {
        await using var cmd = Command(conn, SqlStatements.DatabaseExists, MetadataTimeoutSeconds);
        cmd.Parameters.Add(Sp.Name("@db", database));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
    }

    /// <inheritdoc />
    public Task<DateTimeOffset?> GetLastNonCopyOnlyFullAsync(SqlServerRegistration server, string database, CancellationToken ct)
    {
        SqlNames.ValidateSysname(database, nameof(database));
        return RunAsync(server, "Backup history lookup", conn => LastNonCopyOnlyFullAsync(conn, database, ct), ct);
    }

    private static async Task<DateTimeOffset?> LastNonCopyOnlyFullAsync(SqlConnection conn, string database, CancellationToken ct)
    {
        await using var cmd = Command(conn, SqlStatements.LastNonCopyOnlyFull, MetadataTimeoutSeconds);
        cmd.Parameters.Add(Sp.Name("@db", database));
        var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is DateTime dt ? AsUtc(dt) : null;
    }

    /// <inheritdoc />
    public Task<(string? DataFolder, string? LogFolder, string? BackupFolder)> GetDefaultPathsAsync(SqlServerRegistration server, CancellationToken ct) =>
        RunAsync(server, "Default path lookup", conn => DefaultPathsAsync(conn, ct), ct);

    private static async Task<(string? DataFolder, string? LogFolder, string? BackupFolder)> DefaultPathsAsync(SqlConnection conn, CancellationToken ct)
    {
        await using var cmd = Command(conn, SqlStatements.DefaultPaths, MetadataTimeoutSeconds);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return (null, null, null);
        var r = new RowReader(reader);
        static string? N(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
        return (N(r.String("DataPath")), N(r.String("LogPath")), N(r.String("BackupPath")));
    }

    // =====================================================================================================
    // Backup
    // =====================================================================================================

    /// <inheritdoc />
    public async Task<SqlBackupResult> BackupAsync(SqlServerRegistration server, SqlBackupRequest request, IProgress<SqlProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(request);
        ValidateBackupRequest(request);

        return await RunAsync(server, $"{request.BackupType} backup of [{request.DatabaseName}]", async conn =>
        {
            // ---- pre-checks (read-only) ----
            string state, recoveryModel, edition;
            SqlServerVersion version;
            int engineEdition;
            decimal? differentialBaseLsn;
            await using (var pre = Command(conn, SqlStatements.BackupPrecheck, MetadataTimeoutSeconds))
            {
                pre.Parameters.Add(Sp.Name("@db", request.DatabaseName));
                await using var reader = await pre.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    throw new SqlOperationRefusedException($"Database '{request.DatabaseName}' does not exist on {server.DisplayName}.");
                var r = new RowReader(reader);
                state = r.String("state_desc") ?? "";
                recoveryModel = r.String("recovery_model_desc") ?? "";
                version = SqlServerVersion.Parse(r.String("ProductVersion"));
                engineEdition = r.Int("EngineEdition") ?? 0;
                edition = r.String("Edition") ?? "";
                differentialBaseLsn = r.Decimal("differential_base_lsn");
            }

            if (!string.Equals(state, "ONLINE", StringComparison.OrdinalIgnoreCase))
                throw new SqlOperationRefusedException($"Database '{request.DatabaseName}' is {state}; only ONLINE databases can be backed up.");

            if (request.BackupType == BackupType.Log && string.Equals(recoveryModel, "SIMPLE", StringComparison.OrdinalIgnoreCase))
                throw new SqlOperationRefusedException(
                    $"Database '{request.DatabaseName}' uses the SIMPLE recovery model, so transaction log backups are not possible. " +
                    "Use full/differential backups, or ask the DBA to switch it to FULL recovery (SkyNova never changes recovery models).");

            if (request.BackupType != BackupType.Full && string.Equals(request.DatabaseName, "master", StringComparison.OrdinalIgnoreCase))
                throw new SqlOperationRefusedException("Only full backups are supported for the master database.");

            if (request.BackupType == BackupType.Differential)
            {
                var lastFull = await LastNonCopyOnlyFullAsync(conn, request.DatabaseName, ct).ConfigureAwait(false);
                if (lastFull is null || differentialBaseLsn is null)
                    throw new SqlOperationRefusedException(
                        $"A differential backup of '{request.DatabaseName}' requires a previous full, non copy-only backup as its base, and none exists. " +
                        "Run a full backup (without COPY_ONLY) first.");
            }

            // ---- options ----
            var compressionSupported = SqlServerCapabilities.SupportsNativeCompression(version, engineEdition, edition);
            bool? compression = compressionSupported ? request.Compression : null;
            if (request.Compression && !compressionSupported)
                _logger.LogInformation("Native backup compression is not supported by {Edition} {Version}; backing up [{Database}] without COMPRESSION.",
                    edition, version, request.DatabaseName);

            string? quotedCert = null;
            string? algorithm = null;
            if (!string.IsNullOrWhiteSpace(request.EncryptionCertificate))
            {
                if (!SqlServerCapabilities.SupportsBackupEncryption(version, engineEdition, edition))
                    throw new SqlOperationRefusedException($"Backup encryption is not supported by {edition} {version}; the backup was not started (it would otherwise be unencrypted).");
                quotedCert = SqlNames.QuoteName(request.EncryptionCertificate!.Trim());
                algorithm = request.EncryptionAlgorithm.Trim().ToUpperInvariant();
            }

            var sql = SqlStatements.Backup(
                log: request.BackupType == BackupType.Log,
                differential: request.BackupType == BackupType.Differential,
                copyOnly: request.CopyOnly,
                compression: compression,
                checksum: request.Checksum,
                encryptionAlgorithm: algorithm,
                quotedCertificate: quotedCert,
                maxTransferSize: request.MaxTransferSize > 0);

            var setName = Truncate($"SkyNova {request.BackupType} {request.DatabaseName}", 128);
            await using (var cmd = Command(conn, sql, CommandTimeout(server)))
            {
                cmd.Parameters.Add(Sp.Name("@db", request.DatabaseName));
                cmd.Parameters.Add(Sp.Path("@path", request.ServerSidePath));
                cmd.Parameters.Add(Sp.Text("@name", setName, 128));
                cmd.Parameters.Add(Sp.Text("@description", Truncate(request.Description ?? "SkyNova Backup Center", 255), 255));
                if (request.MaxTransferSize > 0) cmd.Parameters.Add(Sp.Int("@maxTransferSize", request.MaxTransferSize));

                _logger.LogInformation("Starting {Type} backup of [{Database}] on {Server} to {Path} (copy-only: {CopyOnly}, compression: {Compression}, checksum: {Checksum}, encrypted: {Encrypted})",
                    request.BackupType, request.DatabaseName, server.DisplayName, request.ServerSidePath, request.CopyOnly, compression, request.Checksum, quotedCert is not null);
                await ExecuteWithProgressAsync(conn, cmd, progress, null, ct).ConfigureAwait(false);
            }

            var result = await ReadBackupResultAsync(conn, version, request, compression == true, ct).ConfigureAwait(false);
            progress?.Report(new SqlProgress(100, "Backup completed."));
            _logger.LogInformation("{Type} backup of [{Database}] completed: {Size} bytes ({Compressed} compressed), LSN {First}-{Last}",
                request.BackupType, request.DatabaseName, result.UncompressedSize, result.CompressedSize, result.FirstLsn, result.LastLsn);
            return result;
        }, ct).ConfigureAwait(false);
    }

    private static void ValidateBackupRequest(SqlBackupRequest request)
    {
        SqlNames.ValidateSysname(request.DatabaseName, nameof(request.DatabaseName));
        SqlNames.ValidatePath(request.ServerSidePath, nameof(request.ServerSidePath));
        if (!request.ServerSidePath.EndsWith(".bak.part", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The backup target must be a new '.bak.part' file (it is renamed after success).", nameof(request));
        if (string.Equals(request.DatabaseName, "tempdb", StringComparison.OrdinalIgnoreCase))
            throw new SqlOperationRefusedException("tempdb cannot be backed up.");
        if (request.CopyOnly && request.BackupType == BackupType.Differential)
            throw new ArgumentException("COPY_ONLY cannot be combined with a differential backup (SQL Server ignores it); use a full copy-only backup instead.", nameof(request));
        if (request.MaxTransferSize != 0 && (request.MaxTransferSize < 65536 || request.MaxTransferSize > 4194304 || request.MaxTransferSize % 65536 != 0))
            throw new ArgumentException("MaxTransferSize must be a multiple of 64 KB between 65536 and 4194304 bytes (or 0 for the default).", nameof(request));
        if (!string.IsNullOrWhiteSpace(request.EncryptionCertificate))
        {
            SqlNames.ValidateSysname(request.EncryptionCertificate.Trim(), nameof(request.EncryptionCertificate));
            if (!SqlServerCapabilities.EncryptionAlgorithms.Contains(request.EncryptionAlgorithm?.Trim() ?? ""))
                throw new ArgumentException($"Unsupported backup encryption algorithm '{request.EncryptionAlgorithm}'.", nameof(request));
        }
    }

    private async Task<SqlBackupResult> ReadBackupResultAsync(SqlConnection conn, SqlServerVersion version, SqlBackupRequest request, bool compressed, CancellationToken ct)
    {
        var keyExpr = SqlServerCapabilities.HasBackupsetEncryptionColumns(version) ? "bs.key_algorithm" : "CAST(NULL AS nvarchar(32))";
        await using (var cmd = Command(conn, string.Format(CultureInfo.InvariantCulture, SqlStatements.BackupSetTemplate, keyExpr), MetadataTimeoutSeconds))
        {
            cmd.Parameters.Add(Sp.Name("@db", request.DatabaseName));
            cmd.Parameters.Add(Sp.Path("@path", request.ServerSidePath));
            try
            {
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var r = new RowReader(reader);
                    var position = r.Int("position") ?? 1;
                    if (position > 1)
                        throw new SqlGatewayException(
                            $"The backup file '{request.ServerSidePath}' already existed; SQL Server appended backup set #{position} to it. Treat this backup as failed and use a new file name.",
                            new DiagnosisResult { Category = DiagnosisCategories.BackupDevice, Message = "The backup target file already existed." },
                            new InvalidOperationException("Backup set position > 1."));
                    var offset = TimeSpan.FromMinutes(r.Int("offset_minutes") ?? 0);
                    return new SqlBackupResult
                    {
                        FirstLsn = r.Decimal("first_lsn"),
                        LastLsn = r.Decimal("last_lsn"),
                        CheckpointLsn = r.Decimal("checkpoint_lsn"),
                        DatabaseBackupLsn = r.Decimal("database_backup_lsn"),
                        DifferentialBaseLsn = r.Decimal("differential_base_lsn"),
                        DifferentialBaseGuid = r.Guid("differential_base_guid"),
                        BackupSetGuid = r.Guid("backup_set_uuid"),
                        FamilyGuid = r.Guid("family_guid"),
                        UncompressedSize = r.Long("backup_size"),
                        CompressedSize = r.Long("compressed_backup_size") ?? r.Long("backup_size"),
                        StartUtc = ToUtc(r.DateTime("backup_start_date"), offset),
                        EndUtc = ToUtc(r.DateTime("backup_finish_date"), offset),
                        RecoveryModel = r.String("recovery_model"),
                        HasChecksum = r.Bool("has_backup_checksums") ?? false,
                        Compressed = compressed,
                        Encrypted = !string.IsNullOrEmpty(r.String("key_algorithm")),
                    };
                }
            }
            catch (SqlException ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("msdb backup history not readable ({Error}); reading the backup header instead.", ex.Message);
            }
        }

        // Fallback: the backup file itself (msdb history disabled, purged or not readable).
        var headers = await ReadHeadersAsync(conn, request.ServerSidePath, ct).ConfigureAwait(false);
        if (headers.Count != 1)
            throw new SqlGatewayException(
                $"The backup file '{request.ServerSidePath}' contains {headers.Count} backup sets; expected exactly one.",
                new DiagnosisResult { Category = DiagnosisCategories.BackupDevice, Message = "Unexpected number of backup sets in the new backup file." },
                new InvalidOperationException("Unexpected backup set count."));
        var h = headers[0];
        var serverOffset = await ServerOffsetAsync(conn, ct).ConfigureAwait(false);
        return new SqlBackupResult
        {
            FirstLsn = h.FirstLsn,
            LastLsn = h.LastLsn,
            CheckpointLsn = h.CheckpointLsn,
            DatabaseBackupLsn = h.DatabaseBackupLsn,
            DifferentialBaseLsn = h.DifferentialBaseLsn,
            DifferentialBaseGuid = h.DifferentialBaseGuid,
            BackupSetGuid = h.BackupSetGuid,
            FamilyGuid = h.FamilyGuid,
            UncompressedSize = h.BackupSize,
            CompressedSize = h.CompressedBackupSize ?? h.BackupSize,
            StartUtc = ToUtc(h.BackupStartDate, serverOffset),
            EndUtc = ToUtc(h.BackupFinishDate, serverOffset),
            RecoveryModel = h.RecoveryModel,
            HasChecksum = h.HasBackupChecksums,
            Compressed = compressed,
            Encrypted = h.IsEncrypted,
        };
    }

    private static async Task<TimeSpan> ServerOffsetAsync(SqlConnection conn, CancellationToken ct)
    {
        await using var cmd = Command(conn, SqlStatements.ServerOffset, MetadataTimeoutSeconds);
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return TimeSpan.FromMinutes(Convert.ToInt32(v, CultureInfo.InvariantCulture));
    }

    // =====================================================================================================
    // Verify / header / file list
    // =====================================================================================================

    /// <inheritdoc />
    public Task VerifyBackupAsync(SqlServerRegistration server, string serverSidePath, bool checksum, IProgress<SqlProgress>? progress, CancellationToken ct)
    {
        SqlNames.ValidatePath(serverSidePath, nameof(serverSidePath));
        return RunAsync(server, "RESTORE VERIFYONLY", async conn =>
        {
            var sql = string.Format(CultureInfo.InvariantCulture, SqlStatements.VerifyOnlyTemplate, checksum ? "CHECKSUM, " : "");
            await using var cmd = Command(conn, sql, CommandTimeout(server));
            cmd.Parameters.Add(Sp.Path("@path", serverSidePath));
            await ExecuteWithProgressAsync(conn, cmd, progress, null, ct).ConfigureAwait(false);
            progress?.Report(new SqlProgress(100, "Verification completed."));
            _logger.LogInformation("RESTORE VERIFYONLY succeeded for {Path} on {Server} (checksum: {Checksum})", serverSidePath, server.DisplayName, checksum);
            return true;
        }, ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<BackupHeader>> ReadHeaderAsync(SqlServerRegistration server, string serverSidePath, CancellationToken ct)
    {
        SqlNames.ValidatePath(serverSidePath, nameof(serverSidePath));
        return RunAsync(server, "RESTORE HEADERONLY", conn => ReadHeadersAsync(conn, serverSidePath, ct), ct);
    }

    private static async Task<IReadOnlyList<BackupHeader>> ReadHeadersAsync(SqlConnection conn, string path, CancellationToken ct)
    {
        var list = new List<BackupHeader>();
        await using var cmd = Command(conn, SqlStatements.HeaderOnly, MetadataTimeoutSeconds);
        cmd.Parameters.Add(Sp.Path("@path", path));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var r = new RowReader(reader);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new BackupHeader
            {
                DatabaseName = r.String("DatabaseName") ?? "",
                ServerName = r.String("ServerName") ?? "",
                BackupTypeCode = r.Int("BackupType") ?? 0,
                IsCopyOnly = r.Bool("IsCopyOnly") ?? false,
                FirstLsn = r.Decimal("FirstLSN") ?? 0,
                LastLsn = r.Decimal("LastLSN") ?? 0,
                CheckpointLsn = r.Decimal("CheckpointLSN") ?? 0,
                DatabaseBackupLsn = r.Decimal("DatabaseBackupLSN") ?? 0,
                DifferentialBaseLsn = r.Decimal("DifferentialBaseLSN"),
                DifferentialBaseGuid = r.Guid("DifferentialBaseGUID"),
                BackupSetGuid = r.Guid("BackupSetGUID"),
                FamilyGuid = r.Guid("FamilyGUID"),
                BackupStartDate = r.DateTime("BackupStartDate") ?? default,
                BackupFinishDate = r.DateTime("BackupFinishDate") ?? default,
                BackupSize = r.Long("BackupSize") ?? 0,
                CompressedBackupSize = r.Long("CompressedBackupSize"),
                HasBackupChecksums = r.Bool("HasBackupChecksums") ?? false,
                RecoveryModel = r.String("RecoveryModel"),
                SoftwareVersionMajor = r.Int("SoftwareVersionMajor") ?? 0,
                DatabaseVersion = r.Int("DatabaseVersion") ?? 0,
                Collation = r.String("Collation"),
                IsEncrypted = !string.IsNullOrEmpty(r.String("KeyAlgorithm")) || !string.IsNullOrEmpty(r.String("EncryptorThumbprint")),
            });
        }
        return list;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<BackupFileEntry>> ReadFileListAsync(SqlServerRegistration server, string serverSidePath, CancellationToken ct)
    {
        SqlNames.ValidatePath(serverSidePath, nameof(serverSidePath));
        return RunAsync(server, "RESTORE FILELISTONLY", conn => ReadFileListCoreAsync(conn, serverSidePath, ct), ct);
    }

    private static async Task<IReadOnlyList<BackupFileEntry>> ReadFileListCoreAsync(SqlConnection conn, string path, CancellationToken ct)
    {
        var list = new List<BackupFileEntry>();
        await using var cmd = Command(conn, SqlStatements.FileListOnly, MetadataTimeoutSeconds);
        cmd.Parameters.Add(Sp.Path("@path", path));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var r = new RowReader(reader);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new BackupFileEntry
            {
                LogicalName = r.String("LogicalName") ?? "",
                PhysicalName = r.String("PhysicalName") ?? "",
                Type = (r.String("Type") ?? "D").Trim(),
                SizeBytes = r.Long("Size") ?? 0,
                FileGroupName = r.String("FileGroupName"),
            });
        }
        return list;
    }

    // =====================================================================================================
    // Restore
    // =====================================================================================================

    /// <inheritdoc />
    public async Task RestoreAsync(SqlServerRegistration server, SqlRestoreRequest request, IProgress<SqlProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(request);
        SqlNames.ValidateSysname(request.TargetDatabaseName, nameof(request.TargetDatabaseName));
        if (SqlNames.SystemDatabases.Contains(request.TargetDatabaseName.Trim()))
            throw new SqlOperationRefusedException($"Restoring over the system database '{request.TargetDatabaseName}' is not allowed.");
        if (request.ServerSidePaths is null || request.ServerSidePaths.Count == 0)
            throw new ArgumentException("At least one backup file is required.", nameof(request));
        foreach (var p in request.ServerSidePaths) SqlNames.ValidatePath(p, nameof(request.ServerSidePaths));

        var target = request.TargetDatabaseName;
        await RunAsync(server, $"Restore of [{target}]", async conn =>
        {
            // ---- safety: existing target ----
            var version = await GetVersionAsync(conn, ct).ConfigureAwait(false);
            var existing = await DatabaseStateAsync(conn, version, target, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                if (!request.AllowReplaceExisting)
                    throw new SqlOperationRefusedException(
                        $"Database '{target}' already exists on {server.DisplayName}. Restore to a new database name, or complete the overwrite approval flow.");
                if (existing.Value.IsSystem)
                    throw new SqlOperationRefusedException($"'{target}' is a system database and cannot be replaced.");
                if (existing.Value.IsInAg)
                    throw new SqlOperationRefusedException($"'{target}' is part of an Availability Group and cannot be replaced by SkyNova.");
            }

            // ---- inspect the chain ----
            var headers = new List<BackupHeader>(request.ServerSidePaths.Count);
            foreach (var path in request.ServerSidePaths)
            {
                var h = await ReadHeadersAsync(conn, path, ct).ConfigureAwait(false);
                if (h.Count != 1)
                    throw new SqlOperationRefusedException($"'{path}' contains {h.Count} backup sets; SkyNova backup files contain exactly one.");
                headers.Add(h[0]);
            }
            if (headers[0].BackupType != BackupType.Full)
                throw new SqlOperationRefusedException("The first file of a restore sequence must be a full database backup.");
            if (headers.Skip(1).Any(h => h.BackupType == BackupType.Full))
                throw new SqlOperationRefusedException("Only the first file of a restore sequence may be a full backup.");
            var family = headers[0].FamilyGuid;
            if (family is not null && headers.Any(h => h.FamilyGuid is not null && h.FamilyGuid != family))
                throw new SqlOperationRefusedException("The backup files belong to different databases (FamilyGUID mismatch).");

            // ---- file moves ----
            var files = await ReadFileListCoreAsync(conn, request.ServerSidePaths[0], ct).ConfigureAwait(false);
            var defaults = await DefaultPathsAsync(conn, ct).ConfigureAwait(false);
            var dataFolder = FirstNonEmpty(request.DataFolder, server.IsRestoreTestServer ? server.RestoreTestDataFolder : null, defaults.DataFolder)
                ?? throw new SqlOperationRefusedException("No data folder was given and the server reports no default data path.");
            var logFolder = FirstNonEmpty(request.LogFolder, request.DataFolder,
                server.IsRestoreTestServer ? server.RestoreTestLogFolder : null,
                server.IsRestoreTestServer ? server.RestoreTestDataFolder : null,
                defaults.LogFolder, dataFolder)!;
            var moves = RestoreFilePlanner.Plan(target, files, request.FileMoves ?? Array.Empty<BackupFileEntry>(), dataFolder, logFolder);

            var replace = existing is not null && request.AllowReplaceExisting;
            if (replace)
                _logger.LogWarning("Restore will REPLACE existing database [{Database}] on {Server} (overwrite approved).", target, server.DisplayName);

            // ---- execute the sequence ----
            for (var i = 0; i < request.ServerSidePaths.Count; i++)
            {
                var path = request.ServerSidePaths[i];
                var header = headers[i];
                var isLog = header.BackupType == BackupType.Log;
                var isLast = i == request.ServerSidePaths.Count - 1;
                var recovery = isLast && !request.LeaveRestoring;
                var useChecksum = request.Checksum && header.HasBackupChecksums;
                if (request.Checksum && !header.HasBackupChecksums)
                    _logger.LogWarning("Backup {Path} has no checksums; restoring it without CHECKSUM.", path);
                var stopAt = isLog && request.StopAt is not null;
                var moveCount = i == 0 ? moves.Count : 0;

                var sql = SqlStatements.Restore(isLog, moveCount, replace && i == 0, useChecksum, stopAt, recovery);
                await using var cmd = Command(conn, sql, CommandTimeout(server));
                cmd.Parameters.Add(Sp.Name("@db", target));
                cmd.Parameters.Add(Sp.Path("@path", path));
                for (var m = 0; m < moveCount; m++)
                {
                    cmd.Parameters.Add(Sp.Name($"@l{m}", moves[m].LogicalName));
                    cmd.Parameters.Add(Sp.Path($"@p{m}", moves[m].PhysicalName));
                }
                if (stopAt) cmd.Parameters.Add(Sp.DateTime2("@stopAt", request.StopAt!.Value));

                var step = i;
                var steps = request.ServerSidePaths.Count;
                var stepProgress = progress is null ? null : new InlineProgress(p =>
                    progress.Report(new SqlProgress((step * 100.0 + p.Percent) / steps, p.Message)));
                _logger.LogInformation("Restore step {Step}/{Steps} for [{Database}]: {Kind} from {Path} ({Recovery})",
                    i + 1, steps, target, isLog ? "LOG" : "DATABASE", path, recovery ? "RECOVERY" : "NORECOVERY");
                await ExecuteWithProgressAsync(conn, cmd, stepProgress, null, ct).ConfigureAwait(false);
            }
            progress?.Report(new SqlProgress(100, "Restore completed."));
            return true;
        }, ct).ConfigureAwait(false);
    }

    private readonly record struct DbState(string State, bool IsReadOnly, bool IsSystem, bool IsInAg);

    private static async Task<DbState?> DatabaseStateAsync(SqlConnection conn, SqlServerVersion version, string database, CancellationToken ct)
    {
        var agExpr = SqlServerCapabilities.SupportsAvailabilityGroups(version) ? "CASE WHEN d.replica_id IS NULL THEN 0 ELSE 1 END" : "0";
        await using var cmd = Command(conn, string.Format(CultureInfo.InvariantCulture, SqlStatements.DatabaseState, agExpr), MetadataTimeoutSeconds);
        cmd.Parameters.Add(Sp.Name("@db", database));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
        var r = new RowReader(reader);
        return new DbState(r.String("state_desc") ?? "", r.Bool("is_read_only") ?? false, r.Int("is_system") == 1, r.Int("is_in_ag") == 1);
    }

    // =====================================================================================================
    // DBCC CHECKDB
    // =====================================================================================================

    /// <summary>
    /// Runs DBCC CHECKDB (NO_INFOMSGS, ALL_ERRORMSGS). Returns a summary starting with "OK:" when no errors were found,
    /// or "FAILED:" followed by the reported errors. Infrastructure failures (connection, permission, missing database) throw.
    /// </summary>
    public Task<string> RunCheckDbAsync(SqlServerRegistration server, string database, CancellationToken ct)
    {
        SqlNames.ValidateSysname(database, nameof(database));
        return RunAsync(server, $"DBCC CHECKDB [{database}]", async conn =>
        {
            if (!await ExistsAsync(conn, database, ct).ConfigureAwait(false))
                throw new SqlOperationRefusedException($"Database '{database}' does not exist.");

            var messages = new List<string>();
            var sw = Stopwatch.StartNew();
            await using var cmd = Command(conn, SqlStatements.CheckDb, CommandTimeout(server));
            cmd.Parameters.Add(Sp.Name("@db", database));
            try
            {
                await ExecuteWithProgressAsync(conn, cmd, null, messages, ct).ConfigureAwait(false);
            }
            catch (SqlException ex) when (!ct.IsCancellationRequested && IsConsistencyFailure(ex))
            {
                var sb = new StringBuilder();
                var count = 0;
                foreach (SqlError e in ex.Errors)
                {
                    count++;
                    sb.Append("Msg ").Append(e.Number).Append(", Level ").Append(e.Class).Append(", State ").Append(e.State).Append(": ").AppendLine(e.Message.Trim());
                }
                foreach (var m in messages) sb.AppendLine(m);
                _logger.LogError("DBCC CHECKDB found errors in [{Database}] on {Server}", database, server.DisplayName);
                return $"FAILED: DBCC CHECKDB reported {count} error message(s) for database '{database}':{Environment.NewLine}{sb.ToString().TrimEnd()}";
            }
            sw.Stop();
            var summary = $"OK: DBCC CHECKDB found 0 allocation errors and 0 consistency errors in database '{database}' ({sw.Elapsed.TotalSeconds:0.0} s).";
            if (messages.Count > 0) summary += Environment.NewLine + string.Join(Environment.NewLine, messages);
            _logger.LogInformation("DBCC CHECKDB [{Database}] on {Server}: OK", database, server.DisplayName);
            return summary;
        }, ct);
    }

    private static bool IsConsistencyFailure(SqlException ex)
    {
        foreach (SqlError e in ex.Errors)
        {
            var n = e.Number;
            if (n is >= 8900 and <= 8999 or >= 7900 and <= 7999 or 823 or 824 or 825 or 5250 or 8909 or 8939) return true;
            if (n is >= 2501 and <= 2599 && n != 2520 && n != 2571) return true;
        }
        return false;
    }

    // =====================================================================================================
    // Restore-test marker and drop
    // =====================================================================================================

    /// <summary>
    /// Marks a freshly restored test database with the extended property <c>SkyNova.RestoreTest = '1'</c>.
    /// Only allowed on servers flagged <see cref="SqlServerRegistration.IsRestoreTestServer"/> and for names starting with <see cref="RestoreTestPrefix"/>.
    /// </summary>
    public Task MarkRestoreTestDatabaseAsync(SqlServerRegistration server, string database, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        EnsureRestoreTestTarget(server, database, "mark");
        return RunAsync(server, $"Restore-test marking of [{database}]", async conn =>
        {
            var version = await GetVersionAsync(conn, ct).ConfigureAwait(false);
            var state = await DatabaseStateAsync(conn, version, database, ct).ConfigureAwait(false)
                ?? throw new SqlOperationRefusedException($"Database '{database}' does not exist.");
            if (!string.Equals(state.State, "ONLINE", StringComparison.OrdinalIgnoreCase) || state.IsReadOnly)
                throw new SqlOperationRefusedException($"Database '{database}' must be ONLINE and writable to be marked (state: {state.State}, read-only: {state.IsReadOnly}).");

            await using var cmd = Command(conn, SqlStatements.MarkRestoreTest, MetadataTimeoutSeconds);
            cmd.Parameters.Add(Sp.Name("@db", database));
            cmd.Parameters.Add(Sp.Name("@marker", RestoreTestMarkerName));
            cmd.Parameters.Add(Sp.Text("@value", RestoreTestMarkerValue, 100));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            _logger.LogInformation("Marked [{Database}] on {Server} as a SkyNova restore-test database.", database, server.DisplayName);
            return true;
        }, ct);
    }

    /// <summary>Whether the database carries the SkyNova restore-test marker (false when it is missing, offline or unreadable).</summary>
    public Task<bool> HasRestoreTestMarkerAsync(SqlServerRegistration server, string database, CancellationToken ct = default)
    {
        SqlNames.ValidateSysname(database, nameof(database));
        return RunAsync(server, $"Restore-test marker lookup of [{database}]", conn => ReadMarkerAsync(conn, database, ct), ct);
    }

    private async Task<bool> ReadMarkerAsync(SqlConnection conn, string database, CancellationToken ct)
    {
        try
        {
            await using var cmd = Command(conn, SqlStatements.ReadRestoreTestMarker, MetadataTimeoutSeconds);
            cmd.Parameters.Add(Sp.Name("@db", database));
            cmd.Parameters.Add(Sp.Name("@marker", RestoreTestMarkerName));
            var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return v is string s && s == RestoreTestMarkerValue;
        }
        catch (SqlException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Could not read the restore-test marker of [{Database}]: {Error}", database, ex.Message);
            return false;
        }
    }

    /// <inheritdoc />
    public Task DropRestoreTestDatabaseAsync(SqlServerRegistration server, string database, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        EnsureRestoreTestTarget(server, database, "drop");
        return RunAsync(server, $"Drop of restore-test database [{database}]", async conn =>
        {
            var version = await GetVersionAsync(conn, ct).ConfigureAwait(false);
            var state = await DatabaseStateAsync(conn, version, database, ct).ConfigureAwait(false)
                ?? throw new SqlOperationRefusedException($"Database '{database}' does not exist.");
            if (state.IsSystem || state.IsInAg)
                throw new SqlOperationRefusedException($"Database '{database}' is a system or Availability Group database and is never dropped.");
            if (!await ReadMarkerAsync(conn, database, ct).ConfigureAwait(false))
                throw new SqlOperationRefusedException(
                    $"Database '{database}' does not carry the SkyNova restore-test marker ({RestoreTestMarkerName} = '{RestoreTestMarkerValue}'); it was not created by a SkyNova restore test and will not be dropped.");

            await using var cmd = Command(conn, SqlStatements.DropRestoreTestDatabase, CommandTimeout(server));
            cmd.Parameters.Add(Sp.Name("@db", database));
            try
            {
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch (SqlException)
            {
                // Do not leave the test database in SINGLE_USER if the DROP failed.
                try
                {
                    await using var undo = Command(conn, SqlStatements.RestoreMultiUser, MetadataTimeoutSeconds);
                    undo.Parameters.Add(Sp.Name("@db", database));
                    await undo.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (SqlException undoEx)
                {
                    _logger.LogWarning("Could not reset [{Database}] to MULTI_USER after a failed drop: {Error}", database, undoEx.Message);
                }
                throw;
            }
            _logger.LogInformation("Dropped restore-test database [{Database}] on {Server}.", database, server.DisplayName);
            return true;
        }, ct);
    }

    private static void EnsureRestoreTestTarget(SqlServerRegistration server, string database, string action)
    {
        SqlNames.ValidateSysname(database, nameof(database));
        if (!server.IsRestoreTestServer)
            throw new SqlOperationRefusedException($"Server '{server.DisplayName}' is not flagged as a restore-test server; refusing to {action} database '{database}'.");
        if (!database.StartsWith(RestoreTestPrefix, StringComparison.Ordinal) || database.Length == RestoreTestPrefix.Length)
            throw new SqlOperationRefusedException($"Database '{database}' does not start with '{RestoreTestPrefix}'; refusing to {action} it.");
        if (SqlNames.SystemDatabases.Contains(database))
            throw new SqlOperationRefusedException($"Refusing to {action} system database '{database}'.");
    }

    // =====================================================================================================
    // Infrastructure
    // =====================================================================================================

    /// <summary>Opens a connection, runs <paramref name="body"/>, and converts failures into <see cref="SqlGatewayException"/> with a diagnosis.</summary>
    private async Task<T> RunAsync<T>(SqlServerRegistration server, string operation, Func<SqlConnection, Task<T>> body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        SqlConnection conn;
        try
        {
            conn = await _factory.OpenAsync(server, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (SqlServerConfigurationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            var diagnosis = await SqlErrorDiagnoser.DiagnoseAsync(ex, server, ct).ConfigureAwait(false);
            _logger.LogWarning("{Operation}: cannot connect to {Server} ({DataSource}): {Category}: {Message}",
                operation, server.DisplayName, server.DataSource, diagnosis.Category, diagnosis.Message);
            throw new SqlGatewayException($"{operation} failed: {diagnosis.Message}", diagnosis, ex);
        }

        await using (conn.ConfigureAwait(false))
        {
            try
            {
                return await body(conn).ConfigureAwait(false);
            }
            catch (SqlException ex)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException($"{operation} was cancelled.", ex, ct);
                var diagnosis = SqlErrorDiagnoser.Diagnose(ex);
                _logger.LogError("{Operation} on {Server} failed: {Category}: {Message} | {Detail}",
                    operation, server.DisplayName, diagnosis.Category, diagnosis.Message, diagnosis.TechnicalDetail);
                throw new SqlGatewayException($"{operation} failed: {diagnosis.Message}", diagnosis, ex);
            }
            catch (InvalidOperationException ex) when (ct.IsCancellationRequested && ex is not SqlOperationRefusedException)
            {
                throw new OperationCanceledException($"{operation} was cancelled.", ex, ct);
            }
        }
    }

    /// <summary>
    /// Executes a long-running command, translating STATS info messages into progress and collecting other messages.
    /// Cancellation calls <see cref="SqlCommand.Cancel"/> (BACKUP/RESTORE stop at the next checkpoint).
    /// </summary>
    private async Task ExecuteWithProgressAsync(SqlConnection conn, SqlCommand cmd, IProgress<SqlProgress>? progress, List<string>? messages, CancellationToken ct)
    {
        var lastPercent = -1.0;
        void OnInfo(object sender, SqlInfoMessageEventArgs e)
        {
            foreach (SqlError err in e.Errors)
            {
                var pct = SqlProgressParser.TryParse(err.Number, err.Message);
                if (pct is not null)
                {
                    if (pct.Value > lastPercent)
                    {
                        lastPercent = pct.Value;
                        progress?.Report(new SqlProgress(pct.Value, err.Message.Trim()));
                    }
                }
                else
                {
                    messages?.Add($"Msg {err.Number}: {err.Message.Trim()}");
                    _logger.LogDebug("SQL message {Number}: {Message}", err.Number, err.Message);
                }
            }
        }

        conn.FireInfoMessageEventOnUserErrors = false;
        conn.InfoMessage += OnInfo;
        await using var registration = ct.Register(static state =>
        {
            try { ((SqlCommand)state!).Cancel(); }
            catch { /* best effort */ }
        }, cmd).ConfigureAwait(false);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            conn.InfoMessage -= OnInfo;
        }
    }

    private static SqlCommand Command(SqlConnection conn, string sql, int timeoutSeconds) =>
        new(sql, conn) { CommandType = CommandType.Text, CommandTimeout = timeoutSeconds };

    private static int CommandTimeout(SqlServerRegistration server) => Math.Max(0, server.CommandTimeoutSeconds);

    private static async Task<SqlServerVersion> GetVersionAsync(SqlConnection conn, CancellationToken ct)
    {
        await using var cmd = Command(conn, SqlStatements.ProductVersion, MetadataTimeoutSeconds);
        return SqlServerVersion.Parse(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string);
    }

    private static DateTimeOffset? AsUtc(DateTime? value) =>
        value is null ? null : new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Unspecified), TimeSpan.Zero);

    private static DateTimeOffset ToUtc(DateTime? local, TimeSpan offset) =>
        local is null ? default : new DateTimeOffset(DateTime.SpecifyKind(local.Value, DateTimeKind.Unspecified), offset).ToUniversalTime();

    private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>Synchronous progress forwarder (System.Progress would re-order reports through the thread pool).</summary>
    private sealed class InlineProgress(Action<SqlProgress> report) : IProgress<SqlProgress>
    {
        public void Report(SqlProgress value) => report(value);
    }
}
