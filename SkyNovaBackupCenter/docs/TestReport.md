# SkyNova Backup Center: Test Report

**Date:** 2026-12-04 · **Build:** Release, .NET SDK 10.0.115 · **Host:** Linux x64 CI container, SQL Server 2022 (Docker, lab only)

Every number below comes from an actual run of `./build/build.sh` on this build. Nothing was estimated or copied from an earlier run.

## Summary

| Suite | Kind | Passed | Failed | Skipped |
|---|---|---:|---:|---:|
| SkyNova.Core.Tests | unit: model, scheduling and DST, naming templates, LSN chains, retention planner, smart compression | 139 | 0 | 0 |
| SkyNova.Data.Tests | SQLite catalog, migrations, repositories, hash-chained audit | 40 | 0 | 0 |
| SkyNova.Security.Tests | AES-256-GCM format, tamper detection, key vault, recovery kit, redaction, RBAC policy | 56 | 0 | 0 |
| SkyNova.Storage.Tests | local, UNC and USB providers; Google Drive and OneDrive against HTTP fakes; OAuth PKCE | 86 | 0 | 0 |
| SkyNova.Notifications.Tests | channels against HTTP and SMTP fakes, rules, throttling | 25 | 0 | 0 |
| SkyNova.Compression.Tests | Zstd, GZIP, ZIP64, 7z round trips, hashing, sampling, benchmark | 65 | 0 | 2 |
| SkyNova.Reporting.Tests | CSV, Excel and PDF exporters | 40 | 0 | 0 |
| SkyNova.Ipc.Tests | pipe transport, framing, role enforcement, error mapping | 40 | 0 | 0 |
| SkyNova.SqlServer.Integration.Tests | real SQL Server: BACKUP, VERIFYONLY, HEADERONLY, FILELISTONLY, RESTORE, CHECKDB, discovery, permissions | 52 | 0 | 0 |
| SkyNova.Engine.Tests | end-to-end pipeline against real SQL Server: backup, compress, encrypt, transfer, catalog, verify, restore, point-in-time, retention, resume, cancel | 8 | 0 | 0 |
| SkyNova.System.Tests | starts the real service process and drives it over the named pipe | 1 | 0 | 0 |
| **Total** | | **552** | **0** | **2** |

The two skipped tests write archives larger than 4 GiB: `Zip_Over4GiB_UsesZip64_AndRoundTrips` and `Zstd_Over4GiB_RoundTrips`. They are skipped by default because of disk and time. They were run separately with `SKYNOVA_LARGE_TESTS=1` during development and passed.

Solution build: 0 errors.

## Safety rules (spec section 38) and how they are tested

| Rule | Evidence |
|---|---|
| Copy-only full by default; chain-changing backups need acknowledgement | Core and Engine tests: a plan or manual job without `ChainImpactAcknowledged` or operator confirmation is rejected |
| Recovery model and server configuration never changed; no `xp_cmdshell` | Code review: the product contains no `ALTER DATABASE … SET RECOVERY`, `sp_configure` or `xp_cmdshell` statements |
| No restore over an existing database | Engine and API: restore to an existing name is refused; overwrite needs an Administrator one-time token plus the typed name |
| Retention never deletes without approval | Engine: an unapproved policy deletes 0 files; an approved policy deletes 2 of 3 (the last good backup is kept); changing the rules revokes the approval |
| Restore tests drop only their own databases | Integration: drop requires the `SkyNovaRT_` prefix **and** the extended-property marker |
| Secrets never in logs, manifests, file names or command lines | Security: redaction tests; by design manifests carry only a key ID, and file names come from the naming template, which has no secret tokens |
| Test databases | Every SQL test creates and drops its own uniquely named database; it never touches others |

## Defects found by testing and fixed

- **Restore file collision:** the end-to-end restore to a new name failed because explicit file moves collided with the source database's physical files. The explicit per-file moves were removed; target files are derived from the new database name and the target folders.
- **Duplicate backup names within one second:** name uniqueness is now checked against the catalog and recent jobs.
- **msdb timestamp precision:** history matching was compared to the millisecond, but msdb stores times to the second. The comparison now uses `DATEDIFF(SECOND…)`.
- **DST fall-back:** interval schedules left a 75-minute gap in the repeated hour. Both instants now run.
- **Overnight interval windows:** schedules such as 22:00–02:00 were handled incorrectly; this is fixed.
- **Path traversal:** `..` segments in a naming template are now removed.
- **Null IPC method or arguments:** a request with a null method name or null arguments now returns an error instead of throwing.
- **Windows named-pipe impersonation (found in the first Windows run):** the server impersonated the client right after accepting the connection. Windows refuses that until data has been read (`ERROR_CANNOT_IMPERSONATE`), so every connection was dropped ("Pipe is broken"). The caller is now identified after the first request frame, and events are sent only to identified connections.
- **Retention test:** the test itself was wrong and was corrected to match the preview-then-approve semantics.

## First Windows run (user's machine, .NET SDK 11 preview, no lab SQL Server)

- The whole solution builds, the self-contained publish works, and the Inno Setup installer compiles: `SkyNova.Backup.Center.Setup.exe` (SHA-256 `77897A7E…52E3`).
- All tests that can run without a lab SQL Server pass, including the 40 IPC tests over a real Windows named pipe, after the two pipe-identity fixes above. Tests that need a lab SQL Server, 7-Zip, zstd or gzip were skipped.
- Install, upgrade and uninstall have not been run yet.

## Not tested in this environment

The CI host is Linux. The following must be tested on Windows before the product is approved for production:

1. **WPF desktop application:** runtime, rendering, Arabic RTL layout, dark theme and resource lookups. The application compiles, but it was never started.
2. **Windows service mode:** SCM start and stop, recovery actions and delayed auto-start.
3. **Named-pipe security on Windows:**
   - the pipe ACL denying the NETWORK SID;
   - client impersonation;
   - mapping the caller's groups to roles.

   On Linux the pipe runs CurrentUserOnly and treats the caller as administrator, for tests only.
4. **Windows-only storage and secrets:** DPAPI, Credential Manager, the WNet UNC connection, and USB volume-ID detection (the native calls).
5. **Installer:** `SkyNova.Backup.Center.Setup.exe` (Inno Setup) has not been compiled. Install, upgrade with rollback, repair and uninstall all still need testing.
6. **Real external services:** Google Drive, OneDrive, SMTP, Telegram and Teams were tested only against protocol fakes.
7. **Arabic text shaping in PDF reports.**
8. **SQL Server versions** other than 2022, and Express or Standard editions.
9. **Load and duration:** very large databases (>100 GB), many servers, and long-running schedules.

## Known limitations

- Restore does not support per-file relocation (custom paths for each data file). The target data and log folders apply to all files, and the UI shows a preview of the paths.
- An interval schedule has no "skip if the previous run is still running" option.

## Release recommendation

**Do not deploy to production yet.** First complete items 1–6 above in an isolated Windows lab with non-production databases, as section 38 requires:
- install;
- back up;
- restore to a new name;
- run a restore test;
- uninstall.
