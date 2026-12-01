; Vexel's Windows installer (Inno Setup 6): Vexel-Setup.exe.
;   iscc /DAppVersion=0.6.2 installer\vexel.iss        (expects dist\Vexel.exe from scripts/publish-windows.sh)
;
; Installs for the current user only (no admin prompt) to %LocalAppData%\Programs\Vexel. That folder belongs to
; the user, so Vexel can keep updating itself by swapping its exe in place, exactly as the plain download does.
; Start menu shortcut, optional desktop shortcut, an entry in Settings > Apps, and an uninstaller. Uninstalling keeps
; your settings and sign-in (~\.xstream), but removes the unpacked video libraries and downloaded updates.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

[Setup]
; Never change AppId: it's how Windows knows a new installer upgrades the existing Vexel.
AppId={{109C2AD1-EFAE-42F0-8246-F78229FFD106}
AppName=Vexel
AppVersion={#AppVersion}
AppVerName=Vexel {#AppVersion}
AppPublisher=Vexel
AppPublisherURL=https://github.com/tjrchampion/vexel
AppSupportURL=https://github.com/tjrchampion/vexel/issues
AppUpdatesURL=https://github.com/tjrchampion/vexel/releases
VersionInfoVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\Vexel
DisableDirPage=auto
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename=Vexel-Setup
SetupIconFile=..\src\XStream.App\Assets\xstream.ico
UninstallDisplayIcon={app}\Vexel.exe
UninstallDisplayName=Vexel
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
; Close a running Vexel (and its stream) before replacing it, and offer to reopen it afterwards.
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "Put a Vexel shortcut on the desktop"; Flags: unchecked

[Files]
Source: "..\dist\Vexel.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\Vexel"; Filename: "{app}\Vexel.exe"; Comment: "Play your Xbox from anywhere in the house"
Name: "{userdesktop}\Vexel"; Filename: "{app}\Vexel.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Vexel.exe"; Description: "Open Vexel"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; What Vexel made next to itself and in its cache (a replaced exe, unpacked libraries, downloaded updates).
Type: filesandordirs; Name: "{app}"
Type: filesandordirs; Name: "{localappdata}\XStream\native"
Type: filesandordirs; Name: "{localappdata}\XStream\updates"
Type: dirifempty; Name: "{localappdata}\XStream"

[Code]
// Vexel can start at sign-in (Run key) or replace the Windows desktop for this user (Winlogon Shell). Uninstalling
// takes both away: a shell pointing at a removed Vexel would leave a black screen at sign-in.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Shell: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Vexel');
    if RegQueryStringValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows NT\CurrentVersion\Winlogon', 'Shell', Shell) then
      if Pos('--shell', Shell) > 0 then
        RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows NT\CurrentVersion\Winlogon', 'Shell');
  end;
end;
