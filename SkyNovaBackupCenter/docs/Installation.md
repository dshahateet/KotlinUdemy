# Installation

## Requirements

| Item | Requirement |
|---|---|
| OS (Backup Center) | Windows 10 1809+, Windows 11, Windows Server 2019 / 2022 / 2025 (x64) |
| Runtime | None. The installer ships self-contained .NET 10 binaries. |
| SQL Server (sources) | SQL Server 2012 or later. Express is supported (it has no native backup compression; SkyNova compresses instead). |
| Disk | A local staging disk with free space of at least about 1.1 × your largest database backup |
| Network | TCP to each SQL Server (default 1433). SMB to staging and network destinations. HTTPS to Google / Microsoft for cloud destinations. |

## Install

1. Run `SkyNova.Backup.Center.Setup.exe` as an administrator.
2. The installer copies the program and registers **SkyNova.Backup.Service** with:
   - delayed automatic start;
   - recovery that restarts it after 1, 2 and 5 minutes.
3. Start **SkyNova Backup Center**. The **First-Run Wizard** opens.

### Upgrade, repair and uninstall

- **Upgrade:** run the newer setup. It stops the service (running stages are persisted), keeps a copy of the previous binaries, installs and restarts the service. If the new service does not start, the previous binaries are restored automatically.
- **Repair:** run the same setup again.
- **Uninstall:** removes the program and the service only.
  - `%ProgramData%\SkyNova` (catalog, configuration, keys, logs) is kept.
  - No backup file on any destination is touched.

## Service account

The service runs as **LocalSystem** by default. On network shares it authenticates as the computer account (`DOMAIN\BACKUPCENTER$`). Two options:

- **Recommended in domains:** grant the computer account (or a group containing it) **Modify** on the staging shares and network destinations, at both share and NTFS level.
- **Alternatively:** run the service as a gMSA or a dedicated domain account (`services.msc` → *Log On*). That account must:
  - have **Modify** on `%ProgramData%\SkyNova`;
  - have access to the shares;
  - be a local Administrator only if you need the DPAPI LocalMachine store to be shared with administrators (it is not required otherwise).

No sysadmin rights are required anywhere (see *SQL Server permissions* below).

## Staging: how SQL Server hands the backup to the Backup Center

SQL Server writes backup files **as its own service account, on its own machine**. SkyNova never uses `xp_cmdshell`. Pick one mode per server:

| Mode | SQL Server writes to | Backup Center reads from | Typical use |
|---|---|---|---|
| **Direct UNC share** | `\\backupcenter\SkyNovaStaging\SQL01` | the same UNC path | A share on the Backup Center machine or a NAS |
| **Server-local folder + share** | `D:\SkyNovaStaging` (local on the SQL Server) | `\\sql01\SkyNovaStaging$` | Fastest BACKUP: local disk |
| **Same machine** | `D:\SkyNovaStaging` | `D:\SkyNovaStaging` | Backup Center installed on the SQL Server |

Permissions:

- **SQL Server service account** (for example `NT SERVICE\MSSQLSERVER`, or the computer account `SQL01$` for remote shares): **Modify** on the staging folder.
- **SkyNova service account:** **Modify** on the same folder or share.
- **Mapped drive letters are not supported**, because Windows services cannot see them. Use UNC paths.

Use **SQL Servers → Test staging** in the app. It checks the connection, the BACKUP permission, and that the Backup Center can create and delete a file in the folder. No backup is taken. The first real backup confirms that SQL Server itself can write there.

## SQL Server permissions (least privilege)

| Purpose | Permission |
|---|---|
| Discovery and monitoring | `VIEW SERVER STATE` and `VIEW ANY DATABASE` (or the default public visibility) |
| Backups | `db_backupoperator` in each protected database |
| msdb history (header checks, differential base) | `SELECT` on `msdb.dbo.backupset` (granted to public by default) |
| Restore (Restore Center, restore tests) | `dbcreator` on the target or test server, and `db_owner` of restored databases (automatic for the creator) |

`sysadmin` is **not** required. The diagnostics page warns when a login is sysadmin.

```sql
-- example (run per database by a DBA)
USE [MyDb]; CREATE USER [DOMAIN\svc-skynova] FOR LOGIN [DOMAIN\svc-skynova]; ALTER ROLE db_backupoperator ADD MEMBER [DOMAIN\svc-skynova];
```

## Production safety checklist (before the first real backup)

1. Test everything in an isolated environment first: a lab SQL Server and lab destinations.
2. Leave retention **disabled** until you have reviewed the preview.
3. Keep copy-only FULL backups (the default) if another tool owns the log chain. Enable DIFF/LOG plans only after acknowledging the chain impact with the DBA team.
4. Configure a dedicated restore-test server (never production) and run a restore test.
5. Export the **encryption recovery kit** and the **configuration** to offline media.
6. Confirm the first production backup explicitly (the app asks for it).

## Firewall

No inbound ports are opened on the Backup Center. The named pipe is local-only (the NETWORK SID is denied).
