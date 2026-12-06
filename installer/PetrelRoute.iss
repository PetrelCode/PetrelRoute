; PetrelRoute 安装包脚本（Inno Setup 6）
; 编译：ISCC.exe PetrelRoute.iss

#define AppName "PetrelRoute"
; 版本号可由 ISCC /DAppVersion=x.y.z 覆盖
#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#define AppPublisher "PetrelCode"
#define AppExe "PetrelRoute.exe"
#define AppId "{{A3F1C0D2-8B47-4E52-9C71-5D2E9A1F3B64}"

[Setup]
AppId={#AppId}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion={#AppVersion}
VersionInfoCompany={#AppPublisher}
VersionInfoDescription={#AppName} 安装程序
VersionInfoProductName={#AppName}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableWelcomePage=no
; 只有中文一种语言，直接进入向导，不再弹「选择安装语言」
ShowLanguageDialog=no
OutputDir=..\release
OutputBaseFilename={#AppName}-Setup-{#AppVersion}
SetupIconFile=..\assets\app.ico
; 向导右上角的产品标记（与程序图标同源；Inno 按当前 DPI 自动挑选最匹配的尺寸）
WizardSmallImageFile=..\assets\wizard-small.png,..\assets\wizard-small-2x.png,..\assets\wizard-small-3x.png
; 向导左侧大图：深色图纸 + 分流路径
WizardImageFile=..\assets\wizard-large.png,..\assets\wizard-large-2x.png,..\assets\wizard-large-3x.png
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
; 升级时由 PrepareToInstall 自己停服务、杀客户端，不用 Inno 的 Restart Manager
CloseApplications=no
RestartApplications=no

[Languages]
Name: "cn"; MessagesFile: "ChineseSimplified.isl"
; 只需要中文安装界面；若以后要加英文，取消下一行注释并删掉 ShowLanguageDialog=no
; Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "登录 Windows 时自动启动托盘图标"; GroupDescription: "启动选项："; Flags: unchecked

[Files]
Source: "..\dist\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\卸载 {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; \
    ValueName: "PetrelRoute.Client"; ValueData: """{app}\{#AppExe}"" --autostart"; \
    Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#AppExe}"; Parameters: "install"; \
    StatusMsg: "正在注册 Windows 服务…"; Flags: runhidden waituntilterminated
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; \
    Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\{#AppExe}"; Parameters: "uninstall"; \
    Flags: runhidden waituntilterminated; RunOnceId: "StopPetrelService"
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM {#AppExe}"; \
    Flags: runhidden waituntilterminated; RunOnceId: "KillPetrelClient"

; 卸载时一并清掉运行时数据：规则、托管路由记录、解析缓存、日志、客户端缓存
; 顺序上 UninstallDelete 在 UninstallRun 之后执行，此时服务已停、文件不再被占用
[UninstallDelete]
Type: filesandordirs; Name: "{commonappdata}\{#AppName}"
Type: filesandordirs; Name: "{localappdata}\{#AppName}"

[Code]
{ 升级安装前：先卸掉旧服务（会带回路由清理），再杀掉托盘客户端，避免文件被占用 }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  OldExe: String;
begin
  OldExe := ExpandConstant('{app}\{#AppExe}');
  if FileExists(OldExe) then
    Exec(OldExe, 'uninstall', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe}', '',
       SW_HIDE, ewWaitUntilTerminated, ResultCode);

  Sleep(500);
  Result := '';
end;

{ 装完检查服务是否真的注册上了 }
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    if not RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\PetrelRoute') then
      MsgBox('服务注册失败。请以管理员身份手动执行：' + #13#10 +
             ExpandConstant('{app}\{#AppExe}') + ' install', mbError, MB_OK);
  end;
end;
