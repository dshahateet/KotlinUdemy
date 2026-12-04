# SkyNova Backup Center: User Manual

This manual covers the desktop application, **SkyNova Backup Center**. The application controls the Windows service `SkyNova.Backup.Service`, which does all the work: backups, transfers, verification, restores and restore tests. Closing the application does not stop scheduled backups.

The language (English or العربية, right to left) and the theme (light, dark or system) can be changed at any time under **Settings → Appearance**.

## Roles

Every action is checked by the service against your Windows identity.

| Role | Can |
|---|---|
| Viewer | See every page, export reports |
| Operator | Run plans and manual backups, cancel jobs, run verification and restore tests, restore to a **new** database |
| Administrator | Everything: servers, plans, destinations, keys, users, retention approval, overwrite approval, configuration export/import |

Members of the local **Administrators** group are always SkyNova Administrators (bootstrap and break-glass; their actions are audited like any other). Other Windows users and groups are given a role under **Security → Users**.

## First-run assistant (17 steps)

The assistant opens automatically when the catalog is empty. It can be reopened from **Settings → Run setup assistant**. Optional steps can be skipped.

1. **Welcome**
2. **Service connection**: checks that the service is running and that the pipe can be reached.
3. **Your role**: shows the role the service assigned to you.
4. **SQL Servers**: add a server (Windows or SQL authentication) and test the connection. The test reports the version, edition, the permissions that are missing and the backup directory.
5. **Discover databases**: lists databases with recovery model, size, last backup and state. Nothing on the server is changed.
6. **Staging check**: checks the local staging folder for free space and write access.
7. **Staging and engine**: concurrency, bandwidth limit and temporary-space reserve.
8. **Destinations**: local folder, UNC share or USB disk.
9. **Cloud accounts**: optional Google Drive or OneDrive sign-in in the browser (OAuth PKCE). Tokens are stored only in the protected secret store.
10. **Encryption**: create the first key. You are then asked to **export the recovery kit**. Without the kit and its password, encrypted backups cannot be restored on another machine.
11. **Notifications**: email, Telegram, Teams, webhook or Windows notifications. Each channel has a **Send test** button.
12. **First plan**: choose one of the presets. Each opens in the plan wizard for review.
13. **Retention**: explains that deletion is disabled until you enable and approve a policy.
14. **Recovery testing**: optional schedule for automatic restore tests.
15. **Test backup**: runs one copy-only full backup of a database you choose, after you confirm. Do this on a test database first.
16. **Monitor test**: follows the job live and shows its result.
17. **Finish**

## Pages

The navigation is grouped into Monitor, Protect, Recover, Operate and Manage.

### Overview
Shows the following, all from live service data:
- protection status per server;
- jobs that are running and recent failures;
- data volume and compression savings in the last 24 hours;
- free space on staging and destinations;
- the 3-2-1-1-0 disaster recovery score;
- alerts.

Nothing on this page is sample data. An empty installation shows empty states.

### Activity
Live list of queued and running jobs with stage (backup → compress → encrypt → verify → transfer → catalog), progress, throughput and ETA. Actions:
- **Cancel**: a cancelled job leaves no partial files behind.
- **Retry transfer** for a single destination.
- **Open log**.

### Calendar
Upcoming runs computed from every enabled plan, including the daylight-saving behaviour of each time zone. It also shows maintenance windows and blackout periods.

### History
Every backup in the catalog with filters for server, database, type, status, destination and date. For each backup you can:
- see details (LSNs, sizes, hashes, the copy at each destination);
- verify it again;
- download the manifest;
- lock it, so retention can never remove it;
- go to Restore.

### SQL Servers
Add, edit, test and remove servers, and see their permissions report. Removing a server never touches the server itself or its existing backups.

### Databases
Per-database protection status, last backup of each type, recovery model and the plans that cover it. **Back up now** runs a manual copy-only full backup after you confirm. DIFF, LOG and non-copy-only FULL backups ask you to acknowledge that they change the backup chain that other tools rely on.

### Backup plans
Create, edit, clone, enable, disable, run and delete plans. Deleting a plan never deletes its backups. **Test plan** checks connectivity, permissions, space and destinations without taking a backup.

The **plan wizard** has 14 steps:
1. **General**
2. **Servers**
3. **Databases**: by name or by rule, for example "all user databases except…".
4. **Schedules**: daily, weekly, monthly, every N minutes or hours, windows and time zone.
5. **Compression**: native SQL compression, the archive format (Zstandard, GZIP, ZIP or 7z) and its level, and *Smart* mode, which samples the data and skips archive compression when it does not save enough.
6. **Encryption**: AES-256-GCM, with the key selected from the key store.
7. **Destinations**: one or more, with a minimum number of copies.
8. **Transfer**: retries, bandwidth and an optional immutable copy.
9. **Retention**
10. **Verification**: RESTORE VERIFYONLY, checksum and hash checks of each copy.
11. **Notifications**
12. **File naming**: a template with live preview.
13. **Advanced**
14. **Review**

### Storage (Destinations)
Add local, UNC, USB, Google Drive and OneDrive destinations.
- **Test** checks write, read and delete of a probe file.
- **Browse** works on cloud folders.
- A USB destination is identified by its volume ID, not its drive letter, so a different disk plugged into the same letter is refused.

### Compression
Compression results per database and per format, and a **benchmark** that measures the formats on a sample of a real backup. Ratios depend entirely on your data; the product does not promise a fixed ratio.

### Restore
Three steps:
1. **Choose a backup**, or a point in time. For point-in-time restore, the service builds the chain FULL → DIFF → LOGs and shows which files it will use.
2. **Choose the target**: a **new database name** (the default), a server and data/log folders. Existing database names are refused.
3. **Review and restore**.

Restoring over an existing database needs all three of the following, and is written to the audit log:
- the Administrator role;
- the database name typed exactly;
- a one-time approval token.

### Recovery testing
Schedules and history of automatic restore tests. Each test:
- restores a recent backup to a temporary database named `SkyNovaRT_…` and marked with an extended property;
- runs DBCC CHECKDB and the checks you configured;
- records the duration (your real RTO);
- drops the temporary database.

The service only ever drops databases that carry its own marker.

### Notifications
Configure channels and rules (on failure, on warning, on success, daily summary) and see the delivery history.

### Reports
Twelve reports, each exportable to CSV, Excel and PDF:
- backup history;
- failed backups;
- database protection;
- server availability;
- storage usage;
- compression savings;
- compression performance;
- restore history;
- restore testing;
- backup compliance (RPO);
- disaster recovery (3-2-1-1-0);
- audit log.

### Security
- Users and roles.
- Encryption keys: create, rotate and retire keys, and export the recovery kit.
- The audit log is hash-chained. **Verify audit chain** detects tampering.

### Diagnostics
- Health checks of the service, catalog, SQL connections, staging and destinations, and of clock and time-zone data.
- **Export diagnostics package**: a ZIP with logs and configuration. Secrets, tokens and connection-string passwords are redacted.

### Service
Service status, version, uptime, data folder and the following actions:
- restart (Administrator);
- maintenance mode, which pauses scheduling;
- catalog backup: the catalog database is copied every day to `db-backups`, and the last 14 copies are kept.

### Settings
- Language, theme, global limits and the staging folder.
- **Configuration export/import** to an `.sncfg` file protected with a password.
- Import disables all plans and clears any retention approval. You review and re-enable them yourself.

## Common tasks

**Back up one database now:** Databases → select it → **Back up now** → confirm.

**Restore to a new database:** Restore → pick the backup or a point in time → type a new name → Review → **Restore**.

**Prove that backups can be restored:** Recovery testing → **Run test now**, or a schedule.

**Move to a new machine:**
1. Install SkyNova.
2. Import the `.sncfg` configuration.
3. Import the recovery kit (`.snkit`).
4. Re-enter cloud sign-ins if required.
5. Enable the plans.

## Retention (deletion)

Retention is **disabled by default**. To use it:
1. Configure rules in the plan.
2. Open **Preview**, which lists exactly what would be deleted and why.
3. An Administrator approves.

Any change to the rules revokes the approval. Even after approval, retention never removes:
- the last good backup of a database;
- a backup that a kept DIFF or LOG still depends on;
- locked backups;
- files that SkyNova did not create.
