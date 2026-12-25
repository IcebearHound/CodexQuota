#if Ver < EncodeVer(6, 7, 3)
  #error Use Inno Setup 6.7.3 or newer.
#endif
#ifndef PayloadDir
  #error Invoke Publish-Release.ps1 to prepare the shared Windows payload.
#endif
#ifndef ReleaseVersion
  #error ReleaseVersion must match the payload's installation manifest.
#endif

#ifndef SetupId
  #define SetupId "8C81BC4F-02B9-4ABA-B753-43F5DAB69893"
#endif
#ifndef SetupName
  #define SetupName "Codex Quota"
#endif
#define UninstallKey "Software\Microsoft\Windows\CurrentVersion\Uninstall\{" + SetupId + "}_is1"
#define AppInstanceMutex "Local\CodexQuotaWidget.v2"

[Setup]
AppId={{{#SetupId}}
AppName={#SetupName}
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
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
CloseApplications=yes
CloseApplicationsFilter=CodexQuota.exe
RestartApplications=no
UninstallDisplayIcon={app}\CodexQuota.exe
; Do not carry forward per-user uninstall actions into an elevated uninstall.
UninstallLogMode=overwrite
SetupIconFile=..\Quota.Desktop\Assets\app.ico
WizardStyle=modern dynamic windows11
OutputBaseFilename=CodexQuota-{#ReleaseVersion}-win-x64-setup
; The wizard must extract the already-compressed .NET bundle before it can open.
; Deflate decodes faster than LZMA2 with a small increase in download size.
Compression=zip
SolidCompression=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[CustomMessages]
en.AppRunning=Quit Codex Quota from its tray menu, then try again.
zh.AppRunning=请从托盘菜单退出 Codex Quota 后重试。
en.AppStillInUse=Setup could not close Codex Quota. Quit it from the tray menu, then try again.
zh.AppStillInUse=安装程序无法自动关闭 Codex Quota。请从托盘菜单退出后重试。
en.StartFailed=Could not open the Codex Quota installer.
zh.StartFailed=未能打开 Codex Quota 安装界面。
en.SetupActive=Another Codex Quota installer is already active. Return to that installer, or close it and try again.
zh.SetupActive=已有活跃的 Codex Quota 安装实例。请返回该安装窗口，或关闭它后重试。
en.AdminNeeded=The current account cannot write the installation files or update the system-wide installation. Retry with administrator rights or choose a writable folder.
zh.AdminNeeded=当前账号无法写入安装文件或更新系统级安装。请以管理员身份重试，或选择可写目录。
en.FolderOccupied=Choose a new or empty folder. Setup will not overwrite an unrelated or portable installation.
zh.FolderOccupied=请选择新建目录或空目录。安装程序不会覆盖其他文件或已有的便携版。
en.InstallLocationLocked=To change the location of an existing installed copy, uninstall it first. Your accounts and settings will be kept.
zh.InstallLocationLocked=如需为已安装的版本更换目录，请先卸载。账号和设置会保留。
en.NewerVersionInstalled=This folder already contains a newer version of Codex Quota.
zh.NewerVersionInstalled=此目录已安装更新版本的 Codex Quota。

[Files]
; The same executable renders the branded frontend and is installed as the app.
Source: "{#PayloadDir}\CodexQuota.exe"; DestDir: "{app}"; Flags: ignoreversion; BeforeInstall: CheckExecutableNotInUse
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Excludes: "CodexQuota.exe"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\{#SetupName}"; Filename: "{app}\CodexQuota.exe"; WorkingDir: "{app}"; IconFilename: "{app}\CodexQuota.exe"; AppUserModelID: "CodexQuota.Widget_3f0p9vy5t317m!Desktop"

[Run]
Filename: "{app}\CodexQuota.exe"; Parameters: "--refresh-installed-startup"; Flags: runhidden runasoriginaluser; Check: not InteractiveBackend

[UninstallDelete]
Type: files; Name: "{app}\first-launch-weather-default"

[Code]
const
  StartupRun = 'Software\Microsoft\Windows\CurrentVersion\Run';
  StartupApproved = 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run';
  NotificationProtocol = 'Software\Classes\codexquota-notifications';
  NotificationIdentity = 'Software\Classes\AppUserModelId\IcebearHound.CodexQuota.Notifications';

  ErrorAccessDenied = 5;
  ErrorSharingViolation = 32;
  ErrorLockViolation = 33;
  ErrorPrivilegeNotHeld = 1314;
  ErrorAlreadyExists = 183;
  FileAddFile = 2;
  FileAddSubdirectory = 4;
  FileWriteData = 2;
  FileDelete = $00010000;
  FileAttributeReadOnly = 1;
  FileAttributeDirectory = $10;
  InvalidFileAttributes = $FFFFFFFF;
  FileShareAll = 7;
  OpenExisting = 3;
  FileFlagBackupSemantics = $02000000;

var
  FreshInstall: Boolean;

function SetEnvironmentVariable(Name, Value: String): Integer;
  external 'SetEnvironmentVariableW@kernel32.dll stdcall';

function GetFileAttributes(FileName: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function OpenPath(FileName: String; Access, Share: Cardinal; Security: NativeInt;
  Disposition, Flags: Cardinal; Template: NativeInt): NativeInt;
  external 'CreateFileW@kernel32.dll stdcall';

function CloseHandle(Handle: NativeInt): Integer;
  external 'CloseHandle@kernel32.dll stdcall';

function CreateSetupMutex(Attributes: NativeInt; InitialOwner: Integer; Name: String): NativeInt;
  external 'CreateMutexW@kernel32.dll stdcall';

function ReserveSetup(const Role: String): Boolean;
var
  Handle: NativeInt;
  ErrorCode: Integer;
begin
  Handle := CreateSetupMutex(0, 0, 'Global\CodexQuota.Setup.{#SetupId}.' + Role);
  ErrorCode := DLLGetLastError;
  Result := (Handle <> 0) and (ErrorCode <> ErrorAlreadyExists);
  if Result then Exit; // Keep the reservation until this process exits.
  if Handle <> 0 then CloseHandle(Handle);
  if (ErrorCode = ErrorAlreadyExists) or (ErrorCode = ErrorAccessDenied) then
    SuppressibleMsgBox(CustomMessage('SetupActive'), mbError, MB_OK, IDOK)
  else
    SuppressibleMsgBox(CustomMessage('StartFailed'), mbError, MB_OK, IDOK);
end;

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
  Arguments, Previous, TempDir: String;
  ExitCode: Integer;
begin
  // The branded wizard holds the entry reservation while its separate silent
  // worker (which can be elevated) holds the write reservation.
  Result := False;
  if not (WizardSilent and InteractiveBackend) then
    if not ReserveSetup('Entry') then Exit;
  if WizardSilent then
  begin
    Result := ReserveSetup('Install');
    Exit;
  end;

  // The WPF frontend shares the app's resources and calls this package in silent mode.
  ExtractTemporaryFile('CodexQuota.exe');
  TempDir := ExpandConstant('{tmp}');
  Previous := RegisteredLocation;
  if (Length(Previous) <> 0) and (Previous[Length(Previous)] = '\') then Previous := Previous + '\';
  Arguments := '--setup-ui "' + ExpandConstant('{srcexe}') + '" "' + Previous + '"';
  // Also isolate .NET extraction when the installer was explicitly launched as administrator.
  if IsAdmin and
    ((SetEnvironmentVariable('CODEXQUOTA_SETUP_ORIGINAL_BUNDLE_DIR', '=' + GetEnv('DOTNET_BUNDLE_EXTRACT_BASE_DIR')) = 0) or
     (SetEnvironmentVariable('DOTNET_BUNDLE_EXTRACT_BASE_DIR', TempDir) = 0)) then
  begin
    MsgBox(CustomMessage('StartFailed'), mbError, MB_OK);
    Exit;
  end;
  if not Exec(AddBackslash(TempDir) + 'CodexQuota.exe', Arguments, TempDir,
      SW_SHOWNORMAL, ewWaitUntilTerminated, ExitCode) then
    MsgBox(CustomMessage('StartFailed'), mbError, MB_OK);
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

function IsPermissionError(const ErrorCode: Integer): Boolean;
begin
  Result := (ErrorCode = ErrorAccessDenied) or (ErrorCode = ErrorPrivilegeNotHeld);
end;

function PathAccessDenied(const Path: String; const Access, Flags: Cardinal): Boolean;
var
  Handle: NativeInt;
begin
  Handle := OpenPath(Path, Access, FileShareAll, 0, OpenExisting, Flags, 0);
  Result := False;
  if Handle = -1 then
    Result := IsPermissionError(DLLGetLastError)
  else
    CloseHandle(Handle);
end;

function DestinationAccessDenied(const Destination: String): Boolean;
var
  Directory, Parent: String;
  Attributes, Access: Cardinal;
  ErrorCode: Integer;
begin
  Result := False;
  Directory := RemoveBackslashUnlessRoot(Destination);
  Access := FileAddFile;
  // Test the actual Windows access rights without creating anything. For a new
  // destination, Setup first needs to create a folder under the nearest existing parent.
  while True do
  begin
    Attributes := GetFileAttributes(Directory);
    if Attributes <> InvalidFileAttributes then Break;
    ErrorCode := DLLGetLastError;
    if (ErrorCode <> 2) and (ErrorCode <> 3) then
    begin
      Result := IsPermissionError(ErrorCode);
      Exit;
    end;
    Parent := RemoveBackslashUnlessRoot(ExtractFileDir(Directory));
    if (Parent = '') or (Parent = Directory) then Exit;
    Directory := Parent;
    Access := FileAddSubdirectory;
  end;
  if (Attributes and FileAttributeDirectory) = 0 then Exit;
  Result := PathAccessDenied(Directory, Access, FileFlagBackupSemantics);
end;

function ExistingFileAccessDenied(const FileName: String; const Access: Cardinal): Boolean;
var
  Attributes: Cardinal;
begin
  Attributes := GetFileAttributes(FileName);
  // A read-only attribute or a sharing violation is not a reason to ask for elevation.
  Result := (Attributes <> InvalidFileAttributes) and
    ((Attributes and (FileAttributeDirectory or FileAttributeReadOnly)) = 0) and
    PathAccessDenied(FileName, Access, 0);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Destination, Registered: String;
  InstalledVersion, SetupVersion: Int64;
begin
  Result := '';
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
  if (Result = '') and not IsAdminInstallMode then
    if (RegisteredAt(HKLM64) <> '') or DestinationAccessDenied(Destination) or
      ((Registered <> '') and (ExistingFileAccessDenied(Destination + 'CodexQuota.exe', FileDelete) or
        ExistingFileAccessDenied(Destination + 'unins000.exe', FileDelete) or
        ExistingFileAccessDenied(Destination + 'unins000.dat', FileWriteData))) then
      Result := ReportFailure('permission', 'AdminNeeded');
  FreshInstall := (Result = '') and (Registered = '');
end;

procedure CheckExecutableNotInUse;
var
  Exe: String;
  Handle: NativeInt;
  ErrorCode: Cardinal;
begin
  // Restart Manager has already requested a graceful shutdown. Do not copy any
  // payload files if a process still has the executable open for execution.
  Exe := ExpandConstant('{app}\CodexQuota.exe');
  if not FileExists(Exe) then Exit;
  Handle := OpenPath(Exe, FileWriteData, FileShareAll, 0, OpenExisting, 0, 0);
  if Handle <> -1 then
    CloseHandle(Handle)
  else
  begin
    ErrorCode := DLLGetLastError;
    if (ErrorCode = ErrorSharingViolation) or (ErrorCode = ErrorLockViolation) then
      RaiseException(ReportFailure('running', 'AppStillInUse'));
  end;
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
  // The signed-in user applies their own preference at first launch, not the setup engine.
  if FreshInstall and not SaveStringToFile(ExpandConstant('{app}\first-launch-weather-default'), '1', False) then
    Log('Could not record the fresh-install weather default.');
  if not IsAdminInstallMode then Exit;
  Legacy := RegisteredAt(HKCU);
  if (Legacy = '') or (CompareText(AddBackslash(Legacy), AddBackslash(ExpandConstant('{app}'))) <> 0) then Exit;
  RegDeleteKeyIncludingSubkeys(HKCU, '{#UninstallKey}');
  // Remove only a duplicate shortcut that still points to the migrated installation.
  try
    LinkPath := GetShellFolderByCSIDL($0002, False) + '\{#SetupName}.lnk';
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
