; The Windows installer. Build it with scripts\build-installer.ps1, which passes the version and the folders.
;
; It installs for the current Windows account only, without administrator rights. That's on purpose: Program Files\ClipForge
; is where "Run as administrator, without asking" keeps its protected copy (AdministratorSetup.cs), and ClipForge refuses
; that folder if something else made it.

#ifndef AppVersion
  #error Build this with scripts\build-installer.ps1
#endif

; A trial build has its own name and id, so installing and removing it never touches the real one.
#ifdef Trial
  #define AppName "ClipForge Trial"
  #define AppGuid "{B7A0F7B4-4C0B-4C0E-9B0E-6D2B3B1A7E55}"
#else
  #define AppName "ClipForge"
  #define AppGuid "{6E2E5C0D-9D53-4E0B-8C47-2F7A51D3C9A1}"
#endif

[Setup]
; Never change the id: it's how a newer setup finds the version to update.
AppId={{#AppGuid}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=ClipForge
VersionInfoVersion={#AppVersion}
VersionInfoDescription={#AppName} Setup
DefaultDirName={autopf}\{#AppName}
PrivilegesRequired=lowest
DisableProgramGroupPage=yes
DisableReadyPage=yes
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
; Windows 10 version 2004, which recording one app's sound needs.
MinVersion=10.0.19041
; ClipForge holds this while it runs (SingleInstance.cs). Setup never closes it by itself: a clip or a recording could be in
; the middle of being saved.
; The second one is held while ClipForge updates itself (UpdateInstaller.cs).
AppMutex=ClipForge.SingleInstance,ClipForge.Updating
CloseApplications=no
WizardStyle=modern dynamic
SetupIconFile={#SourcePath}\..\assets\clipforge.ico
UninstallDisplayIcon={app}\ClipForge.exe
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
OutputDir={#OutputDir}
OutputBaseFilename={#OutputName}

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"

[Messages]
SetupAppRunningError=ClipForge is still running.%n%nRight-click its icon in the notification area and choose Quit ClipForge. Then click OK to go on, or Cancel to stop.
UninstallAppRunningError=ClipForge is still running.%n%nRight-click its icon in the notification area and choose Quit ClipForge. Then click OK to go on, or Cancel to stop.
ConfirmUninstall=Uninstall %1?%n%nYour clips, settings and library stay on this PC.
UninstalledAll=%1 was uninstalled.%n%nYour clips are still in your clips folder, which is Videos\ClipForge unless you changed it. Settings and the library index are in %%LOCALAPPDATA%%\ClipForge.

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; Flags: unchecked

[InstallDelete]
; Files an older version had and this one doesn't. Only these four folders, and only over an earlier install: the user may have
; picked a folder with other things in it.
Type: filesandordirs; Name: "{app}\engine"; Check: IsUpdate
Type: filesandordirs; Name: "{app}\plugins"; Check: IsUpdate
Type: filesandordirs; Name: "{app}\tools"; Check: IsUpdate
Type: filesandordirs; Name: "{app}\licenses"; Check: IsUpdate

[Files]
; README.txt says there's nothing to install, and the marker file tells package.ps1 it may delete the folder.
Source: "{#PackageDir}\*"; DestDir: "{app}"; Excludes: "\README.txt,\.clipforge-dist,\portable.txt,\data,\.update"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\ClipForge.exe"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\ClipForge.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\ClipForge.exe"; Description: "Open {#AppName}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; What's left of an update that was downloaded but never installed (FolderUpdate.cs).
Type: filesandordirs; Name: "{app}\.update"

[UninstallRun]
; Start with Windows, and the administrator copy with its tasks. The app knows how to undo those (AdministratorSetup.cs).
Filename: "{app}\ClipForge.exe"; Parameters: "--uninstall"; RunOnceId: "CleanUp"

[Code]
function IsUpdate: Boolean;
begin
  Result := FileExists(ExpandConstant('{app}\unins000.exe')) and FileExists(ExpandConstant('{app}\ClipForge.exe'));
end;

function FolderProblem(Folder: String): String;
begin
  Result := '';
  if CompareText(RemoveBackslashUnlessRoot(Folder), ExpandConstant('{commonpf64}\ClipForge')) = 0 then
    Result := 'ClipForge keeps this folder for running as administrator. Pick a different one.'
#ifndef Trial
  { A trial has the file on purpose: it keeps the trial away from the settings and library of the real ClipForge. }
  else if FileExists(AddBackslash(Folder) + 'portable.txt') then
    Result := 'This folder has a portable ClipForge in it. Pick a different one.'
#endif
  ;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Problem: String;
begin
  Result := True;
  if CurPageID <> wpSelectDir then
    Exit;
  Problem := FolderProblem(WizardDirValue);
  Result := Problem = '';
  if not Result then
    SuppressibleMsgBox(Problem, mbError, MB_OK, IDOK);
end;

{ Also runs when the folder comes from the command line and no page is shown. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := FolderProblem(ExpandConstant('{app}'));
end;

{ ClipForge updates itself without Setup, so the uninstaller doesn't know the files an update added. FolderUpdate.cs lists them. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  App, Added: String;
  Files: TArrayOfString;
  I: Integer;
begin
  if CurUninstallStep <> usUninstall then
    Exit;
  App := ExpandConstant('{app}');
  if not LoadStringsFromFile(App + '\added-files.txt', Files) then
    Exit;
  for I := 0 to GetArrayLength(Files) - 1 do
  begin
    { Only plain paths inside the folder, whatever the file says. }
    if (Files[I] = '') or (Pos('..', Files[I]) > 0) or (Pos(':', Files[I]) > 0) then
      Continue;
    Added := App + '\' + Files[I];
    DeleteFile(Added);
    Added := ExtractFileDir(Added);
    { Stops at the first folder that isn't empty. }
    while (Length(Added) > Length(App)) and RemoveDir(Added) do
      Added := ExtractFileDir(Added);
  end;
  DeleteFile(App + '\added-files.txt');
end;
