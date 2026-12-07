#define MyAppName "SoundPal"
#define MyAppVersion "1.0.2"
#define MyAppPublisher "SoundPal"
#define MyAppExeName "SoundPal.exe"

; 默认用 publish 目录里的 exe，可用 ISCC /DAppExePath=... 覆盖（避免运行中的程序锁住文件）
#ifndef AppExePath
  #define AppExePath "..\publish\SoundPal\SoundPal.exe"
#endif

[Setup]
AppId={{AD85ED93-E1C0-4F47-9FBE-66674F6078FF}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\SoundPal
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=SoundPal-{#MyAppVersion}-Setup
SetupIconFile=..\src\SoundPal.App\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
ShowLanguageDialog=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: unchecked

[Files]
Source: "{#AppExePath}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\SoundPal"; Filename: "{app}\SoundPal.exe"
Name: "{group}\卸载 SoundPal"; Filename: "{uninstallexe}"
Name: "{autodesktop}\SoundPal"; Filename: "{app}\SoundPal.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "运行 SoundPal"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurStepChanged(CurStep: TSetupStep);
var
  ErrorCode: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    if WizardSilent then Exit;
    if MsgBox('SoundPal 需要 VB-CABLE 虚拟声卡才能工作。' + #13#10 +
              '如果你还没安装，请到 vb-audio.com 下载安装后再使用。' + #13#10 + #13#10 +
              '现在打开 VB-CABLE 下载页面吗？', mbConfirmation, MB_YESNO) = IDYES then
      ShellExec('open', 'https://vb-audio.com/Cable/', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
  end;
end;
