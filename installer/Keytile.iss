; Keytile v1.3 Dedicated Windows x64 Installer (Inno Setup 6)
; Installs to Program Files (protected ACL path) so Admin Task Scheduler auto-start is unlocked.
; Automatically runs `Keytile.exe --cleanup-all-startup` during uninstall to leave zero startup leftovers.

#ifndef AppVersion
  #define AppVersion "1.3.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\publish\win-x64"
#endif

[Setup]
AppId={{7E8C9F2A-4D51-4C9B-B6D8-2B7E43A9D102}
AppName=Keytile
AppVersion={#AppVersion}
AppVerName=Keytile {#AppVersion}
AppPublisher=Keytile
DefaultDirName={autopf}\Keytile
DefaultGroupName=Keytile
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
OutputDir=..\publish
OutputBaseFilename=Keytile-Setup-v{#AppVersion}-x64
SetupIconFile=..\src\Keytile.App\Assets\keytile.ico
UninstallDisplayIcon={app}\Keytile.exe
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
AppMutex=Local\Keytile_SingleInstance_Mutex_v1
CloseApplications=yes

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Keytile"; Filename: "{app}\Keytile.exe"
Name: "{autodesktop}\Keytile"; Filename: "{app}\Keytile.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Keytile.exe"; Description: "{cm:LaunchProgram,Keytile}"; Flags: nowait postinstall skipifsilent runasoriginaluser
Filename: "{app}\Keytile.exe"; Parameters: "--show-settings"; Flags: nowait runasoriginaluser; Check: ShouldRelaunchAfterSilentUpdate

[UninstallRun]
; Remove both HKCU\Run and Keytile_AutoStart Task Scheduler entries before removing files
Filename: "{app}\Keytile.exe"; Parameters: "--cleanup-all-startup"; RunOnceId: "CleanupKeytileStartup"; Flags: runhidden waituntilterminated

[Code]
function ShouldRelaunchAfterSilentUpdate: Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    if CompareText(ParamStr(I), '/KEYTILE_RELAUNCH') = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;
