namespace SkyNova.Data;

public sealed record Migration(int Version, string Description, string Sql);

/// <summary>
/// Forward-only schema migrations. Rules: never edit a shipped migration; add a new one.
/// Complex aggregates are stored as JSON documents next to indexed key columns used for querying.
/// </summary>
public static class Migrations
{
    public static readonly IReadOnlyList<Migration> All = new[]
    {
        new Migration(1, "Initial schema", """
            CREATE TABLE settings(key TEXT PRIMARY KEY, json TEXT NOT NULL, modified_utc TEXT NOT NULL);

            CREATE TABLE servers(
                id TEXT PRIMARY KEY, display_name TEXT NOT NULL, enabled INTEGER NOT NULL,
                json TEXT NOT NULL, modified_utc TEXT NOT NULL);
            CREATE TABLE server_snapshots(server_id TEXT PRIMARY KEY REFERENCES servers(id) ON DELETE CASCADE, json TEXT NOT NULL, checked_utc TEXT NOT NULL);
            CREATE TABLE databases(
                server_id TEXT NOT NULL REFERENCES servers(id) ON DELETE CASCADE, name TEXT NOT NULL COLLATE NOCASE,
                exists_on_server INTEGER NOT NULL, json TEXT NOT NULL, discovered_utc TEXT NOT NULL,
                PRIMARY KEY(server_id, name));
            CREATE TABLE database_settings(
                server_id TEXT NOT NULL, name TEXT NOT NULL COLLATE NOCASE, json TEXT NOT NULL,
                PRIMARY KEY(server_id, name));

            CREATE TABLE plans(id TEXT PRIMARY KEY, name TEXT NOT NULL, json TEXT NOT NULL, modified_utc TEXT NOT NULL);
            CREATE TABLE destinations(id TEXT PRIMARY KEY, name TEXT NOT NULL, kind TEXT NOT NULL, json TEXT NOT NULL, modified_utc TEXT NOT NULL);
            CREATE TABLE cloud_accounts(id TEXT PRIMARY KEY, json TEXT NOT NULL);

            CREATE TABLE jobs(
                id TEXT PRIMARY KEY, plan_id TEXT, rule_id TEXT, server_id TEXT NOT NULL, database_name TEXT NOT NULL COLLATE NOCASE,
                scheduled_for_utc TEXT, status TEXT NOT NULL, stage TEXT NOT NULL, priority INTEGER NOT NULL,
                created_utc TEXT NOT NULL, finished_utc TEXT, next_attempt_utc TEXT, json TEXT NOT NULL);
            CREATE UNIQUE INDEX ux_jobs_occurrence ON jobs(plan_id, rule_id, server_id, database_name, scheduled_for_utc)
                WHERE scheduled_for_utc IS NOT NULL AND plan_id IS NOT NULL;
            CREATE INDEX ix_jobs_status ON jobs(status);
            CREATE INDEX ix_jobs_created ON jobs(created_utc);
            CREATE INDEX ix_jobs_db ON jobs(server_id, database_name);

            CREATE TABLE job_transfers(
                id TEXT PRIMARY KEY, job_id TEXT NOT NULL REFERENCES jobs(id) ON DELETE CASCADE, destination_id TEXT NOT NULL,
                status TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_transfers_job ON job_transfers(job_id);
            CREATE INDEX ix_transfers_status ON job_transfers(status);

            CREATE TABLE job_log(
                id INTEGER PRIMARY KEY AUTOINCREMENT, job_id TEXT NOT NULL, ts TEXT NOT NULL, severity TEXT NOT NULL,
                stage TEXT NOT NULL, message TEXT NOT NULL);
            CREATE INDEX ix_job_log_job ON job_log(job_id);

            CREATE TABLE backups(
                id TEXT PRIMARY KEY, job_id TEXT, server_id TEXT NOT NULL, database_name TEXT NOT NULL COLLATE NOCASE,
                backup_type TEXT NOT NULL, end_utc TEXT NOT NULL, is_deleted INTEGER NOT NULL DEFAULT 0, json TEXT NOT NULL);
            CREATE INDEX ix_backups_db ON backups(server_id, database_name, end_utc);
            CREATE INDEX ix_backups_end ON backups(end_utc);
            CREATE TABLE backup_locations(
                id TEXT PRIMARY KEY, backup_id TEXT NOT NULL REFERENCES backups(id) ON DELETE CASCADE,
                destination_id TEXT NOT NULL, status TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_locations_backup ON backup_locations(backup_id);
            CREATE INDEX ix_locations_dest ON backup_locations(destination_id);

            CREATE TABLE restore_operations(id TEXT PRIMARY KEY, started_utc TEXT NOT NULL, json TEXT NOT NULL);

            CREATE TABLE audit(
                id INTEGER PRIMARY KEY AUTOINCREMENT, ts TEXT NOT NULL, user TEXT NOT NULL, action TEXT NOT NULL,
                target TEXT, detail TEXT, success INTEGER NOT NULL, chain_hash TEXT NOT NULL);
            CREATE INDEX ix_audit_ts ON audit(ts);

            CREATE TABLE users(account TEXT PRIMARY KEY COLLATE NOCASE, role TEXT NOT NULL, created_utc TEXT NOT NULL);
            CREATE TABLE notification_channels(id TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE benchmark_results(id TEXT PRIMARY KEY, backup_id TEXT NOT NULL, completed_utc TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_bench_backup ON benchmark_results(backup_id);
            """),
        new Migration(2, "Notification history and server availability samples", """
            CREATE TABLE notification_history(id INTEGER PRIMARY KEY AUTOINCREMENT, ts TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_notification_history_ts ON notification_history(ts);
            CREATE TABLE server_availability(
                id INTEGER PRIMARY KEY AUTOINCREMENT, server_id TEXT NOT NULL, ts TEXT NOT NULL,
                online INTEGER NOT NULL, latency_ms REAL, error TEXT);
            CREATE INDEX ix_availability_server_ts ON server_availability(server_id, ts);
            CREATE TABLE storage_samples(
                id INTEGER PRIMARY KEY AUTOINCREMENT, destination_id TEXT NOT NULL, ts TEXT NOT NULL,
                used_bytes INTEGER, free_bytes INTEGER, total_bytes INTEGER);
            CREATE INDEX ix_storage_samples ON storage_samples(destination_id, ts);
            """),
    };
}
