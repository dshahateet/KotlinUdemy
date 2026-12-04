using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Data;

public sealed class ServerRepository(SqliteDatabase db) : IServerRepository
{
    public async Task<IReadOnlyList<SqlServerRegistration>> GetAllAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<SqlServerRegistration>("SELECT json FROM servers ORDER BY display_name COLLATE NOCASE", ct);
    }

    public async Task<SqlServerRegistration?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryJsonAsync<SqlServerRegistration>("SELECT json FROM servers WHERE id=$id", ct, ("$id", id.ToString()))).FirstOrDefault();
    }

    public async Task UpsertAsync(SqlServerRegistration s, CancellationToken ct = default)
    {
        s.ModifiedUtc = DateTimeOffset.UtcNow;
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("""
            INSERT INTO servers(id, display_name, enabled, json, modified_utc) VALUES($id,$n,$e,$j,$m)
            ON CONFLICT(id) DO UPDATE SET display_name=$n, enabled=$e, json=$j, modified_utc=$m
            """, ct, ("$id", s.Id.ToString()), ("$n", s.DisplayName), ("$e", s.Enabled ? 1 : 0), ("$j", DataJson.Serialize(s)), ("$m", Db.Utc(s.ModifiedUtc)));
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("DELETE FROM servers WHERE id=$id", ct, ("$id", id.ToString()));
        await c.ExecAsync("DELETE FROM database_settings WHERE server_id=$id", ct, ("$id", id.ToString()));
    }

    public async Task SaveSnapshotAsync(ServerSnapshot s, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("""
            INSERT INTO server_snapshots(server_id, json, checked_utc) VALUES($id,$j,$t)
            ON CONFLICT(server_id) DO UPDATE SET json=$j, checked_utc=$t
            """, ct, ("$id", s.ServerId.ToString()), ("$j", DataJson.Serialize(s)), ("$t", Db.Utc(s.CheckedUtc)));
    }

    public async Task<ServerSnapshot?> GetSnapshotAsync(Guid serverId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryJsonAsync<ServerSnapshot>("SELECT json FROM server_snapshots WHERE server_id=$id", ct, ("$id", serverId.ToString()))).FirstOrDefault();
    }

    public async Task<IReadOnlyList<ServerSnapshot>> GetSnapshotsAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<ServerSnapshot>("SELECT json FROM server_snapshots", ct);
    }

    /// <summary>Upserts discovered databases; databases no longer on the server are kept but flagged (history must survive).</summary>
    public async Task ReplaceDatabasesAsync(Guid serverId, IReadOnlyList<DatabaseInfo> databases, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        await using (var flag = c.Cmd("UPDATE databases SET exists_on_server=0, json=json_set(json,'$.existsOnServer',json('false')) WHERE server_id=$s", ("$s", serverId.ToString())))
        {
            flag.Transaction = tx;
            await flag.ExecuteNonQueryAsync(ct);
        }
        foreach (var d in databases)
        {
            d.ServerId = serverId;
            d.ExistsOnServer = true;
            await using var cmd = c.Cmd("""
                INSERT INTO databases(server_id, name, exists_on_server, json, discovered_utc) VALUES($s,$n,1,$j,$t)
                ON CONFLICT(server_id, name) DO UPDATE SET exists_on_server=1, json=$j, discovered_utc=$t
                """, ("$s", serverId.ToString()), ("$n", d.Name), ("$j", DataJson.Serialize(d)), ("$t", Db.Utc(d.DiscoveredUtc)));
            cmd.Transaction = tx;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<DatabaseInfo>> GetDatabasesAsync(Guid? serverId = null, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return serverId is null
            ? await c.QueryJsonAsync<DatabaseInfo>("SELECT json FROM databases ORDER BY name COLLATE NOCASE", ct)
            : await c.QueryJsonAsync<DatabaseInfo>("SELECT json FROM databases WHERE server_id=$s ORDER BY name COLLATE NOCASE", ct, ("$s", serverId.Value.ToString()));
    }

    public async Task<IReadOnlyList<DatabaseSettings>> GetDatabaseSettingsAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<DatabaseSettings>("SELECT json FROM database_settings", ct);
    }

    public async Task UpsertDatabaseSettingsAsync(DatabaseSettings s, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("""
            INSERT INTO database_settings(server_id, name, json) VALUES($s,$n,$j)
            ON CONFLICT(server_id, name) DO UPDATE SET json=$j
            """, ct, ("$s", s.ServerId.ToString()), ("$n", s.DatabaseName), ("$j", DataJson.Serialize(s)));
    }
}

public sealed class PlanRepository(SqliteDatabase db) : IPlanRepository
{
    public async Task<IReadOnlyList<BackupPlan>> GetAllAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<BackupPlan>("SELECT json FROM plans ORDER BY name COLLATE NOCASE", ct);
    }

    public async Task<BackupPlan?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryJsonAsync<BackupPlan>("SELECT json FROM plans WHERE id=$id", ct, ("$id", id.ToString()))).FirstOrDefault();
    }

    public async Task UpsertAsync(BackupPlan p, CancellationToken ct = default)
    {
        p.ModifiedUtc = DateTimeOffset.UtcNow;
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("""
            INSERT INTO plans(id, name, json, modified_utc) VALUES($id,$n,$j,$m)
            ON CONFLICT(id) DO UPDATE SET name=$n, json=$j, modified_utc=$m
            """, ct, ("$id", p.Id.ToString()), ("$n", p.Name), ("$j", DataJson.Serialize(p)), ("$m", Db.Utc(p.ModifiedUtc)));
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("DELETE FROM plans WHERE id=$id", ct, ("$id", id.ToString()));
    }
}

public sealed class DestinationRepository(SqliteDatabase db) : IDestinationRepository
{
    public async Task<IReadOnlyList<StorageDestination>> GetAllAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<StorageDestination>("SELECT json FROM destinations ORDER BY name COLLATE NOCASE", ct);
    }

    public async Task<StorageDestination?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryJsonAsync<StorageDestination>("SELECT json FROM destinations WHERE id=$id", ct, ("$id", id.ToString()))).FirstOrDefault();
    }

    public async Task UpsertAsync(StorageDestination d, CancellationToken ct = default)
    {
        d.ModifiedUtc = DateTimeOffset.UtcNow;
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("""
            INSERT INTO destinations(id, name, kind, json, modified_utc) VALUES($id,$n,$k,$j,$m)
            ON CONFLICT(id) DO UPDATE SET name=$n, kind=$k, json=$j, modified_utc=$m
            """, ct, ("$id", d.Id.ToString()), ("$n", d.Name), ("$k", d.Kind.ToString()), ("$j", DataJson.Serialize(d)), ("$m", Db.Utc(d.ModifiedUtc)));
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("DELETE FROM destinations WHERE id=$id", ct, ("$id", id.ToString()));
    }

    public async Task<IReadOnlyList<CloudAccount>> GetCloudAccountsAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<CloudAccount>("SELECT json FROM cloud_accounts", ct);
    }

    public async Task<CloudAccount?> GetCloudAccountAsync(Guid id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryJsonAsync<CloudAccount>("SELECT json FROM cloud_accounts WHERE id=$id", ct, ("$id", id.ToString()))).FirstOrDefault();
    }

    public async Task UpsertCloudAccountAsync(CloudAccount a, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("INSERT INTO cloud_accounts(id, json) VALUES($id,$j) ON CONFLICT(id) DO UPDATE SET json=$j", ct,
            ("$id", a.Id.ToString()), ("$j", DataJson.Serialize(a)));
    }

    public async Task DeleteCloudAccountAsync(Guid id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("DELETE FROM cloud_accounts WHERE id=$id", ct, ("$id", id.ToString()));
    }
}

public sealed class JobRepository(SqliteDatabase db) : IJobRepository
{
    private static readonly string[] ActiveStatuses = { nameof(JobStatus.Queued), nameof(JobStatus.Running), nameof(JobStatus.WaitingForRetry), nameof(JobStatus.WaitingForDevice) };

    public async Task<bool> TryInsertAsync(BackupJob j, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        var n = await c.ExecAsync("""
            INSERT OR IGNORE INTO jobs(id, plan_id, rule_id, server_id, database_name, scheduled_for_utc, status, stage, priority, created_utc, finished_utc, next_attempt_utc, json)
            VALUES($id,$p,$r,$s,$d,$sf,$st,$sg,$pr,$c,$f,$na,$j)
            """, ct, Params(j));
        return n == 1;
    }

    public async Task UpdateAsync(BackupJob j, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("""
            UPDATE jobs SET status=$st, stage=$sg, priority=$pr, finished_utc=$f, next_attempt_utc=$na, json=$j WHERE id=$id
            """, ct, Params(j));
    }

    private static (string, object?)[] Params(BackupJob j) => new (string, object?)[]
    {
        ("$id", j.Id.ToString()), ("$p", j.PlanId?.ToString()), ("$r", j.ScheduleRuleId?.ToString()), ("$s", j.ServerId.ToString()),
        ("$d", j.DatabaseName), ("$sf", Db.UtcOrNull(j.ScheduledForUtc)), ("$st", j.Status.ToString()), ("$sg", j.Stage.ToString()),
        ("$pr", j.Priority), ("$c", Db.Utc(j.CreatedUtc)), ("$f", Db.UtcOrNull(j.FinishedUtc)), ("$na", Db.UtcOrNull(j.NextAttemptUtc)),
        ("$j", DataJson.Serialize(j)),
    };

    public async Task<BackupJob?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryJsonAsync<BackupJob>("SELECT json FROM jobs WHERE id=$id", ct, ("$id", id.ToString()))).FirstOrDefault();
    }

    public async Task<IReadOnlyList<BackupJob>> GetActiveAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<BackupJob>(
            $"SELECT json FROM jobs WHERE status IN ({string.Join(',', ActiveStatuses.Select(s => $"'{s}'"))}) ORDER BY priority, created_utc", ct);
    }

    public async Task<IReadOnlyList<BackupJob>> GetRecentAsync(int take, DateTimeOffset? sinceUtc = null, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<BackupJob>("SELECT json FROM jobs WHERE ($since IS NULL OR created_utc >= $since) ORDER BY created_utc DESC LIMIT $take", ct,
            ("$since", Db.UtcOrNull(sinceUtc)), ("$take", take));
    }

    public async Task<IReadOnlyList<BackupJob>> QueryAsync(JobQuery q, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        var sb = new StringBuilder("SELECT json FROM jobs WHERE 1=1");
        var ps = new List<(string, object?)>();
        if (q.ServerId is { } sid) { sb.Append(" AND server_id=$s"); ps.Add(("$s", sid.ToString())); }
        if (!string.IsNullOrWhiteSpace(q.DatabaseName)) { sb.Append(" AND database_name LIKE $d"); ps.Add(("$d", "%" + q.DatabaseName + "%")); }
        if (q.FromUtc is { } f) { sb.Append(" AND created_utc >= $f"); ps.Add(("$f", Db.Utc(f))); }
        if (q.ToUtc is { } t) { sb.Append(" AND created_utc <= $t"); ps.Add(("$t", Db.Utc(t))); }
        if (q.Statuses is { Count: > 0 })
        {
            var names = q.Statuses.Select((s, i) => (Name: $"$st{i}", Value: s.ToString())).ToList();
            sb.Append($" AND status IN ({string.Join(',', names.Select(n => n.Name))})");
            ps.AddRange(names.Select(n => (n.Name, (object?)n.Value)));
        }
        sb.Append(" ORDER BY created_utc DESC LIMIT $take");
        ps.Add(("$take", Math.Clamp(q.Take, 1, 100_000)));
        return await c.QueryJsonAsync<BackupJob>(sb.ToString(), ct, ps.ToArray());
    }

    public async Task<IReadOnlyList<JobTransfer>> GetTransfersAsync(Guid jobId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<JobTransfer>("SELECT json FROM job_transfers WHERE job_id=$j", ct, ("$j", jobId.ToString()));
    }

    public async Task<IReadOnlyList<JobTransfer>> GetPendingTransfersAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<JobTransfer>(
            "SELECT json FROM job_transfers WHERE status IN ('Pending','InProgress','WaitingForDevice','WaitingForRetry')", ct);
    }

    public async Task UpsertTransferAsync(JobTransfer t, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("""
            INSERT INTO job_transfers(id, job_id, destination_id, status, json) VALUES($id,$j,$d,$s,$js)
            ON CONFLICT(id) DO UPDATE SET status=$s, json=$js
            """, ct, ("$id", t.Id.ToString()), ("$j", t.JobId.ToString()), ("$d", t.DestinationId.ToString()), ("$s", t.Status.ToString()), ("$js", DataJson.Serialize(t)));
    }

    public async Task AppendLogAsync(JobLogEntry e, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("INSERT INTO job_log(job_id, ts, severity, stage, message) VALUES($j,$t,$s,$st,$m)", ct,
            ("$j", e.JobId.ToString()), ("$t", Db.Utc(e.TimestampUtc)), ("$s", e.Severity.ToString()), ("$st", e.Stage.ToString()), ("$m", e.Message));
    }

    public async Task<IReadOnlyList<JobLogEntry>> GetLogAsync(Guid jobId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var cmd = c.Cmd("SELECT id, ts, severity, stage, message FROM job_log WHERE job_id=$j ORDER BY id", ("$j", jobId.ToString()));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<JobLogEntry>();
        while (await r.ReadAsync(ct))
            list.Add(new JobLogEntry
            {
                Id = r.GetInt64(0), JobId = jobId, TimestampUtc = DateTimeOffset.Parse(r.GetString(1)),
                Severity = Enum.Parse<Severity>(r.GetString(2)), Stage = Enum.Parse<JobStage>(r.GetString(3)), Message = r.GetString(4),
            });
        return list;
    }
}

public sealed class CatalogRepository(SqliteDatabase db) : ICatalogRepository
{
    public async Task InsertAsync(BackupRecord r, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        await using (var cmd = c.Cmd("""
            INSERT INTO backups(id, job_id, server_id, database_name, backup_type, end_utc, is_deleted, json) VALUES($id,$j,$s,$d,$t,$e,$del,$js)
            """, RecordParams(r)))
        {
            cmd.Transaction = tx;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        foreach (var l in r.Locations)
        {
            l.BackupId = r.Id;
            await using var lc = LocationCmd(c, l);
            lc.Transaction = tx;
            await lc.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task UpdateAsync(BackupRecord r, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("UPDATE backups SET is_deleted=$del, json=$js, end_utc=$e WHERE id=$id", ct, RecordParams(r));
    }

    private static (string, object?)[] RecordParams(BackupRecord r)
    {
        var locations = r.Locations;
        r.Locations = new List<BackupLocation>();
        var json = DataJson.Serialize(r);
        r.Locations = locations;
        return new (string, object?)[]
        {
            ("$id", r.Id.ToString()), ("$j", r.JobId?.ToString()), ("$s", r.ServerId.ToString()), ("$d", r.DatabaseName),
            ("$t", r.BackupType.ToString()), ("$e", Db.Utc(r.EndUtc)), ("$del", r.IsDeleted ? 1 : 0), ("$js", json),
        };
    }

    private static SqliteCommand LocationCmd(SqliteConnection c, BackupLocation l) => c.Cmd("""
        INSERT INTO backup_locations(id, backup_id, destination_id, status, json) VALUES($id,$b,$d,$s,$j)
        ON CONFLICT(id) DO UPDATE SET status=$s, json=$j
        """, ("$id", l.Id.ToString()), ("$b", l.BackupId.ToString()), ("$d", l.DestinationId.ToString()), ("$s", l.Status.ToString()), ("$j", DataJson.Serialize(l)));

    public async Task<BackupRecord?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        var r = (await c.QueryJsonAsync<BackupRecord>("SELECT json FROM backups WHERE id=$id", ct, ("$id", id.ToString()))).FirstOrDefault();
        if (r is null) return null;
        r.Locations = await c.QueryJsonAsync<BackupLocation>("SELECT json FROM backup_locations WHERE backup_id=$id", ct, ("$id", id.ToString()));
        return r;
    }

    public async Task<bool> ExistsAsync(Guid id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var cmd = c.Cmd("SELECT COUNT(1) FROM backups WHERE id=$id", ("$id", id.ToString()));
        return (long)(await cmd.ExecuteScalarAsync(ct))! > 0;
    }

    public async Task<IReadOnlyList<BackupRecord>> QueryAsync(CatalogQuery q, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        var sb = new StringBuilder("SELECT json FROM backups WHERE 1=1");
        var ps = new List<(string, object?)>();
        if (!q.IncludeDeleted) sb.Append(" AND is_deleted=0");
        if (q.ServerId is { } sid) { sb.Append(" AND server_id=$s"); ps.Add(("$s", sid.ToString())); }
        if (!string.IsNullOrWhiteSpace(q.DatabaseName)) { sb.Append(" AND database_name=$d"); ps.Add(("$d", q.DatabaseName)); }
        if (q.BackupType is { } bt) { sb.Append(" AND backup_type=$t"); ps.Add(("$t", bt.ToString())); }
        if (q.FromUtc is { } f) { sb.Append(" AND end_utc >= $f"); ps.Add(("$f", Db.Utc(f))); }
        if (q.ToUtc is { } t) { sb.Append(" AND end_utc <= $to"); ps.Add(("$to", Db.Utc(t))); }
        sb.Append(" ORDER BY end_utc DESC LIMIT $take");
        ps.Add(("$take", Math.Clamp(q.Take, 1, 1_000_000)));
        var records = await c.QueryJsonAsync<BackupRecord>(sb.ToString(), ct, ps.ToArray());
        if (records.Count == 0) return records;

        // Load locations in one pass.
        var byId = records.ToDictionary(r => r.Id);
        foreach (var chunk in records.Chunk(500))
        {
            var names = chunk.Select((r, i) => ($"$b{i}", (object?)r.Id.ToString())).ToArray();
            var locs = await c.QueryJsonAsync<BackupLocation>(
                $"SELECT json FROM backup_locations WHERE backup_id IN ({string.Join(',', names.Select(n => n.Item1))})", ct, names);
            foreach (var l in locs) if (byId.TryGetValue(l.BackupId, out var r)) r.Locations.Add(l);
        }
        return records;
    }

    public async Task UpsertLocationAsync(BackupLocation l, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var cmd = LocationCmd(c, l);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<RestoreOperation>> GetRestoreOperationsAsync(int take, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<RestoreOperation>("SELECT json FROM restore_operations ORDER BY started_utc DESC LIMIT $t", ct, ("$t", take));
    }

    public async Task UpsertRestoreOperationAsync(RestoreOperation op, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("INSERT INTO restore_operations(id, started_utc, json) VALUES($id,$s,$j) ON CONFLICT(id) DO UPDATE SET json=$j", ct,
            ("$id", op.Id.ToString()), ("$s", Db.Utc(op.StartedUtc)), ("$j", DataJson.Serialize(op)));
    }
}

/// <summary>Append-only audit log with a SHA-256 hash chain (each entry hashes the previous hash + its own content).</summary>
public sealed class AuditLog(SqliteDatabase db) : IAuditLog
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    public static string ComputeHash(string? previous, string ts, string user, string action, string? target, string? detail, bool success)
    {
        var payload = string.Join('\u001f', previous ?? "", ts, user, action, target ?? "", detail ?? "", success ? "1" : "0");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    public async Task WriteAsync(string user, string action, string? target, string? detail, bool success = true, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var c = await db.OpenAsync(ct);
            await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
            string? prev;
            await using (var q = c.Cmd("SELECT chain_hash FROM audit ORDER BY id DESC LIMIT 1"))
            {
                q.Transaction = tx;
                prev = (string?)await q.ExecuteScalarAsync(ct);
            }
            var ts = Db.Utc(DateTimeOffset.UtcNow);
            var hash = ComputeHash(prev, ts, user, action, target, detail, success);
            await using (var ins = c.Cmd("INSERT INTO audit(ts, user, action, target, detail, success, chain_hash) VALUES($ts,$u,$a,$t,$d,$s,$h)",
                ("$ts", ts), ("$u", user), ("$a", action), ("$t", target), ("$d", detail), ("$s", success ? 1 : 0), ("$h", hash)))
            {
                ins.Transaction = tx;
                await ins.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<AuditEntry>> QueryAsync(DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int take, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var cmd = c.Cmd("""
            SELECT id, ts, user, action, target, detail, success, chain_hash FROM audit
            WHERE ($f IS NULL OR ts >= $f) AND ($t IS NULL OR ts <= $t) ORDER BY id DESC LIMIT $n
            """, ("$f", Db.UtcOrNull(fromUtc)), ("$t", Db.UtcOrNull(toUtc)), ("$n", take));
        return await ReadEntries(cmd, ct);
    }

    private static async Task<List<AuditEntry>> ReadEntries(SqliteCommand cmd, CancellationToken ct)
    {
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<AuditEntry>();
        while (await r.ReadAsync(ct))
            list.Add(new AuditEntry
            {
                Id = r.GetInt64(0), TimestampUtc = DateTimeOffset.Parse(r.GetString(1)), User = r.GetString(2), Action = r.GetString(3),
                Target = r.IsDBNull(4) ? null : r.GetString(4), Detail = r.IsDBNull(5) ? null : r.GetString(5),
                Success = r.GetInt64(6) == 1, ChainHash = r.GetString(7),
            });
        return list;
    }

    public async Task<long?> VerifyChainAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var cmd = c.Cmd("SELECT id, ts, user, action, target, detail, success, chain_hash FROM audit ORDER BY id");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        string? prev = null;
        while (await r.ReadAsync(ct))
        {
            var expected = ComputeHash(prev, r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.GetInt64(6) == 1);
            var actual = r.GetString(7);
            if (!string.Equals(expected, actual, StringComparison.Ordinal)) return r.GetInt64(0);
            prev = actual;
        }
        return null;
    }
}

public sealed class SettingsRepository(SqliteDatabase db) : ISettingsRepository
{
    public async Task<T?> GetAsync<T>(string key, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var cmd = c.Cmd("SELECT json FROM settings WHERE key=$k", ("$k", key));
        var json = (string?)await cmd.ExecuteScalarAsync(ct);
        return json is null ? default : DataJson.Deserialize<T>(json);
    }

    public async Task SetAsync<T>(string key, T value, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("INSERT INTO settings(key, json, modified_utc) VALUES($k,$j,$m) ON CONFLICT(key) DO UPDATE SET json=$j, modified_utc=$m", ct,
            ("$k", key), ("$j", DataJson.Serialize(value)), ("$m", Db.Utc(DateTimeOffset.UtcNow)));
    }
}

public sealed class UserRepository(SqliteDatabase db) : IUserRepository
{
    public async Task<IReadOnlyList<AppUser>> GetAllAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var cmd = c.Cmd("SELECT account, role, created_utc FROM users ORDER BY account");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<AppUser>();
        while (await r.ReadAsync(ct))
            list.Add(new AppUser { AccountName = r.GetString(0), Role = Enum.Parse<UserRole>(r.GetString(1)), CreatedUtc = DateTimeOffset.Parse(r.GetString(2)) });
        return list;
    }

    public async Task UpsertAsync(AppUser u, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("INSERT INTO users(account, role, created_utc) VALUES($a,$r,$c) ON CONFLICT(account) DO UPDATE SET role=$r", ct,
            ("$a", u.AccountName), ("$r", u.Role.ToString()), ("$c", Db.Utc(u.CreatedUtc)));
    }

    public async Task DeleteAsync(string accountName, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("DELETE FROM users WHERE account=$a", ct, ("$a", accountName));
    }
}

public sealed class NotificationChannelRepository(SqliteDatabase db) : INotificationChannelRepository
{
    public async Task<IReadOnlyList<NotificationChannel>> GetAllAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<NotificationChannel>("SELECT json FROM notification_channels", ct);
    }

    public async Task UpsertAsync(NotificationChannel ch, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("INSERT INTO notification_channels(id, json) VALUES($id,$j) ON CONFLICT(id) DO UPDATE SET json=$j", ct,
            ("$id", ch.Id.ToString()), ("$j", DataJson.Serialize(ch)));
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("DELETE FROM notification_channels WHERE id=$id", ct, ("$id", id.ToString()));
    }
}

public sealed class MetricsRepository(SqliteDatabase db) : IMetricsRepository
{
    public async Task AddAvailabilityAsync(AvailabilitySample s, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("INSERT INTO server_availability(server_id, ts, online, latency_ms, error) VALUES($s,$t,$o,$l,$e)", ct,
            ("$s", s.ServerId.ToString()), ("$t", Db.Utc(s.TimestampUtc)), ("$o", s.Online ? 1 : 0), ("$l", s.LatencyMs), ("$e", s.Error));
    }

    public async Task<IReadOnlyList<AvailabilitySample>> GetAvailabilityAsync(DateTimeOffset fromUtc, Guid? serverId = null, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var cmd = c.Cmd("SELECT server_id, ts, online, latency_ms, error FROM server_availability WHERE ts >= $f AND ($s IS NULL OR server_id=$s) ORDER BY ts",
            ("$f", Db.Utc(fromUtc)), ("$s", serverId?.ToString()));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<AvailabilitySample>();
        while (await r.ReadAsync(ct))
            list.Add(new AvailabilitySample(Guid.Parse(r.GetString(0)), DateTimeOffset.Parse(r.GetString(1)), r.GetInt64(2) == 1,
                r.IsDBNull(3) ? null : r.GetDouble(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return list;
    }

    public async Task AddStorageSampleAsync(StorageSample s, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("INSERT INTO storage_samples(destination_id, ts, used_bytes, free_bytes, total_bytes) VALUES($d,$t,$u,$f,$to)", ct,
            ("$d", s.DestinationId.ToString()), ("$t", Db.Utc(s.TimestampUtc)), ("$u", s.UsedBytes), ("$f", s.FreeBytes), ("$to", s.TotalBytes));
    }

    public async Task<IReadOnlyList<StorageSample>> GetStorageSamplesAsync(DateTimeOffset fromUtc, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var cmd = c.Cmd("SELECT destination_id, ts, used_bytes, free_bytes, total_bytes FROM storage_samples WHERE ts >= $f ORDER BY ts", ("$f", Db.Utc(fromUtc)));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<StorageSample>();
        while (await r.ReadAsync(ct))
            list.Add(new StorageSample(Guid.Parse(r.GetString(0)), DateTimeOffset.Parse(r.GetString(1)),
                r.IsDBNull(2) ? null : r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.IsDBNull(4) ? null : r.GetInt64(4)));
        return list;
    }

    public async Task AddNotificationAsync(NotificationMessage m, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("INSERT INTO notification_history(ts, json) VALUES($t,$j)", ct,
            ("$t", Db.Utc(m.WhenUtc ?? DateTimeOffset.UtcNow)), ("$j", DataJson.Serialize(m)));
    }

    public async Task<IReadOnlyList<NotificationMessage>> GetNotificationsAsync(int take, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<NotificationMessage>("SELECT json FROM notification_history ORDER BY id DESC LIMIT $n", ct, ("$n", take));
    }

    public async Task AddBenchmarkAsync(BenchmarkRecord b, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecAsync("INSERT INTO benchmark_results(id, backup_id, completed_utc, json) VALUES($id,$b,$t,$j)", ct,
            ("$id", b.Id.ToString()), ("$b", b.BackupId.ToString()), ("$t", Db.Utc(b.CompletedUtc)), ("$j", DataJson.Serialize(b)));
    }

    public async Task<IReadOnlyList<BenchmarkRecord>> GetBenchmarksAsync(Guid? backupId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryJsonAsync<BenchmarkRecord>("SELECT json FROM benchmark_results WHERE ($b IS NULL OR backup_id=$b) ORDER BY completed_utc DESC LIMIT 500", ct,
            ("$b", backupId?.ToString()));
    }

    public async Task PruneAsync(DateTimeOffset olderThanUtc, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        var t = Db.Utc(olderThanUtc);
        await c.ExecAsync("DELETE FROM server_availability WHERE ts < $t", ct, ("$t", t));
        await c.ExecAsync("DELETE FROM storage_samples WHERE ts < $t", ct, ("$t", t));
        await c.ExecAsync("DELETE FROM notification_history WHERE ts < $t", ct, ("$t", t));
    }
}
