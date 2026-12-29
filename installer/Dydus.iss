; DYDUŚ installer (Inno Setup 7). Built by installer/build.ps1, which passes:
;   /DAppVersion=<version>          e.g. 0.1.0 or 0.2.0-beta.1
;   /DAppNumericVersion=<a.b.c>     the numeric part, for the file version
;   /DSourceDir=<folder>            the installed form: app + notifier folder publish, CLI in cli\
; Setup's own extra switch: /LAUNCH=1 starts the installed app at the end of a silent install.
; Installs per machine into Program Files only. WHY only there: the app runs elevated and the background check can
; start it without the user watching (a notification's "Install now"), so its files must sit in a folder only
; administrators can change.

#ifndef AppVersion
  #error Pass /DAppVersion=<version>
#endif
#ifndef AppNumericVersion
  #error Pass /DAppNumericVersion=<a.b.c>
#endif
#ifndef SourceDir
  #error Pass /DSourceDir=<folder>
#endif

[Setup]
; Never change the AppId: an update finds the earlier install by it.
AppId={{F0CBC99D-497E-4E84-86CE-B06340788C04}
AppName=DYDUŚ
AppVersion={#AppVersion}
AppVerName=DYDUŚ {#AppVersion}
AppPublisher=DYDUŚ contributors
AppPublisherURL=https://github.com/xNexon501/dydus
AppSupportURL=https://github.com/xNexon501/dydus/issues
AppUpdatesURL=https://github.com/xNexon501/dydus/releases
AppCopyright=Copyright (C) 2026 DYDUŚ contributors. Licensed under GPLv3.
VersionInfoVersion={#AppNumericVersion}
VersionInfoProductName=DYDUŚ
VersionInfoDescription=DYDUŚ Setup

DefaultDirName={autopf}\Dydus
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=admin
SetupArchitecture=x64
; Windows 10 1809: the Windows App SDK's minimum.
MinVersion=10.0.17763

; Only the notifier can be using the files here: the app and the CLI are waited for (PrepareToInstall). The notifier
; is closed and not restarted: the next scheduled check starts it again.
CloseApplications=yes
RestartApplications=no
RestartIfNeededByRun=no
; One setup or uninstall at a time.
SetupMutex=DydusSetup,Global\DydusSetup

UninstallDisplayIcon={app}\Dydus.exe
UninstallDisplayName=DYDUŚ
SetupIconFile=..\src\Dydus.App\Assets\dydus.ico
WizardStyle=modern dynamic
ShowLanguageDialog=auto
Compression=lzma2/max
SolidCompression=yes
; WHY more than the 8 MB of "max": the app's and the notifier's exe hold the same .NET core and the same 20 MB of libraries,
; 30 MB apart. A dictionary that reaches back that far stores them once: the setup is 10 MB smaller. 32 MB would just do
; today, 64 MB still does when the files grow. Setup needs that much memory while it unpacks.
LZMADictionarySize=65536
OutputBaseFilename=Dydus-{#AppVersion}-setup

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "pl"; MessagesFile: "compiler:Languages\Polish.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
en.DydusRunning=DYDUŚ is running. Close it, then click OK to continue, or click Cancel to stop.
pl.DydusRunning=DYDUŚ jest uruchomiony. Zamknij go i kliknij OK, aby kontynuować, albo kliknij Anuluj, aby przerwać.
ru.DydusRunning=DYDUŚ запущен. Закройте его и нажмите "ОК", чтобы продолжить, или "Отмена", чтобы прервать.
en.StillRunning=DYDUŚ is still running. Close it and run Setup again.
pl.StillRunning=DYDUŚ nadal działa. Zamknij go i uruchom instalator ponownie.
ru.StillRunning=DYDUŚ всё ещё работает. Закройте его и запустите установщик снова.
en.WrongFolder=DYDUŚ installs only into %1.
pl.WrongFolder=DYDUŚ instaluje się tylko w folderze %1.
ru.WrongFolder=DYDUŚ устанавливается только в папку %1.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\DYDUŚ"; Filename: "{app}\Dydus.exe"
Name: "{autodesktop}\DYDUŚ"; Filename: "{app}\Dydus.exe"; Tasks: desktopicon

[Run]
; WHY runascurrentuser: Setup is already elevated and the app needs administrator rights, so starting it elevated
; saves a second UAC prompt. A silent install starts the app only when asked with /LAUNCH=1 (the portable app's
; "Install" button): an unattended install (as SYSTEM, from a deployment tool) must not leave a window nobody sees.
Filename: "{app}\Dydus.exe"; Description: "{cm:LaunchProgram,DYDUŚ}"; Flags: postinstall nowait runascurrentuser; Check: ShouldLaunch

[UninstallRun]
; Turns the background check off: deletes the scheduled tasks, the notifier's files and its notification registration.
; --uninstall also removes a task another account turned on (its notifier is about to be deleted).
Filename: "{app}\cli\dydus.exe"; Parameters: "background off --uninstall"; Flags: runhidden; RunOnceId: "BackgroundOff"

[Code]
const
  // Held by every running DYDUŚ app and CLI process (RunningMarker in the source). Mutex names are case-sensitive.
  RunningMutexes = 'DydusRunning,Global\DydusRunning';
  SilentWaitMs = 60000;
  PollMs = 500;

function ExpectedFolder: String;
begin
  Result := ExpandConstant('{autopf}\Dydus');
end;

function InExpectedFolder: Boolean;
begin
  Result := CompareText(RemoveBackslashUnlessRoot(ExpandConstant('{app}')), ExpectedFolder) = 0;
end;

// True when no DYDUŚ app or CLI runs. Silent: waits up to a minute (the portable app that started this setup is
// closing). Otherwise: asks the user to close DYDUŚ until it is closed or the user cancels.
function DydusClosed(Silent: Boolean): Boolean;
var
  Waited: Integer;
begin
  if Silent then
  begin
    Waited := 0;
    while CheckForMutexes(RunningMutexes) and (Waited < SilentWaitMs) do
    begin
      Sleep(PollMs);
      Waited := Waited + PollMs;
    end;
  end
  else
  begin
    while CheckForMutexes(RunningMutexes) do
    begin
      if MsgBox(CustomMessage('DydusRunning'), mbError, MB_OKCANCEL) <> IDOK then
        Break;
    end;
  end;
  Result := not CheckForMutexes(RunningMutexes);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  // WHY: a folder chosen with /DIR may be one other users can write, and files in it are deleted after the copy.
  if not InExpectedFolder then
    Result := FmtMessage(CustomMessage('WrongFolder'), [ExpectedFolder])
  else if not DydusClosed(WizardSilent) then
    Result := CustomMessage('StillRunning');
end;

function ShouldLaunch: Boolean;
begin
  Result := (not WizardSilent) or (ExpandConstant('{param:LAUNCH|0}') = '1');
end;

// Deletes what an earlier version left in the app's folder: every file not named in ShippedList (written by
// build.ps1, one relative path per line), and folders left empty. Runs after all new files were copied, so a cancelled
// or failed update (which Setup rolls back) never loses the working install. Keeps the uninstaller (unins*).
const
  ShippedList = 'dydus-files.txt';

var
  Shipped: TStringList;

procedure DeleteStale(const Folder, Relative: String);
var
  Found: TFindRec;
  Path, Name: String;
begin
  if FindFirst(Folder + '\*', Found) then
  try
    repeat
      if (Found.Name <> '.') and (Found.Name <> '..') then
      begin
        Path := Folder + '\' + Found.Name;
        if Relative = '' then
          Name := Found.Name
        else
          Name := Relative + '\' + Found.Name;
        if Found.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0 then
        begin
          DeleteStale(Path, Name);
          // Succeeds only when the folder is empty now.
          RemoveDir(Path);
        end
        else if (Shipped.IndexOf(Name) < 0) and not ((Relative = '') and (CompareText(Copy(Found.Name, 1, 5), 'unins') = 0)) then
        begin
          if DeleteFile(Path) then
            Log('Deleted a file of an earlier version: ' + Name)
          else
            Log('Could not delete ' + Path);
        end;
      end;
    until not FindNext(Found);
  finally
    FindClose(Found);
  end;
end;

procedure DeleteOldFiles;
var
  Lines: TArrayOfString;
  I: Integer;
begin
  if not InExpectedFolder then
    Exit;
  if not LoadStringsFromFile(ExpandConstant('{app}\' + ShippedList), Lines) then
  begin
    Log('No ' + ShippedList + ', old files kept.');
    Exit;
  end;
  Shipped := TStringList.Create;
  try
    for I := 0 to GetArrayLength(Lines) - 1 do
      if Trim(Lines[I]) <> '' then
        Shipped.Add(Trim(Lines[I]));
    DeleteStale(ExpandConstant('{app}'), '');
  finally
    Shipped.Free;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    DeleteOldFiles;
end;

function InitializeUninstall: Boolean;
begin
  Result := DydusClosed(UninstallSilent);
  if not Result then
    Log('DYDUŚ is still running; uninstall stopped.');
end;
