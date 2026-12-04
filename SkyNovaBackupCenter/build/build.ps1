<#
.SYNOPSIS
  Builds, tests, publishes and packages SkyNova Backup Center on Windows.

.DESCRIPTION
  1. dotnet restore / build (Release)
  2. dotnet test (unit tests; integration tests run when SKYNOVA_IT_SQL_HOST points to a lab SQL Server)
  3. dotnet publish  -> artifacts\publish\app and artifacts\publish\service (self-contained win-x64)
  4. copies 7-Zip (7za.exe + license) into the service tools folder (download from 7-zip.org if not present)
  5. compiles the Inno Setup installer -> artifacts\installer\SkyNova.Backup.Center.Setup.exe
  Optional: code-signs executables and the installer when -SignCertThumbprint is given.

.EXAMPLE
  .\build\build.ps1 -Version 1.0.0
#>
param(
    [string]$Version = "1.0.0",
    [switch]$SkipTests,
    [string]$SignCertThumbprint,
    [string]$InnoSetupCompiler = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    [string]$SevenZipExtraZip   # optional local path to 7z*-extra.7z / 7za.exe package
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root "artifacts"
$publish = Join-Path $artifacts "publish"
Remove-Item -Recurse -Force $publish -ErrorAction SilentlyContinue

Push-Location $root
try {
    dotnet --version
    dotnet restore SkyNova.BackupCenter.sln
    dotnet build SkyNova.BackupCenter.sln -c Release --no-restore -p:Version=$Version
    if ($LASTEXITCODE) { throw "Build failed" }

    if (-not $SkipTests) {
        dotnet test SkyNova.BackupCenter.sln -c Release --no-build --logger "trx;LogFileName=results.trx" --results-directory (Join-Path $artifacts "test-results")
        if ($LASTEXITCODE) { throw "Tests failed - the installer is not produced from a failing build." }
    }

    $common = @("-c", "Release", "-r", "win-x64", "--self-contained", "true", "-p:Version=$Version", "-p:PublishReadyToRun=true", "-p:DebugType=embedded")
    dotnet publish src\SkyNova.App\SkyNova.App.csproj @common -o (Join-Path $publish "app")
    if ($LASTEXITCODE) { throw "Publish (app) failed" }
    dotnet publish src\SkyNova.Backup.Service\SkyNova.Backup.Service.csproj @common -o (Join-Path $publish "service")
    if ($LASTEXITCODE) { throw "Publish (service) failed" }

    # 7-Zip command line (LGPL) for the 7z archive format. Without it plans fall back to Zstandard.
    $tools = Join-Path $publish "service\tools\7zip"
    New-Item -ItemType Directory -Force $tools | Out-Null
    $local7za = Join-Path $root "third_party\7zip\7za.exe"
    if (Test-Path $local7za) {
        Copy-Item (Join-Path $root "third_party\7zip\*") $tools -Recurse -Force
    } elseif ($SevenZipExtraZip -and (Test-Path $SevenZipExtraZip)) {
        Copy-Item $SevenZipExtraZip $tools
    } else {
        Write-Warning "7-Zip (7za.exe) not found in third_party\7zip. The 7z format will be unavailable until 7-Zip is installed on the server."
    }

    if ($SignCertThumbprint) {
        $files = Get-ChildItem $publish -Recurse -Include "SkyNova*.exe","SkyNova*.dll"
        & signtool.exe sign /sha1 $SignCertThumbprint /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 $files.FullName
        if ($LASTEXITCODE) { throw "Signing failed" }
    }

    if (-not (Test-Path $InnoSetupCompiler)) { throw "Inno Setup 6 not found at $InnoSetupCompiler (https://jrsoftware.org/isinfo.php)" }
    & $InnoSetupCompiler "/DAppVersion=$Version" (Join-Path $root "installer\SkyNovaBackupCenter.iss")
    if ($LASTEXITCODE) { throw "Installer compilation failed" }

    $setup = Join-Path $artifacts "installer\SkyNova.Backup.Center.Setup.exe"
    if ($SignCertThumbprint) {
        & signtool.exe sign /sha1 $SignCertThumbprint /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 $setup
    }
    Get-FileHash $setup -Algorithm SHA256 | Format-List
    Write-Host "Done: $setup"
}
finally { Pop-Location }
