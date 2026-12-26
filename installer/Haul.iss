; Haul's setup: installs the same portable Haul.exe a release ships, for the current user (no admin prompt),
; with a Start menu shortcut and an entry in Settings > Apps to uninstall it. Haul keeps updating itself there.
;
; .github/workflows/installer.yml builds it for every release. To build it yourself with Inno Setup 6:
;   ISCC /DVersion=1.2.3 installer\Haul.iss                                 (uses artifacts\Haul-1.2.3-x64.exe)
;   ISCC /DVersion=1.2.3 /DSource=C:\path\to\Haul-1.2.3-x64.exe installer\Haul.iss
;
; The output, Haul-<version>-x64-Setup.exe, must not be named Haul-<anything>-x64.exe: that's the pattern the
; updater picks the portable exe by.

#ifndef Version
  #error Pass the version, e.g. ISCC /DVersion=1.2.3 installer\Haul.iss
#endif
#ifndef Source
  #define Source "..\artifacts\Haul-" + Version + "-x64.exe"
#endif

[Setup]
; Never change the AppId: it's how a newer setup finds the installed Haul (Haul's UpdateService uses it too).
AppId={{D1E18D92-D0C2-4052-9500-F8AEEED8C85E}
AppName=Haul
AppVersion={#Version}
AppVerName=Haul {#Version}
; Not "Haul": winget pairs installed apps with its packages by name and publisher, and another company's Haul
; (Dunebits.Haul) is listed as Haul by haul, so "winget upgrade" installed theirs as an update to this one.
; UpdateService writes the same publisher into copies installed before this changed.
AppPublisher=MirageOne
AppPublisherURL=https://github.com/MirageOne/Haul
AppSupportURL=https://github.com/MirageOne/Haul/issues
AppUpdatesURL=https://github.com/MirageOne/Haul/releases
DefaultDirName={localappdata}\Programs\Haul
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputDir=..\artifacts
OutputBaseFilename=Haul-{#Version}-x64-Setup
SetupIconFile=..\src\Haul.App\Assets\AppIcon.ico
UninstallDisplayName=Haul
UninstallDisplayIcon={app}\Haul.exe
VersionInfoVersion={#Version}
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: desktopicon; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#Source}"; DestDir: "{app}"; DestName: "Haul.exe"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Haul"; Filename: "{app}\Haul.exe"
Name: "{autodesktop}\Haul"; Filename: "{app}\Haul.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Haul.exe"; Description: "{cm:LaunchProgram,Haul}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Left by a self-update while the old Haul was still running.
Type: files; Name: "{app}\Haul.exe.old"

[Registry]
; Where browsers find Haul for the extension (Haul writes these itself on every start); removed on uninstall.
Root: HKCU; Subkey: "Software\Microsoft\Edge\NativeMessagingHosts\app.haul.bridge"; Flags: uninsdeletekey dontcreatekey
Root: HKCU; Subkey: "Software\Google\Chrome\NativeMessagingHosts\app.haul.bridge"; Flags: uninsdeletekey dontcreatekey
Root: HKCU; Subkey: "Software\Chromium\NativeMessagingHosts\app.haul.bridge"; Flags: uninsdeletekey dontcreatekey
Root: HKCU; Subkey: "Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\app.haul.bridge"; Flags: uninsdeletekey dontcreatekey
Root: HKCU; Subkey: "Software\Mozilla\NativeMessagingHosts\app.haul.bridge"; Flags: uninsdeletekey dontcreatekey
