; Inno Setup script for DVDForge. CI runs:  iscc /DAppVersion=1.2.3 /DSourceDir=..\publish installer\DVDForge.iss
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish"
#endif

[Setup]
AppId={{6C2B7E64-2E1F-4C4B-9D3E-0B7E3C1A5F21}
AppName=DVDForge
AppVersion={#AppVersion}
AppVerName=DVDForge {#AppVersion}
AppPublisher=ReelForge
AppPublisherURL=https://github.com/ReelForge-stream/DVDForge
DefaultDirName={autopf}\DVDForge
DefaultGroupName=DVDForge
DisableProgramGroupPage=yes
OutputDir=..\out
OutputBaseFilename=DVDForge-Setup-{#AppVersion}
SetupIconFile=..\src\DVDForge.App\Assets\DVDForge.ico
UninstallDisplayIcon={app}\DVDForge.exe
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
PrivilegesRequiredOverridesAllowed=dialog

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\DVDForge"; Filename: "{app}\DVDForge.exe"
Name: "{autodesktop}\DVDForge"; Filename: "{app}\DVDForge.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Put DVDForge on the desktop"; GroupDescription: "Shortcuts:"

[Run]
Filename: "{app}\DVDForge.exe"; Description: "Open DVDForge"; Flags: nowait postinstall skipifsilent
