#ifndef SetupSource
  #define SetupSource "."
#endif
#ifndef SetupVersion
  #define SetupVersion "1.0.0"
#endif
#ifndef SetupOutput
  #define SetupOutput "."
#endif
#ifndef SetupAppId
  #define SetupAppId "{{9123CB2A-381B-4D98-AFF7-52D6F39A3B76}"
#endif

[Setup]
AppId={#SetupAppId}
AppName=Project Launcher
AppVersion={#SetupVersion}
AppPublisher=Project Launcher
DefaultDirName=D:\Launcher
DefaultGroupName=Project Launcher
PrivilegesRequired=lowest
DisableProgramGroupPage=yes
OutputDir={#SetupOutput}
OutputBaseFilename=Setup
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\LAUNCHER.exe

[Files]
Source: "{#SetupSource}\LAUNCHER.exe"; DestDir: "{app}"; Flags: ignoreversion uninsneveruninstall
Source: "{#SetupSource}\launcher.json"; DestDir: "{app}"; Flags: ignoreversion onlyifdoesntexist uninsneveruninstall
Source: "{#SetupSource}\deps\*"; DestDir: "{app}\deps"; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall
Source: "{#SetupSource}\seed-feed\*"; DestDir: "{app}\seed-feed"; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall
Source: "{#SetupSource}\*"; DestDir: "{app}"; Excludes: "LAUNCHER.exe;launcher.json;deps\*;seed-feed\*;.project-content-state.json;Launcher.UninstallCleanup.exe"; Flags: ignoreversion onlyifdoesntexist recursesubdirs createallsubdirs uninsneveruninstall

[Tasks]
Name: "desktopicon"; Description: "Create a desktop icon"; GroupDescription: "Additional icons:"

[Icons]
Name: "{autoprograms}\Project Launcher"; Filename: "{app}\LAUNCHER.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\Project Launcher"; Filename: "{app}\LAUNCHER.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[UninstallDelete]
Type: dirifempty; Name: "{app}"

[Run]
Filename: "{app}\LAUNCHER.exe"; Description: "Launch Project Launcher"; Flags: postinstall nowait skipifsilent

[Code]
var
  WorkspaceCleanupSucceeded: Boolean;
  WorkspaceInstallRoot: String;

function RunWorkspaceCleanup(const Mode: String; PreserveUninstallerFiles: Boolean): Boolean;
var
  CleanupExecutable: String;
  CleanupParameters: String;
  UninstallerExecutable: String;
  UninstallerData: String;
  ResultCode: Integer;
begin
  Result := False;
  try
    WorkspaceInstallRoot := ExpandConstant('{app}');
    CleanupExecutable := ExpandConstant('{app}\deps\Launcher.UninstallCleanup.exe');
    CleanupParameters := Mode + ' ' + AddQuotes(WorkspaceInstallRoot);
    if PreserveUninstallerFiles then begin
      UninstallerExecutable := ExpandConstant('{uninstallexe}');
      UninstallerData := ChangeFileExt(UninstallerExecutable, '.dat');
      CleanupParameters := CleanupParameters + ' --preserve ' + AddQuotes(UninstallerExecutable)
        + ' --preserve ' + AddQuotes(UninstallerData)
        + ' --preserve ' + AddQuotes(CleanupExecutable);
    end;
    Result := Exec(
      CleanupExecutable,
      CleanupParameters,
      ExpandConstant('{tmp}'),
      SW_HIDE,
      ewWaitUntilTerminated,
      ResultCode) and (ResultCode = 0);
  except
    Result := False;
  end;
end;

function InitializeUninstall(): Boolean;
begin
  WorkspaceCleanupSucceeded := False;
  Result := RunWorkspaceCleanup('--validate-root', False);
  if not Result then
    SuppressibleMsgBox(
      'Uninstall was stopped because the install path could not be verified safely. No install files were removed.',
      mbError,
      MB_OK,
      IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then begin
    WorkspaceCleanupSucceeded := RunWorkspaceCleanup('--clean-root', True);
  end
  else if CurUninstallStep = usPostUninstall then begin
    if WorkspaceCleanupSucceeded then begin
      WorkspaceCleanupSucceeded := DeleteFile(ExpandConstant('{app}\deps\Launcher.UninstallCleanup.exe'));
      if WorkspaceCleanupSucceeded and DirExists(ExpandConstant('{app}\deps')) then
        WorkspaceCleanupSucceeded := RemoveDir(ExpandConstant('{app}\deps'));
      if WorkspaceCleanupSucceeded and DirExists(WorkspaceInstallRoot) then
        RemoveDir(WorkspaceInstallRoot);
    end;
    if not WorkspaceCleanupSucceeded then
      SuppressibleMsgBox(
        'Some install files could not be safely removed. Any remaining content is still inside ' + WorkspaceInstallRoot + '.',
        mbError,
        MB_OK,
        IDOK);
  end;
end;
