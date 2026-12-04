# Security

## Secrets

| Secret | Where it is stored | Notes |
|---|---|---|
| SQL login passwords, share credentials | `%ProgramData%\SkyNova\secrets\secrets.dat`, each value DPAPI-protected (LocalMachine) and bound to its reference | Passwords travel only over the local, ACL-protected pipe and are written to the store immediately. They are never returned to the UI. |
| OAuth refresh tokens and client secrets (Google, Microsoft) | same | Access tokens are kept in memory only. Upload-session URLs (which act as bearer tokens) are stored as secrets for resume. |
| Notification secrets (SMTP password, bot token, webhook URL) | same | |
| Archive encryption keys (256-bit) | KeyVault entries in the same store | Exported only inside a passphrase-protected **recovery kit** (PBKDF2-SHA256, 600 000 iterations + AES-256-GCM). |

The following never contain secrets: the SQLite catalog, manifests, logs, reports, file names, process command lines (7-Zip receives no password; encryption is done in-process) and the diagnostic package (it is redacted with every known secret value).

## Archive encryption (`.snx`)

- AES-256-GCM in 1 MiB chunks.
- Each chunk's nonce is derived from a per-file random prefix plus the chunk index. The header and the chunk index are authenticated.
- Truncation, reordering, appending and dropping chunks are all detected.
- The format is documented in `docs/security-file-format.md`.
- **Without the key there is no recovery.** Export the recovery kit and keep it offline, separate from the backups.

## Transport

- **SQL Server:** `Encrypt=Mandatory` by default (`Strict` is available for TDS 8). Trusting a self-signed certificate is a per-server opt-in and is shown as a warning.
- **Cloud and webhooks:** HTTPS only.
- **Email:** STARTTLS or SMTPS (MailKit).
- **IPC:** a local named pipe, NETWORK denied. The caller is identified by impersonation.

## Roles (RBAC)

| Role | Can |
|---|---|
| Read Only Viewer | View dashboards, jobs, catalog and reports |
| Restore Operator | + analyze and run restores to new databases, run restore tests |
| Backup Operator | + run backups, edit and run plans, test servers and destinations, cancel and retry jobs |
| Administrator | + servers, destinations, cloud accounts, retention approval, overwrite approvals, users, keys, settings, configuration import/export |

- Members of the local **Administrators** group always have the Administrator role (bootstrap and break-glass); their actions are audited like everyone else's.
- Assign roles to accounts (`DOMAIN\user`) or groups (`group:DOMAIN\group`) in *Security*.

## Audit trail

Every state-changing action is written to the `audit` table with the caller's Windows identity. This includes failed and refused attempts. Each entry is chained: `hash = SHA-256(previous hash ‖ canonical fields)`. *Security → Verify audit chain* (and the diagnostics page) detects edited or deleted entries.

## Ransomware awareness

- **Keep one copy offline or immutable.** Use a USB rotation destination (identified by volume ID) or a destination with immutability enforced by the storage itself (for example WORM or object lock). The DR page scores the 3-2-1-1-0 rule.
- **Shares:** the service account needs Modify only on the staging and destination shares. Do not give interactive users write access to them.
- **Unrecognized files:** retention never deletes files it did not create (files that are not in the catalog). A sudden size or compression-ratio anomaly shows up on the dashboard trends.
- **Recovery kit:** keep the recovery kit and a configuration export offline.

## Production safety

See *Installation → Production safety checklist*. The engine enforces these rules in code:

- no recovery-model changes;
- no `xp_cmdshell` and no `sp_configure`;
- no restore over an existing database without a typed confirmation plus a one-time Administrator approval;
- retention only after explicit approval;
- restore-test drops only of databases the product created and marked.
