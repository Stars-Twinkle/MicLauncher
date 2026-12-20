#define MyAppName "MicLauncher"
#define MyAppVersion "1.1.2"
#define MyAppPublisher "Stars-Twinkle"
#define MyAppURL "https://github.com/Stars-Twinkle/MicLauncher"
#define MyAppExeName "MicLauncher.exe"

[Setup]
; Per-machine install into Program Files. This makes the generated setup manifest
; requireAdministrator, so Windows shows a UAC prompt before installation.
AppId={{B7B4C1F8-2A4A-4F6D-9A4E-0F0A4C2D7E11}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\MicLauncher
DefaultGroupName=MicLauncher
DisableProgramGroupPage=yes
AllowNoIcons=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=Output
OutputBaseFilename=MicLauncher-Setup-1.1.2-PriorityBeta-r2-x64
SetupIconFile=..\Assets\mic.ico
UninstallDisplayIcon={app}\Assets\mic.ico
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
SetupLogging=yes
UsePreviousAppDir=yes
; 覆盖安装时沿用上次的安装目录，直接跳过目录选择页，减少"更新"时的点击次数。
DisableDirPage=auto
VersionInfoVersion=1.1.2.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription=MicLauncher Setup
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion=1.1.2.0

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\artifacts\MicLauncher\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "data\*,data"

[Icons]
Name: "{group}\MicLauncher"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\MicLauncher"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,MicLauncher}"; Flags: nowait postinstall skipifsilent runasoriginaluser
