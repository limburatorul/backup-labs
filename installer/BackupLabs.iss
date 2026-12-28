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
; an installation that waits for a backup's end (QueueInstall)
Type: filesandordirs; Name: "{app}\queued"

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
{ Windows' own: Inno's FileCopy fails here, even on a file nothing holds }
function CopyFileW(Source, Target: String; FailIfExists: BOOL): BOOL; external 'CopyFileW@kernel32.dll stdcall setuponly';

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

const
  QueueTask = '"\Protagonist Labs\Backup Labs queued installation"';

function Schtasks(Parameters: String): Boolean;
var
  ResultCode: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\schtasks.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

{ Whether this queued Setup is still the one to install: task.xml names its file. }
function StillQueued(): Boolean;
var
  Xml: AnsiString;
begin
  Result := LoadStringFromFile(ExpandConstant('{app}\queued\task.xml'), Xml) and (Pos(ExtractFileName(ExpandConstant('{srcexe}')), String(Xml)) > 0);
end;

{ The installation that waits, if there is one, is dropped: this one, or the uninstaller, takes its place. Ending its task
  would leave Setup's second process waiting, so it goes by itself when task.xml is gone; it looks at least every 3 seconds. }
procedure DropQueue();
var
  Xml: String;
begin
  Schtasks('/Delete /F /TN ' + QueueTask);
  Xml := ExpandConstant('{app}\queued\task.xml');
  if FileExists(Xml) then
  begin
    DeleteFile(Xml);
    if ExpandConstant('{param:queued|0}') <> '1' then Sleep(5000);
  end;
end;

{ A remote management tool installs while a backup runs: it can't wait for hours (a slow drive, a NAS, old backups being
  removed), so this Setup leaves a copy of itself where only administrators can write, and a task that runs it as SYSTEM now,
  and again every hour and after a restart until it is done. That copy waits for the backup's end (/WAIT=1). Only for
  SYSTEM: a Setup started by a user can lie in a folder where other programs could swap the file before it is copied. }
function QueueInstall(): Boolean;
var
  Dir, Target, Command: String;
  Copied: Boolean;
  I: Integer;
begin
  Result := False;
  if not WizardSilent or (Pos('\config\systemprofile\', Lowercase(ExpandConstant('{userappdata}'))) = 0) then Exit;
  DropQueue();
  Dir := ExpandConstant('{app}\queued');
  DelTree(Dir, True, True, True);
  Target := Dir + '\BackupLabs-{#AppVersion}-' + GetDateTimeString('yyyymmddhhnnss', #0, #0) + '.exe';  { its own name, see StillQueued }
  ForceDirectories(Dir);
  Copied := CopyFileW(ExpandConstant('{srcexe}'), Target, False);
  if not Copied then Exit;
  Command := '';  { schtasks reads the file as ANSI: anything but plain letters goes in by its number }
  for I := 1 to Length(Target) do
    if (Ord(Target[I]) > 126) or (Target[I] = '&') then Command := Command + '&#' + IntToStr(Ord(Target[I])) + ';' else Command := Command + Target[I];
  Result := SaveStringsToUTF8FileWithoutBOM(Dir + '\task.xml', [
    '<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">',
    '<RegistrationInfo><Author>Protagonist Labs</Author><Description>Installs Backup Labs {#AppVersion} when the running backup ends, then deletes itself.</Description></RegistrationInfo>',
    '<Triggers><BootTrigger><Delay>PT1M</Delay></BootTrigger>',
    '<TimeTrigger><StartBoundary>2026-01-01T00:40:00</StartBoundary><Repetition><Interval>PT1H</Interval></Repetition></TimeTrigger></Triggers>',
    '<Principals><Principal id="Author"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>',
    '<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>',
    '<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>',
    '<StartWhenAvailable>true</StartWhenAvailable><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>',
    '<Actions Context="Author"><Exec><Command>' + Command + '</Command><Arguments>/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /WAIT=1 /QUEUED=1</Arguments></Exec></Actions>',
    '</Task>'], False)
    and Schtasks('/Create /F /TN ' + QueueTask + ' /XML "' + Dir + '\task.xml"') and Schtasks('/Run /TN ' + QueueTask);
end;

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
  if CurUninstallStep = usUninstall then
  begin
    DropQueue();
    RemoveUpdateTask();
  end;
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
var
  Queued: Boolean;
begin
  Queued := ExpandConstant('{param:queued|0}') = '1';
  { Stopping the app would cut off its backup, restore or clone. The app holds this while one runs (Program.BusyMark), from
    the first file to the last old backup removed; a job that waits for its drive doesn't. The app's own update and a queued
    installation (/WAIT=1) wait for its end, any other install ends here, with nothing changed. The app lets go for a
    moment between two jobs, so it has to stay free for a few seconds. }
  if ExpandConstant('{param:wait|0}') = '1' then
    repeat
      while CheckForMutexes('Global\limburatorul.BackupLabs.Busy') and (not Queued or StillQueued()) do Sleep(1000);
      Sleep(3000);
      if Queued and not StillQueued() then
      begin
        Result := 'Another installation, or the uninstaller, took the place of this one.';
        Exit;
      end;
    until not CheckForMutexes('Global\limburatorul.BackupLabs.Busy');
  if CheckForMutexes('Global\limburatorul.BackupLabs.Busy') then
  begin
    if QueueInstall() then
      Result := 'Backup Labs is running a backup, a restore or a clone. This version installs by itself when that ends.'
    else
      Result := 'Backup Labs is running a backup, a restore or a clone. Wait for it to finish, then run Setup again.';
    Exit;
  end;
  NoteWindows('{#AppExe}');
  Sessions := RunningSessions();
  StopApp();
  Stopped := True;
  { only now: between the check above and the app's end a backup could start, so nothing slow goes there }
  DropQueue();
  DelTree(ExpandConstant('{app}\queued'), True, True, True);
  if Queued then RestartReplace(ExpandConstant('{srcexe}'), '');  { in use now: Windows deletes it at the next restart }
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
