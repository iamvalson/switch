; Built by scripts/package.ps1, which passes AppVersion, SourceDir and OutputDir.
#ifndef AppVersion
  #error Run scripts/package.ps1 instead of compiling this file directly
#endif

[Setup]
AppId={{7E1D5C0A-5B6F-4C0B-9C55-0B7C9E3A4D21}
AppName=Switch
AppVersion={#AppVersion}
AppPublisher=iamvalson
AppPublisherURL=https://github.com/iamvalson/switch
AppSupportURL=https://github.com/iamvalson/switch/issues
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\Switch
DisableProgramGroupPage=yes
; Installs for the current user only, so no administrator password is needed.
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
AppMutex=Local\iamvalson.Switch
CloseApplications=yes
RestartApplications=no
SetupIconFile=..\assets\switch.ico
UninstallDisplayIcon={app}\Switch.exe
LicenseFile=..\LICENSE
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputDir={#OutputDir}
OutputBaseFilename=Switch-{#AppVersion}-setup

[Tasks]
Name: startup; Description: "Start Switch when I sign in to Windows"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{autoprograms}\Switch"; Filename: "{app}\Switch.exe"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Switch"; ValueData: """{app}\Switch.exe"""; Tasks: startup

[Run]
Filename: "{app}\Switch.exe"; Description: "Open Switch"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: files; Name: "{localappdata}\Switch\switch.log"
Type: dirifempty; Name: "{localappdata}\Switch"

[Code]
procedure CurUninstallStepChanged(Step: TUninstallStep);
begin
  { The startup entry may have been added from the app's own menu, which setup doesn't know about. }
  if Step = usPostUninstall then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Switch');
end;
