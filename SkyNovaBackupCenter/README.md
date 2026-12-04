# SkyNova Backup Center

**Enterprise SQL Server Backup, Compression & Disaster Recovery System** for Windows.

SkyNova Backup Center has two parts. A Windows service (`SkyNova.Backup.Service`) takes native SQL Server backups, compresses and encrypts them, and distributes them to local, network, USB, Google Drive and OneDrive destinations. It verifies every copy, catalogs it and runs restores and restore tests. A WPF desktop application (English and Arabic, light and dark themes) manages and monitors the service.

| | |
|---|---|
| Stack | C# 14, .NET 10, WPF + MVVM (CommunityToolkit.Mvvm), Microsoft.Data.SqlClient, SQLite, Serilog, Windows service, named-pipe IPC |
| Targets | Windows 10, Windows 11, Windows Server 2019 / 2022 / 2025 (x64) |
| Installer | `SkyNova.Backup.Center.Setup.exe` (Inno Setup: install, upgrade with rollback, repair, uninstall that keeps all data) |

## Repository layout

```
src/
  SkyNova.Core            domain model, abstractions, scheduling/DST, naming, LSN chain analysis, retention, smart compression
  SkyNova.Data            SQLite catalog, migrations, repositories, hash-chained audit log
  SkyNova.SqlServer       BACKUP/RESTORE/VERIFYONLY/HEADERONLY/FILELISTONLY/CHECKDB, discovery, connection diagnostics
  SkyNova.Compression     Zstandard, GZIP, ZIP64, 7z/LZMA2, SHA-256 streaming, sampling, benchmark
  SkyNova.Security        DPAPI secret store, KeyVault + recovery kit, AES-256-GCM artifact encryption, redaction, RBAC policy
  SkyNova.Storage         Local, UNC, USB (volume id), Google Drive (resumable), OneDrive (upload sessions), OAuth PKCE
  SkyNova.Engine          backup lifecycle, scheduler, executor, transfers, catalog/manifests, retention, restore, restore tests
  SkyNova.Ipc             API contract + named-pipe transport with role checks
  SkyNova.Notifications   Email, Telegram, Teams, Webhook, Windows
  SkyNova.Reporting       CSV, Excel and PDF exporters
  SkyNova.Backup.Service  Windows service host + API implementation
  SkyNova.App             WPF desktop application
tests/                    unit, integration (real SQL Server), engine end-to-end and service system tests
installer/                Inno Setup script
build/                    build.ps1 (Windows: test → publish → installer), build.sh (CI on Linux)
docs/                     Architecture, Installation, User Manual, Security, Troubleshooting, Disaster Recovery, Test Report
```

## Building

**Windows** (produces the installer):

```powershell
.\build\build.ps1 -Version 1.0.0          # needs the .NET 10 SDK and Inno Setup 6; optional: -SignCertThumbprint
```

**Linux CI** (compiles everything and runs every test that can run on Linux):

```bash
./build/build.sh
```

The integration, end-to-end and system tests need a **lab** SQL Server. The defaults match a Docker container:

```bash
docker run -d --name sql1 -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD='<lab password>' \
  -p 14333:1433 -v /srv/skynova-share:/share mcr.microsoft.com/mssql/server:2022-latest
export SKYNOVA_IT_SQL_PASSWORD='<lab password>'
```

Never point tests at a production server. The tests create and drop their own uniquely named databases only.

## Safety principles (non-negotiable)

- Native `BACKUP` only. The product never changes recovery models or server configuration and never uses `xp_cmdshell`.
- **Copy-only FULL is the default.** DIFF, LOG and non-copy-only FULL backups need an explicit chain-impact acknowledgement.
- Restores go to a **new** database by default. Overwriting needs the typed name plus a one-time Administrator approval, and is audited.
- Retention is **off by default**. When enabled it is preview-first and approval-based, and never removes the last good backup, chain dependencies, locked backups or files it did not create.
- Secrets live only in the DPAPI-protected store and never in logs, manifests, file names or command lines.

## Documentation

- [Architecture](docs/Architecture.md)
- [Installation](docs/Installation.md)
- [User Manual](docs/UserManual.md)
- [Security](docs/Security.md)
- [Troubleshooting](docs/Troubleshooting.md)
- [Disaster Recovery](docs/DisasterRecovery.md)
- [Test Report](docs/TestReport.md)
- [Encrypted file format](docs/security-file-format.md)
- [Third-party notices](THIRD-PARTY-NOTICES.md)

---

## نظرة سريعة (بالعربية)

**SkyNova Backup Center** نظام نسخ احتياطي واستعادة لقواعد بيانات SQL Server على Windows. يتكوّن من خدمة Windows تعمل في الخلفية تتولّى ما يلي:

- النسخ الأصلي `BACKUP`؛
- الضغط على مستويين؛
- التشفير AES-256؛
- التوزيع إلى وجهات متعددة: محلية، ومشاركة شبكة، وUSB، وGoogle Drive، وOneDrive؛
- التحقق والفهرسة والاستعادة واختبار الاستعادة الآلي.

ويرافقها تطبيق سطح مكتب بالعربية والإنجليزية يدعم الاتجاه من اليمين إلى اليسار.

مبادئ الأمان:

- النسخ الافتراضي **Copy-only**.
- لا يُغيَّر Recovery Model، ولا تُعدَّل إعدادات الخادم، ولا يُستخدم `xp_cmdshell`.
- لا استعادة فوق قاعدة موجودة إلا بموافقة صريحة من المسؤول مع كتابة اسم القاعدة.
- سياسة الحذف معطّلة افتراضياً، وتعمل بالمعاينة ثم الموافقة.

**قبل الاستخدام على بيئة الإنتاج:** يجب اجتياز اختبارات الأمان والاستعادة في بيئة معزولة. راجع `docs/Installation.md` و`docs/TestReport.md`.
