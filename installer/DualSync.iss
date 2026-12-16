#ifndef AppVersion
  #error Build via scripts/build-installer.ps1
#endif
[Setup]
AppId=DualSync.LocalAudio
AppName=DualSync
AppVersion={#AppVersion}
AppPublisher=sethun-r
AppPublisherURL=https://github.com/sethun-r/dualsync
AppUpdatesURL=https://github.com/sethun-r/dualsync/releases/latest
VersionInfoVersion={#AppVersion}.0
SetupArchitecture=x64
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\DualSync
DisableDirPage=yes
DisableProgramGroupPage=yes
WizardStyle=modern dynamic
SetupIconFile=..\src\DualSync.Gui\app.ico
UninstallDisplayIcon={app}\DualSync.exe
AppMutex=Local\DualSync.SingleInstance
CloseApplications=no
OutputDir=..\publish
OutputBaseFilename=DualSync-Setup-win-x64
Compression=zip

[Files]
Source: "..\publish\DualSync.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\DualSync"; Filename: "{app}\DualSync.exe"; WorkingDir: "{app}"; Comment: "Share audio between Windows laptops"
Name: "{userdesktop}\DualSync"; Filename: "{app}\DualSync.exe"; WorkingDir: "{app}"; Comment: "Share audio between Windows laptops"

[Run]
Filename: "{app}\DualSync.exe"; WorkingDir: "{app}"; Description: "Open DualSync"; Flags: postinstall nowait skipifsilent

[Code]
procedure CurStepChanged(CurStep: TSetupStep);
var
  LegacyKey, OldPath: String;
begin
  if CurStep <> ssPostInstall then Exit;
  LegacyKey := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\DualSync';
  if RegQueryStringValue(HKCU, LegacyKey, 'InstallLocation', OldPath) and
    (CompareText(OldPath, ExpandConstant('{app}')) = 0) then
  begin
    RegDeleteKeyIncludingSubkeys(HKCU, LegacyKey);
    DeleteFile(ExpandConstant('{app}\uninstall.ps1'));
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  RunKey, Command: String;
begin
  if CurUninstallStep <> usUninstall then Exit;
  RunKey := 'Software\Microsoft\Windows\CurrentVersion\Run';
  if RegQueryStringValue(HKCU, RunKey, 'DualSync', Command) and
    (Pos(Uppercase(ExpandConstant('{app}\DualSync.exe')), Uppercase(Command)) > 0) then
    RegDeleteValue(HKCU, RunKey, 'DualSync');
end;
