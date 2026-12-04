# SkyNova Backup Center – Architecture

## 1. Overview

SkyNova Backup Center has two processes:

| Process | Project | Runs as | Purpose |
|---|---|---|---|
| **SkyNova.Backup.Service** | `src/SkyNova.Backup.Service` | Windows service (LocalSystem by default, delayed auto-start) | Owns the scheduler, the job queue and every SQL Server, compression, storage, verification, restore and retention action. |
| **SkyNova Backup Center** (desktop) | `src/SkyNova.App` | Interactive user | WPF / MVVM user interface. It has no engine logic and talks to the service only over IPC. |

Closing the desktop application never stops backups. The service keeps all state in a local SQLite catalog and resumes after a reboot or crash.

```
 ┌───────────────────────────┐   named pipe "SkyNova.Backup.Service.v1"   ┌──────────────────────────────────────────┐
 │  SkyNova.App (WPF, MVVM)  │ ◄──────── length-prefixed JSON ──────────► │  SkyNova.Backup.Service                  │
 │  ViewModels → PipeClient  │   ACL: local users, NETWORK denied         │  PipeServer → ApiDispatcher (RBAC)       │
 └───────────────────────────┘   identity = pipe impersonation            │        → BackupCenterApi                 │
                                                                          │  Engine: Scheduler, JobExecutor,         │
                                                                          │  BackupPipeline, TransferService,        │
                                                                          │  RestoreService, RetentionService, ...   │
                                                                          └──────┬──────────┬───────────┬────────────┘
                                                                                 │          │           │
                                                                     SQL Server (TDS)  Storage providers  SQLite catalog
```

## 2. Projects

| Project | Responsibility |
|---|---|
| `SkyNova.Core` | Domain model, enums, abstractions (`ISqlServerGateway`, `IStorageProvider`, `ICompressionEngine`, repositories, …). Also the pure algorithms: `ScheduleCalculator` (time zones/DST), naming templates, `BackupChainAnalyzer` (LSN chains, point-in-time), `RetentionPlanner` (GFS and safety rules) and `SmartCompressionAdvisor`. It has no I/O. |
| `SkyNova.Data` | SQLite persistence (WAL, `synchronous=FULL`), versioned migrations, repositories. The audit log is hash-chained (SHA-256). |
| `SkyNova.SqlServer` | `Microsoft.Data.SqlClient` gateway. It handles connection diagnostics with categorized causes and fixes; discovery; `BACKUP` (FULL / DIFF / LOG, `COPY_ONLY`, `CHECKSUM`, native compression); `RESTORE VERIFYONLY / HEADERONLY / FILELISTONLY`; `RESTORE` with `MOVE` / `STOPAT`; and DBCC CHECKDB. All SQL is parameterized or validated, and there is no `xp_cmdshell`. |
| `SkyNova.Compression` | Zstandard (managed), GZIP, ZIP64 and 7z/LZMA2 (through the bundled 7-Zip CLI). Also SHA-256 streaming hashing, sampling and the benchmark. |
| `SkyNova.Security` | DPAPI (LocalMachine) data protector, encrypted secret store, `KeyVault` (archive keys plus recovery kit), AES-256-GCM chunked artifact encryption (`.snx`), redaction, password and role policy. |
| `SkyNova.Storage` | Local, Network (UNC), USB (volume-ID based), Google Drive (resumable upload, OAuth 2 + PKCE) and OneDrive (Graph upload sessions). Uploads use a `.part` file, never overwrite, can resume, can be throttled and are verified. |
| `SkyNova.Engine` | Backup lifecycle, scheduler, executor, transfers, catalog and manifests, retention, restore, restore testing, benchmark, health monitor and staging janitor. |
| `SkyNova.Ipc` | Contracts (`IBackupCenterApi`, DTOs) and transport (`PipeServer`, `PipeClient` with a `DispatchProxy`, framing, role dispatcher). |
| `SkyNova.Notifications` | Email (MailKit, TLS), Telegram, Teams, Webhook and Windows (relayed to the desktop app). Throttling, retries and history. |
| `SkyNova.Reporting` | CSV, Excel (ClosedXML) and PDF (PDFsharp/MigraDoc) exporters for the 12 reports. |
| `SkyNova.Backup.Service` | The host: DI composition, Serilog (compact JSON), Windows-service integration, the API implementation and diagnostics. |
| `SkyNova.App` | The WPF application: Fluent styling, light/dark/system themes, English/Arabic with RTL, pages and wizards. |

## 3. Backup lifecycle (one job = one database backup)

Every stage is **persisted before it runs** (`JobStage`, stored as an ordinal). After a crash or reboot the executor resumes at the same stage. The 20 lifecycle steps of the specification map to the stages as follows:

| Stage | What happens | Safety rule |
|---|---|---|
| `Connecting` / `PreChecking` | Connects to the server and checks the database state, recovery model, permission, staging space and the plan's consent flags. | **SIMPLE** recovery plus a LOG backup gives **Skipped**: the recovery model is never changed. LOG backups, DIFF backups and non-copy-only FULL backups need `ChainImpactAcknowledged` (or an explicit manual confirmation). A DIFF needs a non-copy-only full as its base. |
| `BackingUp` | `BACKUP … TO DISK = '<share>\<name>.bak.part' WITH CHECKSUM [, COPY_ONLY] [, COMPRESSION]`. | If the job is resumed during this stage, the header of the existing `.part` file is read first. A completed backup is never repeated, because repeating it would add another backup to the log chain. |
| `VerifyingSqlBackup` | Runs `RESTORE VERIFYONLY WITH CHECKSUM`, `HEADERONLY` and `FILELISTONLY`, then atomically renames `.part` to `.bak`. | |
| `Staging` / `Hashing` | Copies the file from the share to local staging, computing SHA-256 while copying, then re-hashes the copy. | A hash mismatch fails the job. |
| `AnalyzingCompression` / `Compressing` / `VerifyingArchive` | The smart advisor picks a format and level (from history, sampling, space and time budget). The archive is decompressed in a stream and its SHA-256 must equal the `.bak` hash. If the archive saves less than the minimum (5 % by default) it is discarded and the `.bak` is kept. | |
| `Encrypting` | AES-256-GCM, 1 MiB authenticated chunks, key from the KeyVault. | The plaintext is deleted only after the job state is persisted. |
| `Transferring` / `VerifyingDestinations` | Each destination is handled independently (Required or Optional, parallel or sequential) with its own retries. Uploads use `.part` + rename, can resume, never overwrite, and write a sidecar manifest. | A missing USB disk gives `WaitingForDevice` for that destination only. |
| `Cataloging` | The `backups` row plus one location per destination. | |
| `Retention` | Runs only when the plan's policy is **enabled and approved**. | See §5. |
| `Notifying` / `Done` | Job outcome: **Completed**, **PartialSuccess** (an optional destination failed), **Failed** or **Skipped**. | Staged files are deleted only when every Required destination has succeeded. |

Concurrency is bounded by `EngineLimits`: global backups, backups per server, compressions and transfers. Each database is protected by a lock that allows one data backup plus one log backup at the same time. Transfers that fail after the backup itself succeeded are retried by the `TransferRetryWorker` without taking a new SQL backup.

## 4. Scheduling

`Scheduler` ticks every 20 s and evaluates each enabled plan from `LastEvaluatedUtc` to now in the plan's time zone (`ScheduleCalculator`, DST-aware: a time inside a spring-forward gap runs at the first valid instant; an ambiguous time runs once).

- **Missed runs** (service down, server off): `MissedRunPolicy` is Skip, RunOnceIfWithin (with a grace period) or AlwaysRunOnce.
- **Duplicates** are impossible because of a unique index on (plan, rule, server, database, occurrence).
- **Run outside the window:** jobs outside the maintenance window wait for it. Manual jobs ignore the window.

## 5. Safety invariants (enforced in code and covered by tests)

1. The product never runs `ALTER DATABASE … SET RECOVERY`, `sp_configure` or `xp_cmdshell`, and never changes server configuration.
2. **Restore never overwrites an existing database** unless all three conditions hold: the operator typed the target name, an Administrator issued a one-time approval token (10 minutes, audited), and the request carries both.
3. Retention is disabled by default. Rules only apply after an Administrator **approves** them, and any rule change revokes the approval. Retention never deletes any of the following:
   - the newest healthy full and the chain after it;
   - fulls that kept differentials or logs depend on;
   - locked or protected backups;
   - files that are not in the catalog;
   - staged files before the Required destinations have succeeded.
4. Restore-test databases are named `SkyNovaRT_…` and carry an extended-property marker. Only databases with that marker are ever dropped, and only on servers flagged as restore-test servers.
5. Secrets (SQL passwords, share credentials, OAuth tokens, notification secrets, archive keys) live only in the DPAPI-protected secret store. They never appear in the SQLite catalog, manifests, logs, file names or command lines.

## 6. Catalog and manifests

`backups` and `backup_locations` describe every artifact. Next to each artifact a manifest `<artifact>.skynova.json` is written. It contains the backup metadata, LSNs, file list, hashes, compression and the key **id** (never key material). **Catalog Rebuild** scans destinations for manifests, so the catalog can be recreated on a new machine.

## 7. IPC and security

- **Transport:** named pipe `SkyNova.Backup.Service.v1`. Frames are a 4-byte length followed by UTF-8 JSON (`IpcJson`, enums as strings).
- **Pipe ACL:** SYSTEM and Administrators have full control; Authenticated Users can read/write; **NETWORK is denied**, so the pipe is not reachable remotely.
- **Identity:** the caller's Windows identity comes from pipe impersonation and is never taken from the request.
- **Roles:** `ReadOnlyViewer < RestoreOperator < BackupOperator < Administrator`. Each API method has `[RequiresRole]`. Members of local Administrators are always Administrator; other accounts and groups are assigned roles in *Security*. Unknown accounts are refused, and the refusal is audited.

## 8. Data locations

| Path | Content |
|---|---|
| `%ProgramData%\SkyNova\skynova.db` | Catalog, configuration, jobs, audit (SQLite) |
| `%ProgramData%\SkyNova\db-backups\` | Daily consistent copies of `skynova.db` (14 kept) |
| `%ProgramData%\SkyNova\secrets\` | DPAPI-protected secret store |
| `%ProgramData%\SkyNova\logs\` | Structured logs (`service-*.clef`, 30 days) |
| `%ProgramData%\SkyNova\Staging\` | Default staging folder (configurable) |
