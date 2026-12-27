; Built by build-package.ps1, which passes Version and Package.
; Installs for the current user only, so Windows does not ask for an administrator.
; Running a newer installer updates JARVIS. Memories, keys and settings are in
; %APPDATA%\JARVIS and are never touched, also not by uninstalling.

[Setup]
AppId={{6B0C6C0E-5E0B-4C0B-9B57-2E6B8B5C7A10}
AppName=JARVIS
AppVersion={#Version}
AppPublisher=JARVIS
DefaultDirName={localappdata}\Programs\JARVIS
DisableProgramGroupPage=yes
DisableDirPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
; SingleInstance.cs holds this while JARVIS runs; Setup asks to close it first.
AppMutex=JARVIS.Host.Running
LicenseFile={#Package}\LICENSE
OutputBaseFilename=JARVIS-{#Version}-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\JARVIS.exe

[Tasks]
Name: desktop; Description: "Put a JARVIS icon on the desktop"
Name: startup; Description: "Start JARVIS when I sign in to Windows"; Flags: unchecked

[InstallDelete]
; Program files that a newer version no longer has. Downloaded models stay.
Type: files; Name: "{app}\app\*.dll"
Type: files; Name: "{app}\app\*.json"

[Files]
Source: "{#Package}\*"; DestDir: "{app}"; Excludes: "\app\models"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{autoprograms}\JARVIS"; Filename: "{app}\JARVIS.exe"
Name: "{autodesktop}\JARVIS"; Filename: "{app}\JARVIS.exe"; Tasks: desktop
Name: "{userstartup}\JARVIS"; Filename: "{app}\JARVIS.exe"; Tasks: startup

[Run]
Filename: "{app}\Install Requirements.cmd"; StatusMsg: "Installing the Visual C++ runtime and the speech model..."; Flags: skipifsilent
Filename: "{app}\JARVIS.exe"; Description: "Start JARVIS"; Flags: postinstall nowait skipifsilent

[UninstallDelete]
; Models downloaded after installing, and state files JARVIS writes next to itself.
Type: filesandordirs; Name: "{app}\app"
Type: dirifempty; Name: "{app}"
