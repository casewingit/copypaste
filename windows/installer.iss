; Inno Setup 6 script for Copypaste (per-user install, no UAC/admin required)
#ifndef MyAppVersion
  #define MyAppVersion "1.2.0"
#endif

[Setup]
AppId={{8E9B7F5C-4D2A-4B8F-9C31-6A5E7F8D9C01}
AppName=Copypaste
AppVersion={#MyAppVersion}
AppVerName=Copypaste {#MyAppVersion}
AppPublisher=copypaste
AppPublisherURL=https://github.com/casewingit/copypaste
AppSupportURL=https://github.com/casewingit/copypaste/issues
DefaultDirName={autopf}\Copypaste
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=Copypaste-{#MyAppVersion}-windows-setup
SetupIconFile=..\Resources\AppIcon.ico
UninstallDisplayIcon={app}\Copypaste.exe
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "..\build\windows\Copypaste.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Copypaste"; Filename: "{app}\Copypaste.exe"

[Run]
Filename: "{app}\Copypaste.exe"; Description: "Launch Copypaste"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\Copypaste.exe"; Parameters: "--cleanup"; Flags: runhidden; RunOnceId: "CopypasteCleanup"

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExistingExe: String;
  ResultCode: Integer;
begin
  Result := '';
  ExistingExe := ExpandConstant('{app}\Copypaste.exe');
  if FileExists(ExistingExe) then
  begin
    Exec(ExistingExe, '--stop', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(300);
  end;
end;
