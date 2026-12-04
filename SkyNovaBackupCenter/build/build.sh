#!/usr/bin/env bash
# Cross-platform CI build: compiles every project (WPF and the Windows service compile through EnableWindowsTargeting) and runs
# every test that can run on Linux. SQL Server integration, engine end-to-end and service system tests run when a lab SQL Server
# is reachable (defaults: tcp:localhost,14333 with share /share in the container = /srv/skynova-share on the host; override with
# SKYNOVA_IT_SQL_HOST / _PORT / _PASSWORD, SKYNOVA_IT_SERVER_SHARE, SKYNOVA_IT_HOST_SHARE); otherwise they are skipped.
# The installer is produced on Windows by build/build.ps1.
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet restore SkyNova.BackupCenter.sln
dotnet build SkyNova.BackupCenter.sln -c Release --no-restore
# The system test starts the real service process; on Linux it needs a linux-x64 build (native SQLite).
dotnet build src/SkyNova.Backup.Service -c Release -r linux-x64 --self-contained false -o artifacts/service-linux
export SKYNOVA_SERVICE_DLL="$PWD/artifacts/service-linux/SkyNova.Backup.Service.dll"
dotnet test SkyNova.BackupCenter.sln -c Release --no-build
