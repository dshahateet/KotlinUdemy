using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.SqlServer.Integration.Tests;

[CollectionDefinition(Name)]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SQL Server";
}

/// <summary>In-memory secret store for tests.</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly ConcurrentDictionary<string, string> _values = new();
    public Task SetAsync(string secretRef, string value, CancellationToken ct = default) { _values[secretRef] = value; return Task.CompletedTask; }
    public Task<string?> GetAsync(string secretRef, CancellationToken ct = default) => Task.FromResult(_values.TryGetValue(secretRef, out var v) ? v : null);
    public Task DeleteAsync(string secretRef, CancellationToken ct = default) { _values.TryRemove(secretRef, out _); return Task.CompletedTask; }
    public Task<IReadOnlyList<string>> ListRefsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(_values.Keys.ToList());
}

/// <summary>
/// Connects to the test SQL Server (defaults: tcp:localhost,14333, sa; override with SKYNOVA_IT_SQL_* variables),
/// creates a uniquely named FULL-recovery test database with ~20 MB of compressible rows, and removes every
/// database and backup file it created at the end. If the server is unreachable, every test is skipped.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    public const string PasswordRef = "it/sql/password";

    public string Host { get; } = Env("SKYNOVA_IT_SQL_HOST", "localhost");
    public int Port { get; } = int.Parse(Env("SKYNOVA_IT_SQL_PORT", "14333"));
    public string User { get; } = Env("SKYNOVA_IT_SQL_USER", "sa");
    public string Password { get; } = Env("SKYNOVA_IT_SQL_PASSWORD", "SkyN0va!Test#2026");
    /// <summary>The share as SQL Server sees it.</summary>
    public string ServerShare { get; } = Env("SKYNOVA_IT_SERVER_SHARE", "/share");
    /// <summary>The same share as the Backup Center (this process) sees it.</summary>
    public string HostShare { get; } = Env("SKYNOVA_IT_HOST_SHARE", "/srv/skynova-share");

    public string RunId { get; } = Guid.NewGuid().ToString("N")[..8];
    public string TestDatabase => $"SkyNovaIT_{RunId}";
    public string? SkipReason { get; private set; }

    public InMemorySecretStore Secrets { get; } = new();
    public SqlConnectionFactory Factory { get; }
    public SqlServerGateway Gateway { get; }

    private readonly ConcurrentBag<string> _databases = new();
    private readonly ConcurrentBag<string> _hostFiles = new();
    private readonly SemaphoreSlim _chainLock = new(1, 1);
    private BackupChain? _chain;
    private readonly List<(string Path, SqlBackupResult Result)> _logBackups = new();

    public SqlServerFixture()
    {
        Factory = new SqlConnectionFactory(Secrets);
        Gateway = new SqlServerGateway(Factory, NullLogger<SqlServerGateway>.Instance);
    }

    private static string Env(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    public SqlServerRegistration Registration(bool restoreTestServer = false, int? port = null, string? host = null, int timeoutSeconds = 15) => new()
    {
        DisplayName = restoreTestServer ? "IT restore-test server" : "IT server",
        ServerName = host ?? Host,
        Port = port ?? Port,
        AuthMode = SqlAuthMode.SqlServer,
        Username = User,
        PasswordSecretRef = PasswordRef,
        Encrypt = SqlEncryptMode.Mandatory,
        TrustServerCertificate = true, // lab container with a self-signed certificate
        ConnectionTimeoutSeconds = timeoutSeconds,
        CommandTimeoutSeconds = 0,
        IsRestoreTestServer = restoreTestServer,
    };

    public async ValueTask InitializeAsync()
    {
        await Secrets.SetAsync(PasswordRef, Password);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var conn = await Factory.OpenAsync(Registration(timeoutSeconds: 10), cts.Token);
        }
        catch (Exception ex)
        {
            SkipReason = $"SQL Server at tcp:{Host},{Port} is not reachable ({ex.GetType().Name}: {SqlConnectionFactory.Redact(ex.Message)}). Start it with 'docker start sql1'.";
            return;
        }
        if (!Directory.Exists(HostShare))
        {
            SkipReason = $"The host share folder '{HostShare}' does not exist.";
            return;
        }

        await CreateDatabaseAsync(TestDatabase);
        await ExecAsync(TestDatabase, """
            CREATE TABLE dbo.Payload (Id int IDENTITY PRIMARY KEY, Txt char(1000) NOT NULL, Num int NOT NULL);
            INSERT INTO dbo.Payload (Txt, Num)
            SELECT TOP (20000) REPLICATE('SkyNova compressible payload ', 34), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 97
            FROM sys.all_objects a CROSS JOIN sys.all_objects b;
            CREATE TABLE dbo.Events (Id int IDENTITY PRIMARY KEY, Phase nvarchar(20) NOT NULL, CreatedAt datetime2 NOT NULL DEFAULT SYSDATETIME());
            CREATE TABLE dbo.Pitr (Id int IDENTITY PRIMARY KEY, Batch int NOT NULL, CreatedAt datetime2 NOT NULL DEFAULT SYSDATETIME());
            """);
        var model = await ScalarAsync<string>("master", $"SELECT recovery_model_desc FROM sys.databases WHERE name = N'{TestDatabase}'");
        if (model != "FULL")
            await ExecAsync("master", $"ALTER DATABASE [{TestDatabase}] SET RECOVERY FULL"); // our own throw-away test database only
    }

    public void SkipIfUnavailable()
    {
        if (SkipReason is not null) Assert.Skip(SkipReason);
    }

    // ---------------- paths ----------------

    /// <summary>A unique backup file name for this run: (server-side path, host-side path).</summary>
    public (string ServerPath, string HostPath) NewBackupPath(string label, string extension = ".bak.part")
    {
        var name = $"skynova-it-{RunId}-{label}-{Guid.NewGuid().ToString("N")[..6]}{extension}";
        var server = ServerShare.TrimEnd('/') + "/" + name;
        var host = Path.Combine(HostShare, name);
        _hostFiles.Add(host);
        return (server, host);
    }

    /// <summary>Renames "x.bak.part" to "x.bak" on the host side (what the engine does after a successful backup).</summary>
    public string CommitPart(string serverPartPath)
    {
        Assert.EndsWith(".bak.part", serverPartPath);
        var hostPart = ToHostPath(serverPartPath);
        var hostFinal = hostPart[..^".part".Length];
        Assert.True(File.Exists(hostPart), $"Backup file not visible on the share: {hostPart}");
        File.Move(hostPart, hostFinal);
        _hostFiles.Add(hostFinal);
        return serverPartPath[..^".part".Length];
    }

    public string ToHostPath(string serverPath) =>
        Path.Combine(HostShare, serverPath[(ServerShare.TrimEnd('/').Length + 1)..]);

    // ---------------- test-only admin helpers (raw SQL on our own test databases) ----------------

    public async Task CreateDatabaseAsync(string name)
    {
        _databases.Add(name);
        await ExecAsync("master", $"CREATE DATABASE [{name}]");
    }

    public void TrackDatabase(string name) => _databases.Add(name);

    public async Task ExecAsync(string database, string sql)
    {
        await using var conn = await OpenAdminAsync(database);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 300 };
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string database, string sql)
    {
        await using var conn = await OpenAdminAsync(database);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 300 };
        var v = await cmd.ExecuteScalarAsync();
        return (T)Convert.ChangeType(v!, typeof(T));
    }

    private async Task<SqlConnection> OpenAdminAsync(string database)
    {
        var b = Factory.Build(Registration(), Password);
        b.InitialCatalog = database;
        b.Pooling = false;
        return await SqlConnectionFactory.OpenAsync(b);
    }

    // ---------------- shared backup chain of the test database ----------------

    public sealed record BackupChain(
        string FullPath, SqlBackupResult Full,
        string DiffPath, SqlBackupResult Diff,
        string Log1Path, SqlBackupResult Log1,
        string Log2Path, SqlBackupResult Log2,
        int PayloadRows, int EventRows,
        List<SqlProgress> FullProgress);

    /// <summary>full (non copy-only) → diff → log1 → log2, with data changes in between. Created once per run.</summary>
    public async Task<BackupChain> GetChainAsync()
    {
        await _chainLock.WaitAsync();
        try
        {
            if (_chain is not null) return _chain;
            var reg = Registration();
            var progress = new List<SqlProgress>();

            await ExecAsync(TestDatabase, "INSERT dbo.Events (Phase) VALUES (N'before-full')");
            var full = await BackupAsync(reg, BackupType.Full, "full", copyOnly: false, new SyncProgress(progress));
            await ExecAsync(TestDatabase, "INSERT dbo.Events (Phase) VALUES (N'before-diff'); UPDATE TOP (500) dbo.Payload SET Num = Num + 1");
            var diff = await BackupAsync(reg, BackupType.Differential, "diff", copyOnly: false, null);
            await ExecAsync(TestDatabase, "INSERT dbo.Events (Phase) VALUES (N'before-log1')");
            var log1 = await BackupAsync(reg, BackupType.Log, "log1", copyOnly: false, null);
            await ExecAsync(TestDatabase, "INSERT dbo.Events (Phase) VALUES (N'before-log2')");
            var log2 = await BackupAsync(reg, BackupType.Log, "log2", copyOnly: false, null);
            lock (_logBackups)
            {
                _logBackups.Add(log1);
                _logBackups.Add(log2);
            }

            var payload = await ScalarAsync<int>(TestDatabase, "SELECT COUNT(*) FROM dbo.Payload");
            var events = await ScalarAsync<int>(TestDatabase, "SELECT COUNT(*) FROM dbo.Events");
            _chain = new BackupChain(full.Path, full.Result, diff.Path, diff.Result, log1.Path, log1.Result, log2.Path, log2.Result, payload, events, progress);
            return _chain;
        }
        finally
        {
            _chainLock.Release();
        }
    }

    /// <summary>Takes an additional log backup of the test database (appended to the chain's log list).</summary>
    public async Task<(string Path, SqlBackupResult Result)> AddLogBackupAsync(string label)
    {
        await GetChainAsync();
        await _chainLock.WaitAsync();
        try
        {
            var log = await BackupAsync(Registration(), BackupType.Log, label, copyOnly: false, null);
            lock (_logBackups) _logBackups.Add(log);
            return log;
        }
        finally
        {
            _chainLock.Release();
        }
    }

    public IReadOnlyList<(string Path, SqlBackupResult Result)> LogBackups
    {
        get { lock (_logBackups) return _logBackups.ToList(); }
    }

    private async Task<(string Path, SqlBackupResult Result)> BackupAsync(SqlServerRegistration reg, BackupType type, string label, bool copyOnly, IProgress<SqlProgress>? progress)
    {
        var (serverPath, _) = NewBackupPath(label);
        var result = await Gateway.BackupAsync(reg, new SqlBackupRequest
        {
            DatabaseName = TestDatabase,
            BackupType = type,
            CopyOnly = copyOnly,
            ServerSidePath = serverPath,
            Compression = true,
            Checksum = true,
            Description = $"SkyNova integration test {label}",
        }, progress, CancellationToken.None);
        return (CommitPart(serverPath), result);
    }

    // ---------------- cleanup ----------------

    public async ValueTask DisposeAsync()
    {
        if (SkipReason is null)
        {
            foreach (var db in _databases.Distinct())
            {
                try
                {
                    await ExecAsync("master", $"""
                        IF DB_ID(N'{db}') IS NOT NULL
                        BEGIN
                            IF DATABASEPROPERTYEX(N'{db}', 'Status') = 'ONLINE' ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                            DROP DATABASE [{db}];
                        END
                        EXEC msdb.dbo.sp_delete_database_backuphistory @database_name = N'{db}';
                        """);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Cleanup of database {db} failed: {ex.Message}");
                }
            }
        }
        foreach (var f in _hostFiles.Distinct())
        {
            try { if (File.Exists(f)) File.Delete(f); }
            catch (Exception ex) { Console.Error.WriteLine($"Cleanup of {f} failed: {ex.Message}"); }
        }
        _chainLock.Dispose();
    }
}

/// <summary>Thread-safe, synchronous progress collector.</summary>
public sealed class SyncProgress(List<SqlProgress> sink) : IProgress<SqlProgress>
{
    public void Report(SqlProgress value)
    {
        lock (sink) sink.Add(value);
    }
}
