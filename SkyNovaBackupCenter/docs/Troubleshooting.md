# Troubleshooting

Start with **Diagnostics → Run all checks**. Every check shows the real cause and suggested fixes. **Export diagnostic package** creates a redacted ZIP for support: no passwords, tokens or keys; every known secret value is removed from all text.

Logs: `%ProgramData%\SkyNova\logs\service-YYYYMMDD.clef` (compact JSON, one event per line; readable with any text editor or *Seq* / *Compact Log Viewer*). Per-job logs are in **Jobs → job details**.

## SQL Server connection

| Symptom (category) | Typical cause | Fix |
|---|---|---|
| **Network / Instance**: "server was not found or was not accessible" | Wrong host or instance, SQL Browser stopped (named instances), TCP disabled | Use `host\instance` with SQL Browser (UDP 1434) running, or `host` + explicit port. Enable TCP/IP in SQL Server Configuration Manager. |
| **Firewall / Timeout** | TCP 1433 (or the instance port) blocked | Open the port on the SQL Server firewall; test with `Test-NetConnection sql01 -Port 1433`. |
| **Dns** | Name does not resolve | Use the FQDN or the IP address field. |
| **Authentication** (error 18456) | Wrong password, SQL authentication disabled, login disabled | Check the login. Enable mixed mode only if SQL authentication is really required; prefer Windows authentication. |
| **Certificate** | `Encrypt=Mandatory` with an untrusted server certificate | Install a trusted certificate on SQL Server (recommended), or set *Host name in certificate* to the name in the certificate. Only in labs: enable *Trust server certificate*. |
| **Permission** | Login lacks `db_backupoperator` / `VIEW SERVER STATE` | See Installation → SQL Server permissions. sysadmin is not required. |

## Backups

| Symptom | Cause | Fix |
|---|---|---|
| `Operating system error 5 (Access is denied)` during BACKUP | The **SQL Server service account** cannot write to the staging folder | Grant Modify on the share and NTFS folder to the SQL Server service account (remote shares: the computer account `SQL01$`). |
| "The service cannot access the staging folder" | The **SkyNova service account** lacks rights, or a mapped drive was used | Use UNC paths and grant Modify to the service account. |
| Log backup **Skipped** | The database uses the SIMPLE recovery model | Expected: SkyNova never changes the recovery model. Change it yourself only if your DBA team decides log backups are needed. |
| Differential refused: "no non-copy-only full backup" | Only copy-only fulls exist (the default) | Add a non-copy-only FULL schedule to the plan, after acknowledging the chain impact. |
| "Acknowledge the chain impact" | The plan has LOG / DIFF / normal FULL schedules | Edit the plan → Chain impact. Coordinate with any other backup tool that relies on the same log chain. |
| Job **PartialSuccess** | An *Optional* destination failed; all Required destinations succeeded | Open the job and fix the destination. **Retry** re-sends to the failed destinations only (no new SQL backup). |
| **WaitingForDevice** | The USB disk for a USB destination is not connected | Connect the disk. It is recognized by volume ID, even under a different drive letter. |
| Compression shows **"kept native"** | The external archive would have saved less than the configured minimum (default 5 %) over the native-compressed `.bak` | Expected. Already-compressed data does not shrink further. Lower the threshold or use Native only. |
| 7z format unavailable | 7-Zip executable missing | Repair the installation (7-Zip ships in `service\tools\7zip`) or install 7-Zip. Plans fall back to Zstandard. |
| "Not enough staging space" | Staging free space below the size estimate | Free space, move the staging folder (Settings), or lower *Max concurrent backups*. |

## Cloud destinations

| Symptom | Fix |
|---|---|
| "Authorization expired" (`invalid_grant`) | Reconnect the account in **Storage → Cloud accounts**. Google refresh tokens of apps in "testing" mode expire after 7 days: publish the OAuth app. |
| Google folder picker shows no folders | With the `drive.file` scope only folders created by SkyNova are visible. Use **Create folder**. |
| Verification "size-only" | The provider gave no checksum that SkyNova could compare after a restart. Enable *Download to verify cloud copies without checksum* in the plan for full verification (costs bandwidth). |

## Restore

| Symptom | Fix |
|---|---|
| "Database already exists" | Choose a new name (the default). Overwriting requires the typed name plus an Administrator approval token (*Request overwrite approval*), and is audited. |
| Point-in-time not available | The log chain has a gap or does not reach the requested time. The analysis shows the latest recoverable point. |
| Encrypted backup cannot be read | The key is missing on this machine. Import the recovery kit (*Security → Encryption keys → Import*). |

## Service

| Symptom | Fix |
|---|---|
| App shows "Service not reachable" | `services.msc` → start **SkyNova Backup Service**; check the Event Log and service logs. |
| "has no role in SkyNova Backup Center" | Ask an Administrator to assign a role (Security → Users). Local administrators must start the app elevated to be recognized as Administrators under UAC. |
| Catalog corrupted (diagnostics: integrity check failed) | Stop the service, restore the newest `%ProgramData%\SkyNova\db-backups\skynova-*.db` as `skynova.db`, start the service, then run **Catalog → Rebuild from destinations** to add newer backups from manifests. |
