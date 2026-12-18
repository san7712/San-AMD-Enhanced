#ifndef MyAppVersion
  #define MyAppVersion "1.5.2"
#endif

[Setup]
AppId={{9C3A6E14-4F82-4D95-A71E-5B20D84C6E11}
AppName=San AMD-Enhanced
AppVersion={#MyAppVersion}
AppVerName=San AMD-Enhanced {#MyAppVersion}
AppPublisher=san7712 (Upstream: llama-spec/larp-amd-enhanced)
AppPublisherURL=https://github.com/san7712/San-AMD-Enhanced
AppSupportURL=https://github.com/san7712/San-AMD-Enhanced/issues
AppUpdatesURL=https://github.com/san7712/San-AMD-Enhanced/releases
DefaultDirName={localappdata}\San-AMD-Enhanced
DefaultGroupName=San AMD-Enhanced
PrivilegesRequired=lowest
DisableWelcomePage=yes
DisableProgramGroupPage=yes
CloseApplications=yes
CloseApplicationsFilter=*.exe
UsePreviousAppDir=yes
OutputDir=..\dist
OutputBaseFilename=San-AMD-Enhanced-{#MyAppVersion}-Setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\launcher\app.ico
UninstallDisplayIcon={app}\SanLauncher.exe
VersionInfoTextVersion={#MyAppVersion}

[Tasks]
Name: "desktopicon"; Description: "Create a Desktop shortcut"; GroupDescription: "Shortcuts:"

[Files]
Source: "..\stage\*"; DestDir: "{app}"; Excludes: "bin\vise.ini,bin\plugins\vise-menu-settings.json,bin\xinput1_4.dll.disabled,mods\vi_radio.asi.disabled"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\stage\bin\vise.ini"; DestDir: "{app}\bin"; Flags: onlyifdoesntexist
Source: "..\stage\bin\plugins\vise-menu-settings.json"; DestDir: "{app}\bin\plugins"; Flags: onlyifdoesntexist
Source: "..\stage\bin\xinput1_4.dll.disabled"; DestDir: "{app}\bin"; Flags: ignoreversion; Check: not FileExists(ExpandConstant('{app}\bin\xinput1_4.dll'))
Source: "..\stage\bin\xinput1_4.dll.disabled"; DestDir: "{app}\bin"; DestName: "xinput1_4.dll"; Flags: ignoreversion; Check: FileExists(ExpandConstant('{app}\bin\xinput1_4.dll'))
Source: "..\stage\mods\vi_radio.asi.disabled"; DestDir: "{app}\mods"; Flags: ignoreversion; Check: not FileExists(ExpandConstant('{app}\mods\vi_radio.asi'))
Source: "..\stage\mods\vi_radio.asi.disabled"; DestDir: "{app}\mods"; DestName: "vi_radio.asi"; Flags: ignoreversion; Check: FileExists(ExpandConstant('{app}\mods\vi_radio.asi'))
Source: "..\stage\bin\D3D12\D3D12Core.dll"; DestDir: "{app}\bin\D3D12"; Flags: ignoreversion
Source: "..\stage\bin\D3D12\d3d12SDKLayers.dll"; DestDir: "{app}\bin\D3D12"; Flags: ignoreversion

[Dirs]
Name: "{app}\bin\D3D12"
Name: "{app}\cache"
Name: "{app}\data"
Name: "{app}\mods"

[InstallDelete]
Type: files; Name: "{app}\bin\D3D12Core.dll"
Type: files; Name: "{app}\bin\d3d12SDKLayers.dll"

[Icons]
Name: "{group}\San AMD-Enhanced"; Filename: "{app}\SanLauncher.exe"
Name: "{group}\Uninstall San AMD-Enhanced"; Filename: "{uninstallexe}"
Name: "{autodesktop}\San AMD-Enhanced"; Filename: "{app}\SanLauncher.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\SanLauncher.exe"; Description: "Launch San AMD-Enhanced"; Flags: nowait postinstall skipifsilent
Filename: "{app}\SanLauncher.exe"; Flags: nowait skipifnotsilent
