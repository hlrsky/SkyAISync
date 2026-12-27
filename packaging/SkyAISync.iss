; 仅从便携构建中取主程序。用户配置、工具、凭据和测试目录均不进入安装包。
#define AppFile "..\artifacts\win-x64\SkyAISync.exe"
#define AppVersion GetVersionNumbersString(AppFile)
#define ReleaseVersion Copy(AppVersion, 1, RPos(".", AppVersion) - 1)

[Setup]
AppId={{8DAB8E75-183A-4729-A36F-AEEC9A5B69CD}
AppName=SkyAISync
AppVersion={#ReleaseVersion}
AppPublisher=SkyAISync
AppPublisherURL=https://github.com/hlrsky/SkyAISync
AppUpdatesURL=https://github.com/hlrsky/SkyAISync/releases
VersionInfoVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\SkyAISync
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\SkyAISync.exe
SetupIconFile=..\src\SkyAISync\SkyAISync.ico
OutputDir=..\artifacts\release
OutputBaseFilename=SkyAISync-{#ReleaseVersion}-win-x64-Setup
Compression=zip
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#AppFile}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\SkyAISync"; Filename: "{app}\SkyAISync.exe"
Name: "{userdesktop}\SkyAISync"; Filename: "{app}\SkyAISync.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\SkyAISync.exe"; Description: "{cm:LaunchProgram,SkyAISync}"; Flags: postinstall nowait skipifsilent
