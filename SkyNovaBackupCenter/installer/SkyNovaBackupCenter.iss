; ---------------------------------------------------------------------------------------------
;  SkyNova Backup Center – Windows installer (Inno Setup 6.3+)
;  Output: SkyNova.Backup.Center.Setup.exe
;
;  * Installs the desktop application and the Windows service "SkyNova.Backup.Service".
;  * Service: delayed automatic start, restart-on-failure recovery, runs as LocalSystem by default
;    (change to a gMSA / domain account in services.msc when network shares require it – see docs/Installation.md).
;  * Upgrade: stops the service, keeps a copy of the previous binaries, installs, restarts the service.
;    If the new service does not start, the previous binaries are restored and the old service is started (rollback).
;  * Repair: run the same setup again ("Repair" re-copies all files and re-registers the service).
;  * Uninstall: removes program files and the service only. NEVER deletes %ProgramData%\SkyNova (catalog,
;    configuration, keys, logs) and never touches any backup file on any destination.
;
;  Build: build\build.ps1 publishes both executables into artifacts\publish\{app,service} and then runs
;         ISCC.exe installer\SkyNovaBackupCenter.iss /DAppVersion=1.0.0
; ---------------------------------------------------------------------------------------------

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#define AppName "SkyNova Backup Center"
#define ServiceName "SkyNova.Backup.Service"
#define ServiceDisplay "SkyNova Backup Service"
#define AppExe "SkyNova.Backup.Center.exe"
#define ServiceExe "SkyNova.Backup.Service.exe"
#define PublishRoot "..\artifacts\publish"

[Setup]
AppId={{6F0D6E52-0C59-4B5B-9C1E-5B7A3E0B2C11}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=SkyNova
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\SkyNova\Backup Center
DefaultGroupName=SkyNova Backup Center
DisableProgramGroupPage=yes
OutputDir=..\artifacts\installer
OutputBaseFilename=SkyNova.Backup.Center.Setup
SetupIconFile=..\src\SkyNova.App\Assets\skynova.ico
UninstallDisplayIcon={app}\app\{#AppExe}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
; Windows 10 1809+ / Server 2019+
MinVersion=10.0.17763
CloseApplications=yes
RestartApplications=no
SetupLogging=yes
LicenseFile=..\LICENSE.txt
UsePreviousAppDir=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
#if FileExists(CompilerPath + "Languages\Arabic.isl")
Name: "ar"; MessagesFile: "compiler:Languages\Arabic.isl"
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Dirs]
; Data folder: SYSTEM + Administrators full control only (catalog, secrets and logs live here).
Name: "{commonappdata}\SkyNova"; Permissions: admins-full system-full; Flags: uninsneveruninstall
Name: "{commonappdata}\SkyNova\Staging"; Permissions: admins-full system-full; Flags: uninsneveruninstall

[Files]
Source: "{#PublishRoot}\app\*"; DestDir: "{app}\app"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PublishRoot}\service\*"; DestDir: "{app}\service"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}\app"; Flags: ignoreversion
Source: "..\LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\docs\*.md"; DestDir: "{app}\docs"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\app\{#AppExe}"
Name: "{group}\Documentation"; Filename: "{app}\docs"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\app\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\app\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\sc.exe"; Parameters: "stop {#ServiceName}"; Flags: runhidden waituntilterminated; RunOnceId: "StopService"
Filename: "{sys}\sc.exe"; Parameters: "delete {#ServiceName}"; Flags: runhidden waituntilterminated; RunOnceId: "DeleteService"

[UninstallDelete]
; Program files only. %ProgramData%\SkyNova (catalog, keys, configuration) is intentionally kept.
Type: filesandordirs; Name: "{app}\service.previous"

[Code]
const
  SvcName = '{#ServiceName}';

function Sc(const Params: String): Integer;
var
  Code: Integer;
begin
  if not Exec(ExpandConstant('{sys}\sc.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Code := -1;
  Result := Code;
end;

function ServiceExists(): Boolean;
begin
  Result := Sc('query ' + SvcName) = 0;
end;

function WaitForServiceState(const State: String; Seconds: Integer): Boolean;
var
  i, Code: Integer;
  OutFile: String;
  Lines: TArrayOfString;
  j: Integer;
begin
  Result := False;
  OutFile := ExpandConstant('{tmp}\svcstate.txt');
  for i := 1 to Seconds do
  begin
    Exec(ExpandConstant('{cmd}'), '/C sc.exe query ' + SvcName + ' > "' + OutFile + '"', '', SW_HIDE, ewWaitUntilTerminated, Code);
    if LoadStringsFromFile(OutFile, Lines) then
      for j := 0 to GetArrayLength(Lines) - 1 do
        if (Pos('STATE', Lines[j]) > 0) and (Pos(State, Lines[j]) > 0) then
        begin
          Result := True;
          Exit;
        end;
    Sleep(1000);
  end;
end;

procedure StopServiceIfRunning();
begin
  if ServiceExists() then
  begin
    Sc('stop ' + SvcName);
    // The service persists job stages on shutdown; give it time to finish.
    WaitForServiceState('STOPPED', 90);
  end;
end;

function CopyDir(const Src, Dst: String): Boolean;
var
  Code: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\robocopy.exe'), '"' + Src + '" "' + Dst + '" /MIR /R:2 /W:2 /NFL /NDL /NJH /NJS', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code < 8);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  SvcDir: String;
begin
  Result := '';
  StopServiceIfRunning();
  // Keep the previous service binaries for rollback.
  SvcDir := ExpandConstant('{app}\service');
  if DirExists(SvcDir) then
  begin
    DelTree(SvcDir + '.previous', True, True, True);
    if not CopyDir(SvcDir, SvcDir + '.previous') then
      Log('Warning: could not keep a copy of the previous service binaries.');
  end;
end;

procedure RegisterService();
var
  BinPath: String;
begin
  BinPath := ExpandConstant('"{app}\service\{#ServiceExe}"');
  if not ServiceExists() then
    Sc('create ' + SvcName + ' binPath= "' + BinPath + '" start= delayed-auto DisplayName= "{#ServiceDisplay}"')
  else
    Sc('config ' + SvcName + ' binPath= "' + BinPath + '" start= delayed-auto');
  Sc('description ' + SvcName + ' "SkyNova Backup Center engine: SQL Server backups, compression, storage distribution, verification and restore."');
  // Recovery: restart after 1 min, 2 min, 5 min; reset the failure counter after one day.
  Sc('failure ' + SvcName + ' reset= 86400 actions= restart/60000/restart/120000/restart/300000');
  Sc('failureflag ' + SvcName + ' 1');
  // Service SID so ACLs can target NT SERVICE\SkyNova.Backup.Service if a lower-privileged account is configured later.
  Sc('sidtype ' + SvcName + ' unrestricted');
end;

procedure Rollback();
var
  SvcDir: String;
begin
  SvcDir := ExpandConstant('{app}\service');
  if DirExists(SvcDir + '.previous') then
  begin
    Log('Rolling back service binaries to the previous version.');
    Sc('stop ' + SvcName);
    WaitForServiceState('STOPPED', 60);
    CopyDir(SvcDir + '.previous', SvcDir);
    Sc('start ' + SvcName);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    RegisterService();
    Sc('start ' + SvcName);
    if not WaitForServiceState('RUNNING', 60) then
    begin
      Rollback();
      MsgBox('The SkyNova Backup Service did not start. ' +
             'The previous version (if any) was restored. See %ProgramData%\SkyNova\logs and the Windows Event Log.',
             mbError, MB_OK);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    MsgBox('SkyNova Backup Center was removed.' + #13#10 + #13#10 +
           'Your configuration, catalog and encryption keys were kept in ' + ExpandConstant('{commonappdata}\SkyNova') +
           ', and no backup files were deleted from any destination.', mbInformation, MB_OK);
end;
