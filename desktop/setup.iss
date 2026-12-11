; WPS 网盘挂载 —— 传统安装向导（Inno Setup 6）
; 打包：build-installer.ps1（或直接 iscc setup.iss /DAppVersion=x.y.z）
; 流程：欢迎 → WinFsp 检测 → 目录 → 附加任务（桌面快捷方式/开机自启）→ 安装 → 完成

#ifndef AppVersion
#define AppVersion "2.2.0"
#endif

#define MyAppName "WPS 网盘挂载"
#define MyAppNameEn "WpsMount"
#define MyAppPublisher "NPUTao"
#define MyAppURL "https://github.com/NPUTao/wps-mount"
#define MyAppExeName "WpsMount.exe"

[Setup]
AppId={{9E4F7B6A-3C21-4D88-A1B2-5F6C7D8E9F01}
AppName={#MyAppName}
AppVersion={#AppVersion}
AppVerName={#MyAppName} v{#AppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppNameEn}
DefaultGroupName={#MyAppName}
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
LicenseFile=..\LICENSE
OutputDir=release
OutputBaseFilename=WpsMount-v{#AppVersion}-Setup
SetupIconFile=Wui\Assets\tray.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0

[Languages]
; 简体中文官方翻译（仓库内文件，CI 可复现构建）：jrsoftware/issrc Files/Languages/ChineseSimplified.isl
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: checkedonce
Name: "autostart"; Description: "开机自动启动并挂载全部盘（开机后自动完成挂载）"; GroupDescription: "附加任务："; Flags: unchecked

[Files]
Source: "dist-net\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon
Name: "{userstartup}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Parameters: "autostart"; WorkingDir: "{app}"; Tasks: autostart

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即运行 {#MyAppName}"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent

[Code]
// WinFsp 驱动检测：DLL 或服务注册任一命中（与程序内 FspFs.cs 的检测口径一致）
function WinFspInstalled(): Boolean;
begin
  Result :=
    RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\WinFsp.Launcher') or
    RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\WinFsp.Drv') or
    FileExists(ExpandConstant('{pf32}\WinFsp\bin\winfsp-x64.dll')) or
    FileExists(ExpandConstant('{pf32}\WinFsp\bin\winfsp_x64.dll')) or
    FileExists(ExpandConstant('{pf}\WinFsp\bin\winfsp-x64.dll')) or
    FileExists(ExpandConstant('{pf}\WinFsp\bin\winfsp_x64.dll'));
end;

function InitializeSetup(): Boolean;
var
  Rc: Integer;
begin
  Result := True;
  if not WinFspInstalled() then
  begin
    if MsgBox('未检测到 WinFsp。' #13#10 #13#10 '「本地磁盘」挂载模式依赖 WinFsp 驱动，没有它只能使用网络盘（WebDAV）模式。' #13#10 '是否现在打开 WinFsp 官方下载页？' #13#10 '（也可以先继续安装，稍后手动安装 WinFsp）',
      mbConfirmation, MB_YESNO) = IDYES then
      ShellExec('open', 'https://github.com/winfsp/winfsp/releases/latest', '', '', SW_SHOW, ewNoWait, Rc);
  end;
end;

// 安装前结束正在运行的 WpsMount（避免文件占用导致覆盖失败）
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Rc: Integer;
begin
  Result := '';
  Exec(ExpandConstant('{cmd}'), '/C taskkill /IM WpsMount.exe /F >NUL 2>&1', '', SW_HIDE, ewWaitUntilTerminated, Rc);
end;
