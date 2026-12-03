#if Ver < EncodeVer(6, 7, 3)
  #error Use Inno Setup 6.7.3 or newer.
#endif
#ifndef PayloadDir
  #error Invoke Publish-Release.ps1 to prepare the shared Windows payload.
#endif
#ifndef ReleaseVersion
  #error ReleaseVersion must match the payload's installation manifest.
#endif

#define SetupId "8C81BC4F-02B9-4ABA-B753-43F5DAB69893"
#define UninstallKey "Software\Microsoft\Windows\CurrentVersion\Uninstall\{" + SetupId + "}_is1"
#define AppInstanceMutex "Local\CodexQuotaWidget.v2"

[Setup]
AppId={{{#SetupId}}
AppName=Codex Quota
AppVersion={#ReleaseVersion}
AppPublisher=IcebearHound
AppPublisherURL=https://github.com/IcebearHound/CodexQuota
AppSupportURL=https://github.com/IcebearHound/CodexQuota/issues
AppUpdatesURL=https://github.com/IcebearHound/CodexQuota/releases/latest
DefaultDirName={code:DefaultLocation}
DisableDirPage=yes
AppendDefaultDirName=no
DisableProgramGroupPage=yes
DisableWelcomePage=yes
DisableStartupPrompt=yes
ShowLanguageDialog=no
UsePreviousAppDir=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
CloseApplications=no
UninstallDisplayIcon={app}\CodexQuota.exe
; Do not carry forward per-user uninstall actions into an elevated uninstall.
UninstallLogMode=overwrite
SetupIconFile=..\Quota.Desktop\Assets\app.ico
WizardStyle=modern dynamic windows11
OutputBaseFilename=CodexQuota-{#ReleaseVersion}-win-x64-setup
Compression=lzma2/fast
SolidCompression=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[CustomMessages]
en.AppRunning=Quit Codex Quota from its tray menu, then try again.
zh.AppRunning=请从托盘菜单退出 Codex Quota 后重试。
en.StartFailed=Could not open the Codex Quota installer.
zh.StartFailed=未能打开 Codex Quota 安装界面。
en.GuideFailed=Codex Quota is installed, but Setup could not open the guide. Launch Codex Quota from Start.
zh.GuideFailed=Codex Quota 已安装，但未能打开使用导览。请从开始菜单启动 Codex Quota。
en.FolderOccupied=Choose a new or empty folder. Setup will not overwrite an unrelated or portable installation.
zh.FolderOccupied=请选择新建目录或空目录。安装程序不会覆盖其他文件或已有的便携版。
en.InstallLocationLocked=To change the location of an existing installed copy, uninstall it first. Your accounts and settings will be kept.
zh.InstallLocationLocked=如需为已安装的版本更换目录，请先卸载。账号和设置会保留。
en.NewerVersionInstalled=This folder already contains a newer version of Codex Quota.
zh.NewerVersionInstalled=此目录已安装更新版本的 Codex Quota。

[Files]
; The same executable renders the branded frontend and is installed as the app.
Source: "{#PayloadDir}\CodexQuota.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Excludes: "CodexQuota.exe"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{commonprograms}\Codex Quota"; Filename: "{app}\CodexQuota.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\CodexQuota.exe"; Parameters: "--refresh-installed-startup"; Flags: runhidden runasoriginaluser; Check: not InteractiveBackend

[Code]
const
  StartupRun = 'Software\Microsoft\Windows\CurrentVersion\Run';
  StartupApproved = 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run';
  NotificationProtocol = 'Software\Classes\codexquota-notifications';
  NotificationIdentity = 'Software\Classes\AppUserModelId\IcebearHound.CodexQuota.Notifications';

function SetEnvironmentVariable(Name, Value: String): Boolean;
  external 'SetEnvironmentVariableW@kernel32.dll stdcall';

function RegisteredAt(const Root: Integer): String;
var
  Directory: String;
begin
  Result := '';
  if RegQueryStringValue(Root, '{#UninstallKey}', 'InstallLocation', Directory) and
    (Directory <> '') and FileExists(AddBackslash(Directory) + 'unins000.exe') then
    Result := RemoveBackslashUnlessRoot(Directory);
end;

function RegisteredLocation: String;
begin
  Result := RegisteredAt(HKLM64);
  if Result = '' then Result := RegisteredAt(HKCU);
end;

function DefaultLocation(Param: String): String;
begin
  Result := RegisteredLocation;
  if Result = '' then Result := 'D:\Program Files\CodexQuota';
end;

function InteractiveBackend: Boolean;
begin
  Result := ExpandConstant('{param:CQINTERACTIVE|}') = 'yes';
end;

function InitializeSetup: Boolean;
var
  Arguments, Previous, Handoff, Installed, Exe, TempDir, OldBundleDir: String;
  Finish: TArrayOfString;
  ExitCode: Integer;
  Started: Boolean;
begin
  Result := WizardSilent;
  if Result then Exit;

  // The WPF frontend shares the app's resources and calls this package in silent mode.
  ExtractTemporaryFile('CodexQuota.exe');
  TempDir := ExpandConstant('{tmp}');
  Handoff := AddBackslash(TempDir) + 'finish.txt';
  Previous := RegisteredLocation;
  if (Length(Previous) <> 0) and (Previous[Length(Previous)] = '\') then Previous := Previous + '\';
  Arguments := '--setup-ui "' + ExpandConstant('{srcexe}') + '" "' + Previous + '" "' + Handoff + '"';
  // Keep elevated .NET bundle extraction out of the desktop user's shared app cache.
  OldBundleDir := GetEnv('DOTNET_BUNDLE_EXTRACT_BASE_DIR');
  Started := False;
  if SetEnvironmentVariable('DOTNET_BUNDLE_EXTRACT_BASE_DIR', TempDir) then
    try
      Started := Exec(AddBackslash(TempDir) + 'CodexQuota.exe', Arguments, TempDir,
        SW_SHOWNORMAL, ewWaitUntilTerminated, ExitCode);
    finally
      SetEnvironmentVariable('DOTNET_BUNDLE_EXTRACT_BASE_DIR', OldBundleDir);
    end;
  if not Started then begin
    MsgBox(CustomMessage('StartFailed'), mbError, MB_OK);
    Exit;
  end;
  Installed := RegisteredAt(HKLM64);
  if (Installed = '') or not LoadStringsFromFile(Handoff, Finish) or (GetArrayLength(Finish) <> 2)
    or (CompareText(Finish[1], Installed) <> 0) then Exit;
  // This outer Setup still has the identity that started it before the UAC prompt.
  Exe := AddBackslash(Installed) + 'CodexQuota.exe';
  ExecAsOriginalUser(Exe, '--refresh-installed-startup', Installed, SW_HIDE, ewWaitUntilTerminated, ExitCode);
  if Finish[0] = 'guide' then
    if not ExecAsOriginalUser(Exe, '--guide', Installed, SW_SHOWNORMAL, ewNoWait, ExitCode) then
      MsgBox(CustomMessage('GuideFailed'), mbError, MB_OK);
end;

function ReportFailure(const Code, MessageName: String): String;
var
  ReportPath: String;
begin
  ReportPath := ExpandConstant('{param:CQRESULT|}');
  if ReportPath <> '' then SaveStringToFile(ReportPath, Code, False);
  Result := CustomMessage(MessageName);
end;

function DirectoryHasEntries(const Directory: String): Boolean;
var
  Entry: TFindRec;
begin
  Result := False;
  if not FindFirst(AddBackslash(Directory) + '*', Entry) then Exit;
  try
    repeat
      if (Entry.Name <> '.') and (Entry.Name <> '..') then
      begin
        Result := True;
        Exit;
      end;
    until not FindNext(Entry);
  finally
    FindClose(Entry);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Destination, Registered: String;
  InstalledVersion, SetupVersion: Int64;
begin
  Result := '';
  if CheckForMutexes('{#AppInstanceMutex}') then
  begin
    Result := ReportFailure('running', 'AppRunning');
    Exit;
  end;
  Destination := AddBackslash(ExpandConstant('{app}'));
  Registered := RegisteredLocation;
  if Registered <> '' then
  begin
    if CompareText(Destination, AddBackslash(Registered)) <> 0 then
      Result := ReportFailure('location', 'InstallLocationLocked')
    else if GetPackedVersion(Destination + 'CodexQuota.exe', InstalledVersion)
      and StrToVersion('{#ReleaseVersion}', SetupVersion)
      and (ComparePackedVersion(InstalledVersion, SetupVersion) > 0) then
      Result := ReportFailure('newer', 'NewerVersionInstalled');
  end
  else if DirectoryHasEntries(Destination) then
    Result := ReportFailure('occupied', 'FolderOccupied');
end;

function InitializeUninstall: Boolean;
begin
  Result := not CheckForMutexes('{#AppInstanceMutex}');
  if not Result then SuppressibleMsgBox(CustomMessage('AppRunning'), mbError, MB_OK, IDOK);
end;

procedure CurStepChanged(Step: TSetupStep);
var
  Legacy, Shortcut, Target, LinkPath: String;
  Shell, Link: Variant;
begin
  if Step <> ssPostInstall then Exit;
  Legacy := RegisteredAt(HKCU);
  if (Legacy = '') or (CompareText(AddBackslash(Legacy), AddBackslash(ExpandConstant('{app}'))) <> 0) then Exit;
  RegDeleteKeyIncludingSubkeys(HKCU, '{#UninstallKey}');
  // Remove only a duplicate shortcut that still points to the migrated installation.
  try
    LinkPath := GetShellFolderByCSIDL($0002, False) + '\Codex Quota.lnk';
    if FileExists(LinkPath) then
    begin
      Shell := CreateOleObject('WScript.Shell');
      Link := Shell.CreateShortcut(LinkPath);
      Target := Link.TargetPath;
      Shortcut := AddBackslash(Legacy) + 'CodexQuota.exe';
      if CompareText(Target, Shortcut) = 0 then DeleteFile(LinkPath);
    end;
  except
    Log('Could not remove the old per-user Start menu shortcut.');
  end;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Command, Exe, Name: String;
  Service, Folder, Tasks, Task, Action: Variant;
  I: Integer;
begin
  if Step <> usPostUninstall then Exit;
  Exe := ExpandConstant('{app}\CodexQuota.exe');
  if RegQueryStringValue(HKCU, StartupRun, 'CodexQuota', Command)
    and (CompareText(Command, '"' + Exe + '" --background') = 0) then
  begin
    RegDeleteValue(HKCU, StartupRun, 'CodexQuota');
    RegDeleteValue(HKCU, StartupApproved, 'CodexQuota');
  end;
  if RegQueryStringValue(HKCU, NotificationProtocol + '\shell\open\command', '', Command)
    and (CompareText(Command, '"' + Exe + '" --open-quota-notifications') = 0) then
  begin
    RegDeleteKeyIncludingSubkeys(HKCU, NotificationProtocol);
    RegDeleteKeyIncludingSubkeys(HKCU, NotificationIdentity);
  end;
  // Do not run the installed executable with the uninstaller's elevated token.
  try
    Service := CreateOleObject('Schedule.Service');
    Service.Connect;
    Folder := Service.GetFolder('\');
    Tasks := Folder.GetTasks(0);
    for I := Tasks.Count downto 1 do
    begin
      Task := Tasks.Item(I);
      Name := Task.Name;
      if Pos('CodexQuota - S-', Name) = 1 then
      begin
        Action := Task.Definition.Actions.Item(1);
        if (CompareText(Action.Path, Exe) = 0) and (Action.Arguments = '--background') then
          Folder.DeleteTask(Name, 0);
      end;
    end;
  except
    Log('No matching sign-in task was removed.');
  end;
end;
