; CarWash Monitor — Inno Setup 6 Installer Script
#define MyAppName "CarWash Monitor"
#define MyAppVersion "1.1.0"
#define MyAppPublisher "CarWash Monitor"
#define MyAppExeName "CarWashMonitor.exe"

[Setup]
AppId={{8F54A3E1-9C2D-4B7A-8B1E-2C7D5A9F4E11}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=output
OutputBaseFilename=CarWashMonitor-Setup
SetupIconFile=..\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "Start CarWash Monitor automatically with Windows (minimized to tray)"; GroupDescription: "Startup:"

[Files]
Source: "app\*"; DestDir: "{app}"; Excludes: "data\*,models\*.onnx,captures\*,webview2\*"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "app\data\config.json"; DestDir: "{localappdata}\CarWashMonitor\data"; Flags: onlyifdoesntexist uninsneveruninstall
Source: "app\models\yolov8n.onnx"; DestDir: "{localappdata}\CarWashMonitor\models"; Flags: onlyifdoesntexist uninsneveruninstall
Source: "app\models\plate_detector.onnx"; DestDir: "{localappdata}\CarWashMonitor\models"; Flags: onlyifdoesntexist uninsneveruninstall
; Keep clean seed copies inside app folder in case another Windows user launches it
Source: "app\data\config.json"; DestDir: "{app}\data"; Flags: ignoreversion
Source: "app\models\yolov8n.onnx"; DestDir: "{app}\models"; Flags: ignoreversion
Source: "app\models\plate_detector.onnx"; DestDir: "{app}\models"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\app.ico"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\app.ico"; Tasks: desktopicon
Name: "{userstartup}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--minimized"; IconFilename: "{app}\app.ico"; Tasks: autostart

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
