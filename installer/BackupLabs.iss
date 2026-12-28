; Inno Setup script for Backup Labs, modelled on File Labs'. Build it through build.ps1, which
; publishes the app first and passes the version in.

#define AppName "Backup Labs"
#define AppExe "BackupLabs.exe"
#define AppPublisher "Protagonist Labs"

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

[Setup]
; Never change AppId: it is what ties an update to the installation it replaces.
AppId={{3B9E6A12-8C4D-4F7B-A1E5-6D2F0B8C9E34}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion={#AppVersion}

; Per machine since 1.6.0, in the studio's common folder (vault: Ecosistem-v3-foldere.md): installing and every
; update ask for UAC. Start with Windows stays per user (HKCU), written by the app. The code at the end moves the
; data and replaces the old per-user installation.
PrivilegesRequired=admin
DefaultDirName={autopf}\ProtagonistLabs\{#AppName}
; the user's data and the old per-user install are handled on purpose, for the user who runs setup
UsedUserAreasWarning=no
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}

ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

; .bkl backups get the app's icon and open in it; Explorer is told to redraw them.
ChangesAssociations=yes

CloseApplications=force
RestartApplications=no

OutputDir=..\dist
OutputBaseFilename=BackupLabs-{#AppVersion}-setup
SetupIconFile=..\app.ico
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; the build passes the "certum" sign tool when the certificate is there; Inno signs the installer and the uninstaller
#ifdef Signed
SignTool=certum
SignedUninstaller=yes
#endif

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Files]
Source: "..\dist\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; what a silent install starts when the app sat in the notification area: explorer.exe passes no arguments, a shortcut does
Name: "{app}\{#AppName} tray"; Filename: "{app}\{#AppExe}"; Parameters: "--tray"
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; Backups (.bkl) open in Backup Labs, on its Restore panel, for every user like the install (HKA = HKLM here; the
; old per-user keys are removed in the code below, or they would win over these). --open, not a bare path: a bare
; path means "back this up" (File Labs' handoff).
Root: HKA; Subkey: "Software\Classes\.bkl"; ValueType: string; ValueName: ""; ValueData: "BackupLabs.Backup"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKA; Subkey: "Software\Classes\BackupLabs.Backup"; ValueType: string; ValueName: ""; ValueData: "Backup Labs backup"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\BackupLabs.Backup\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#AppExe},0"
Root: HKA; Subkey: "Software\Classes\BackupLabs.Backup\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" --open ""%1"""

[UninstallDelete]
; what the update task downloaded, and its log (AutoInstall.cs)
Type: filesandordirs; Name: "{app}\updates"

[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent runasoriginaluser
; an update from inside the app or from Launchpad is silent: start the new version again, as the user, not elevated. Through
; explorer.exe, because runasoriginaluser alone only works when Setup asked for UAC itself, and Launchpad's elevated copy doesn't.
Filename: "{win}\explorer.exe"; Parameters: """{app}\{#AppExe}"""; Flags: nowait runasoriginaluser; Check: ComesBackOpen
Filename: "{win}\explorer.exe"; Parameters: """{app}\{#AppName} tray.lnk"""; Flags: nowait runasoriginaluser; Check: ComesBackInTray

[Code]
{ How the app was before Setup closed it, so that a silent install (the app's own update, or Launchpad's) leaves it the same
  way: a window comes back as a window, an app that sat in the notification area goes back there, a closed one stays closed. }
function FindWindowExW(Parent, After: HWND; ClassName, Title: Cardinal): HWND; external 'FindWindowExW@user32.dll stdcall';
function IsWindowVisible(Wnd: HWND): BOOL; external 'IsWindowVisible@user32.dll stdcall';
function GetWindowTextW(Wnd: HWND; Text: String; Max: Integer): Integer; external 'GetWindowTextW@user32.dll stdcall';
function GetWindowThreadProcessId(Wnd: HWND; var ProcessId: Cardinal): Cardinal; external 'GetWindowThreadProcessId@user32.dll stdcall';
function OpenProcess(Access: Cardinal; Inherit: BOOL; ProcessId: Cardinal): THandle; external 'OpenProcess@kernel32.dll stdcall';
function QueryFullProcessImageNameW(Process: THandle; Flags: Cardinal; Name: String; var Size: Cardinal): BOOL; external 'QueryFullProcessImageNameW@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL; external 'CloseHandle@kernel32.dll stdcall';

var
  WasRunning, WasOpen, Stopped: Boolean;
  Sessions: String;

procedure NoteWindows(Exe: String);
var
  Wnd: HWND;
  ProcessId, Size: Cardinal;
  Process: THandle;
  Name, Title: String;
begin
  Wnd := FindWindowExW(0, 0, 0, 0);
  while Wnd <> 0 do
  begin
    ProcessId := 0;
    GetWindowThreadProcessId(Wnd, ProcessId);
    Process := OpenProcess($1000, False, ProcessId);  { PROCESS_QUERY_LIMITED_INFORMATION }
    if Process <> 0 then
    begin
      Size := 1024;
      Name := StringOfChar(' ', Size);
      if QueryFullProcessImageNameW(Process, 0, Name, Size) then if CompareText(ExtractFileName(Copy(Name, 1, Size)), Exe) = 0 then
      begin
        { only the main window, known by its title: the app has it even while hidden in the tray, a --mcp process has none,
          and an alert, the update dialog or What's new on screen don't make it open }
        Title := StringOfChar(' ', 64);
        if Copy(Title, 1, GetWindowTextW(Wnd, Title, 64)) = '{#AppName}' then
        begin
          WasRunning := True;
          if IsWindowVisible(Wnd) then WasOpen := True;  { on the screen or minimized }
        end;
      end;
      CloseHandle(Process);
    end;
    Wnd := FindWindowExW(0, Wnd, 0, 0);
  end;
end;

function ComesBackOpen(): Boolean;
begin
  Result := WizardSilent and WasOpen;
end;

function ComesBackInTray(): Boolean;
begin
  Result := WizardSilent and WasRunning and not WasOpen;
end;

const
  OldKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{3B9E6A12-8C4D-4F7B-A1E5-6D2F0B8C9E34}_is1';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

{ Updates that install by themselves (AutoInstall.cs): the task goes with the app. Without it there is nothing to delete. }
procedure RemoveUpdateTask();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\schtasks.exe'), '/Delete /F /TN "\Protagonist Labs\Backup Labs update"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  RegDeleteValue(HKLM, 'SOFTWARE\ProtagonistLabs\Backup Labs', 'InstallsUpdates');
  RegDeleteKeyIfEmpty(HKLM, 'SOFTWARE\ProtagonistLabs\Backup Labs');
  RegDeleteKeyIfEmpty(HKLM, 'SOFTWARE\ProtagonistLabs');
end;

{ The app writes its own "Start with Windows" entry; don't leave it pointing at a deleted exe. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then RemoveUpdateTask();
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKEY_CURRENT_USER, RunKey, 'Backup Labs');
end;

{ Setup cannot replace files the running app holds open, and the app hides in the tray instead of
  closing, so stop it first. The exe name is specific enough to kill only this app. }
procedure StopApp();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(300);
end;

function IsEmptyDir(Dir: String): Boolean;
var
  F: TFindRec;
begin
  Result := True;
  if FindFirst(Dir + '\*', F) then
  try
    repeat
      if (F.Name <> '.') and (F.Name <> '..') then begin Result := False; Exit; end;
    until not FindNext(F);
  finally
    FindClose(F);
  end;
end;

{ The data folder, %APPDATA%\BackupLabs -> %APPDATA%\ProtagonistLabs\Backup Labs: the same rule as the app's
  Ecosystem.DataFolder, which runs at every start too. A rename, never a copy; a new folder that already holds
  something is never mixed with the old one; a rename that fails leaves both as they are (the app retries). }
procedure MoveData();
var
  Old, New: String;
begin
  Old := ExpandConstant('{userappdata}\BackupLabs');
  New := ExpandConstant('{userappdata}\ProtagonistLabs\Backup Labs');
  if not DirExists(Old) then Exit;
  if DirExists(New) then
  begin
    if not IsEmptyDir(New) then Exit;
    RemoveDir(New);
  end;
  ForceDirectories(ExpandConstant('{userappdata}\ProtagonistLabs'));
  if not RenameFile(Old, New) then
    Log('Backup Labs data not moved (the app will try again at its start): ' + Old);
end;

{ Up to 1.5.0 Backup Labs installed per user, in %LOCALAPPDATA%\Programs\Backup Labs, with the same AppId in HKCU.
  Its data is moved first (above); then its program folder, shortcuts, uninstall entry and .bkl keys go. Its own
  uninstaller is not run: it would delete the Start with Windows entry, which is repointed below instead. }
procedure RemoveOldInstall();
var
  Dir, Value: String;
begin
  if RegQueryStringValue(HKEY_CURRENT_USER, OldKey, 'InstallLocation', Dir) then
  begin
    Dir := RemoveBackslashUnlessRoot(Dir);
    { only a folder that really is the old Backup Labs, never wherever a damaged key might point }
    if (CompareText(Dir, RemoveBackslashUnlessRoot(ExpandConstant('{app}'))) <> 0) and FileExists(Dir + '\{#AppExe}') then
      DelTree(Dir, True, True, True);
    RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, OldKey);
  end;
  DelTree(ExpandConstant('{userprograms}\{#AppName}'), True, True, True);
  DeleteFile(ExpandConstant('{userdesktop}\{#AppName}.lnk'));
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\BackupLabs.Backup');
  if RegQueryStringValue(HKEY_CURRENT_USER, 'Software\Classes\.bkl', '', Value) and (Value = 'BackupLabs.Backup') then
    RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\.bkl');
  { Start with Windows, when it was on: the new exe, so the next sign-in starts it even before the app runs again }
  if RegValueExists(HKEY_CURRENT_USER, RunKey, 'Backup Labs') then
    RegWriteStringValue(HKEY_CURRENT_USER, RunKey, 'Backup Labs', '"' + ExpandConstant('{app}\{#AppExe}') + '" --tray');
end;

{ The sessions where the app runs, each marked by the app itself (Program.Main) since 1.15.0.
  ponytail: looks up to session 4096; Windows counts them up from 1 at every start. }
function RunningSessions(): String;
var
  I: Integer;
begin
  Result := '';
  for I := 1 to 4096 do
    if CheckForMutexes('Global\limburatorul.BackupLabs.Session' + IntToStr(I)) then Result := Result + IntToStr(I) + ',';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  { Stopping the app would cut off its backup, restore or clone. The app holds this while one runs (Program.BusyMark);
    the app's own update (/WAIT=1) waits for its end, any other install ends here, with nothing changed. }
  if ExpandConstant('{param:wait|0}') = '1' then
    while CheckForMutexes('Global\limburatorul.BackupLabs.Busy') do Sleep(1000);
  if CheckForMutexes('Global\limburatorul.BackupLabs.Busy') then
  begin
    Result := 'Backup Labs is running a backup, a restore or a clone. Wait for it to finish, then run Setup again.';
    Exit;
  end;
  NoteWindows('{#AppExe}');
  Sessions := RunningSessions();
  StopApp();
  Stopped := True;
  MoveData();
  Result := '';
end;

{ Run by the update task or by a remote management tool (Action1), Setup is SYSTEM and sees none of the users' windows: the app
  itself goes back to the sessions where it ran (run by anyone else, --return does nothing). Here and not in [Run], so that it
  also comes back after an installation that failed. }
procedure DeinitializeSetup();
var
  ResultCode: Integer;
begin
  if Stopped and (Sessions <> '') then
    Exec(ExpandConstant('{app}\{#AppExe}'), '--return ' + Sessions, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then RemoveOldInstall();
end;

function InitializeUninstall(): Boolean;
begin
  StopApp();
  Result := True;
end;
