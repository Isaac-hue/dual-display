; Inno Setup script for the Dual Display installer.
; Built by .github/workflows/build.yml: it publishes the app to artifacts\publish (with ffmpeg.exe next to
; DualDisplay.exe) and runs: iscc /DAppVersion=x.y.z installer\DualDisplay.iss

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

[Setup]
AppId={{8E0B3A4E-6E5C-4C3B-9C2B-5D1D2B7A9F11}
AppName=Dual Display
AppVersion={#AppVersion}
AppPublisher=Dual Display
AppComments=Mirror your PC to two screens at once.
DefaultDirName={autopf}\Dual Display
DefaultGroupName=Dual Display
DisableProgramGroupPage=yes
OutputDir=..\artifacts
OutputBaseFilename=DualDisplay-Setup
SetupIconFile=..\src\DualDisplay.App\Assets\DualDisplay.ico
UninstallDisplayIcon={app}\DualDisplay.exe
UninstallDisplayName=Dual Display
Compression=lzma2/ultra64
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
WizardStyle=modern
CloseApplications=yes

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "..\artifacts\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Dual Display"; Filename: "{app}\DualDisplay.exe"
Name: "{autodesktop}\Dual Display"; Filename: "{app}\DualDisplay.exe"; Tasks: desktopicon

[Run]
; TVs and browsers connect back to the PC to pull the stream. Allow that from the local network only,
; on any network profile (Windows often marks home Wi-Fi as Public), so no firewall prompt appears.
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Dual Display"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""Dual Display"" dir=in action=allow program=""{app}\DualDisplay.exe"" remoteip=localsubnet profile=any enable=yes"; Flags: runhidden
Filename: "{app}\DualDisplay.exe"; Description: "Open Dual Display"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Dual Display"""; Flags: runhidden; RunOnceId: "RemoveFirewallRule"
