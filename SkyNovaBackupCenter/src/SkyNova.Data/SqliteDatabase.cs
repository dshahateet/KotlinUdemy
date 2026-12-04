using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace SkyNova.Data;

/// <summary>
/// Local SQLite store (configuration, job queue, backup catalog, audit). Durability settings are chosen for
/// crash/power-loss safety: WAL journal + synchronous=FULL, so a committed job transition survives a power cut.
/// </summary>
public sealed class SqliteDatabase
{
    public string FilePath { get; }
    private readonly string _connectionString;

    public SqliteDatabase(string filePath)
    {
        FilePath = filePath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();
    }

    public async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=30000; PRAGMA synchronous=FULL;";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return c;
    }

    /// <summary>Applies pending migrations inside transactions. Safe to call on every start.</summary>
    public async Task MigrateAsync(CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using (var wal = c.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode=WAL;";
            await wal.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using (var init = c.CreateCommand())
        {
            init.CommandText = "CREATE TABLE IF NOT EXISTS schema_version(version INTEGER PRIMARY KEY, applied_utc TEXT NOT NULL, description TEXT NOT NULL);";
            await init.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        long current;
        await using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT IFNULL(MAX(version),0) FROM schema_version;";
            current = (long)(await q.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }
        foreach (var m in Migrations.All.Where(m => m.Version > current).OrderBy(m => m.Version))
        {
            await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = m.Sql;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await using (var rec = c.CreateCommand())
            {
                rec.Transaction = tx;
                rec.CommandText = "INSERT INTO schema_version(version, applied_utc, description) VALUES ($v, $t, $d);";
                rec.Parameters.AddWithValue("$v", m.Version);
                rec.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
                rec.Parameters.AddWithValue("$d", m.Description);
                await rec.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<long> GetSchemaVersionAsync(CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var q = c.CreateCommand();
        q.CommandText = "SELECT IFNULL(MAX(version),0) FROM schema_version;";
        return (long)(await q.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    /// <summary>Runs SQLite's integrity check (used by Diagnostics).</summary>
    public async Task<string> IntegrityCheckAsync(CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var q = c.CreateCommand();
        q.CommandText = "PRAGMA integrity_check;";
        return (string)(await q.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    /// <summary>Consistent online copy of the database (VACUUM INTO) for configuration backup.</summary>
    public async Task BackupToAsync(string destinationFile, CancellationToken ct = default)
    {
        if (File.Exists(destinationFile)) throw new IOException("Destination already exists: " + destinationFile);
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var q = c.CreateCommand();
        q.CommandText = "VACUUM INTO $p;";
        q.Parameters.AddWithValue("$p", destinationFile);
        await q.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

public static class DataJson
{
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = false };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)!;
}

internal static class Db
{
    public static string Utc(DateTimeOffset v) => v.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ");
    public static object UtcOrNull(DateTimeOffset? v) => v is null ? DBNull.Value : Utc(v.Value);
    public static object OrNull(object? v) => v ?? DBNull.Value;

    public static SqliteCommand Cmd(this SqliteConnection c, string sql, params (string Name, object? Value)[] ps)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    public static async Task<List<T>> QueryJsonAsync<T>(this SqliteConnection c, string sql, CancellationToken ct, params (string, object?)[] ps)
    {
        await using var cmd = c.Cmd(sql, ps);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<T>();
        while (await r.ReadAsync(ct).ConfigureAwait(false)) list.Add(DataJson.Deserialize<T>(r.GetString(0)));
        return list;
    }

    public static async Task<int> ExecAsync(this SqliteConnection c, string sql, CancellationToken ct, params (string, object?)[] ps)
    {
        await using var cmd = c.Cmd(sql, ps);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
