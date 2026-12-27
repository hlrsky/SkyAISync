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

[CustomMessages]
english.StartInTray=Start SkyAISync in the system tray when I sign in to Windows
chinesesimplified.StartInTray=登录 Windows 后自动启动 SkyAISync 并收至托盘

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "{cm:StartInTray}"; Check: OfferStartup

[Registry]
; 首次安装或从无自启功能的旧版升级时提供选项，后续升级保留应用中的选择。
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SkyAISync"; ValueData: """{app}\SkyAISync.exe"" --tray"; Tasks: autostart; Flags: createvalueifdoesntexist

[Files]
Source: "{#AppFile}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\SkyAISync"; Filename: "{app}\SkyAISync.exe"
Name: "{userdesktop}\SkyAISync"; Filename: "{app}\SkyAISync.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\SkyAISync.exe"; Description: "{cm:LaunchProgram,SkyAISync}"; Flags: postinstall nowait skipifsilent

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

function OfferStartup: Boolean;
begin
  Result := (GetPreviousData('StartupOffered', '') = '') and
            not RegValueExists(HKCU, RunKey, 'SkyAISync');
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'StartupOffered', '1');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command: String;
begin
  { 仅移除指向本次安装的启动项，保留其他副本和用户自定义命令。 }
  if (CurUninstallStep = usUninstall) and
     RegQueryStringValue(HKCU, RunKey, 'SkyAISync', Command) and
     (CompareText(Command, ExpandConstant('"{app}\SkyAISync.exe" --tray')) = 0) then
    RegDeleteValue(HKCU, RunKey, 'SkyAISync');
end;
