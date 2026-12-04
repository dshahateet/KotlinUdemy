# Third-party notices

SkyNova Backup Center includes or depends on the following third-party components. Each is used under its own license; full license texts are available at the linked project sites and in the respective NuGet packages.

| Component | Version | License | Used for |
|---|---|---|---|
| .NET runtime and Microsoft.Extensions.* (Hosting, Hosting.WindowsServices, DependencyInjection, Http, Logging, Options, Configuration.Json) | 10.0.x | MIT | Runtime, hosting, DI |
| Microsoft.Data.SqlClient | 7.1.2 | MIT | SQL Server connectivity |
| Microsoft.Data.Sqlite (and SQLitePCLRaw / SQLite) | 10.0.15 | MIT (SQLite: public domain) | Local catalog |
| System.Security.Cryptography.ProtectedData / Pkcs, System.Management, System.ServiceProcess.ServiceController | 10.0.15 | MIT | DPAPI, crypto, WMI, service control |
| ZstdSharp.Port | 0.9.1 | MIT | Zstandard compression |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | MVVM infrastructure |
| Serilog.Extensions.Hosting, Serilog.Sinks.File, Serilog.Formatting.Compact | 10.0.0 / 7.0.0 / 3.0.0 | Apache-2.0 | Structured logging |
| MailKit / MimeKit | 4.18.2 | MIT | E-mail notifications |
| ClosedXML (and DocumentFormat.OpenXml) | 0.105.1 | MIT | Excel export |
| PDFsharp-MigraDoc | 6.2.4 | MIT | PDF export |
| 7-Zip command line (`7za.exe`), redistributed in `service\tools\7zip` | 23.x or later | GNU LGPL 2.1 (+ BSD-3 for some code) | 7z / LZMA2 archives. Source: https://www.7-zip.org. The `7za` standalone build contains no unRAR code. |
| xunit.v3, xunit.runner.visualstudio, Microsoft.NET.Test.Sdk (tests only, not redistributed) | 3.2.2 / 3.1.5 / 18.12.0 | Apache-2.0 / MIT | Automated tests |

Fonts: PDF export uses fonts already installed on the machine (Segoe UI or Arial on Windows); no font files are redistributed.

Trademarks: Microsoft, Windows, SQL Server, OneDrive, Google Drive, Telegram and Microsoft Teams are trademarks of their respective owners. SkyNova Backup Center uses only their official public APIs and is not affiliated with or endorsed by them.
