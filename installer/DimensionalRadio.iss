; 次元电台（Dimensional Radio）Windows 安装程序脚本（Inno Setup 6）
; 本地或 GitHub Actions 调用示例：
;   iscc /DMyAppVersion=1.3.2 /DSourceDir=..\dist\publish /DOutputDir=..\dist installer\DimensionalRadio.iss

#ifndef MyAppVersion
  #define MyAppVersion "1.3.2"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

#define MyAppName "次元电台 Dimensional Radio"
#define MyAppExeName "DimensionalRadio.exe"
#define MyAppPublisher "Gorden-86"
#define MyAppURL "https://github.com/DimensionalRadio/DimensionalRadio"

[Setup]
AppId={{E8A91C3B-4D7E-4F2B-9A61-3C8F7D2E5104}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
VersionInfoVersion={#MyAppVersion}
VersionInfoProductName={#MyAppName}
VersionInfoDescription=次元电台安装程序
DefaultDirName={autopf}\DimensionalRadio
DefaultGroupName=次元电台
DisableProgramGroupPage=yes
DisableWelcomePage=no
LicenseFile=..\LICENSE
OutputDir={#OutputDir}
#ifdef PreviewUiOnly
OutputBaseFilename=DimensionalRadio-UI-Preview
Compression=none
SolidCompression=no
#else
OutputBaseFilename=DimensionalRadio-Setup-v{#MyAppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
#endif
SetupIconFile=..\src\DimensionalRadio.App\Assets\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
#if VER >= 0x06070000
WizardStyle=modern dynamic
WizardBackImageFile=assets\wizard-back-light.png
WizardBackImageFileDynamicDark=assets\wizard-back-dark.png
WizardBackColor=#F5F7FF
WizardBackColorDynamicDark=#10131E
WizardSmallImageFile=
WizardSmallImageFileDynamicDark=
WizardImageFile=assets\wizard-side-light.bmp
WizardImageFileDynamicDark=assets\wizard-side-dark.bmp
#elif VER >= 0x06060000
WizardStyle=modern dynamic windows11
WizardSmallImageFile=assets\wizard-small-light.bmp
WizardSmallImageFileDynamicDark=assets\wizard-small-dark.bmp
WizardImageFile=assets\wizard-side-light.bmp
WizardImageFileDynamicDark=assets\wizard-side-dark.bmp
#else
WizardStyle=modern
WizardSmallImageFile=assets\wizard-small-light.bmp
WizardImageFile=assets\wizard-side-light.bmp
#endif
WizardSizePercent=115,115
WizardImageStretch=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
CloseApplications=force
RestartApplications=no
ShowLanguageDialog=no
UsePreviousLanguage=no
LanguageDetectionMethod=uilanguage
ChangesAssociations=yes

[Languages]
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[LangOptions]
DialogFontName=Microsoft YaHei UI
DialogFontSize=9
WelcomeFontName=Microsoft YaHei UI
WelcomeFontSize=15

[Messages]
chinesesimplified.WelcomeLabel1=欢迎安装 次元电台
chinesesimplified.WelcomeLabel2=桌面动态壁纸 · 演出舞台 · 歌词与外设灯效联动%n%n即将在你的电脑上安装 [name/ver]。建议先关闭正在运行的其他程序，然后点击「下一步」继续。
chinesesimplified.FinishedHeadingLabel=安装已完成
english.WelcomeLabel1=Welcome to Dimensional Radio
english.WelcomeLabel2=Dynamic Wallpapers · Desktop Stage · Lyrics & RGB Sync%n%nThis will install [name/ver] on your computer. Click Next to continue.
english.FinishedHeadingLabel=Installation Complete

[CustomMessages]
chinesesimplified.CreateDesktopIcon=创建桌面快捷方式
english.CreateDesktopIcon=Create a desktop shortcut
chinesesimplified.AutoStart=开机自动启动
english.AutoStart=Launch automatically on Windows startup
chinesesimplified.AdditionalIcons=附加选项:
english.AdditionalIcons=Additional options:
chinesesimplified.LaunchApp=立即启动 次元电台
english.LaunchApp=Launch Dimensional Radio

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce
Name: "autostart"; Description: "{cm:AutoStart}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce

[Files]
#ifndef PreviewUiOnly
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#endif

[Icons]
Name: "{group}\次元电台"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载次元电台"; Filename: "{uninstallexe}"
Name: "{autodesktop}\次元电台"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKA; Subkey: "Software\Classes\.drpack"; ValueType: string; ValueName: ""; ValueData: "DimensionalRadio.WorkPack"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.WorkPack"; ValueType: string; ValueName: ""; ValueData: "次元电台作品包"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.WorkPack\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"",0"
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.WorkPack\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""
Root: HKA; Subkey: "Software\Classes\.drshow"; ValueType: string; ValueName: ""; ValueData: "DimensionalRadio.ShowPack"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.ShowPack"; ValueType: string; ValueName: ""; ValueData: "次元电台演出套装"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.ShowPack\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"",0"
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.ShowPack\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""
Root: HKA; Subkey: "Software\Classes\.drweb"; ValueType: string; ValueName: ""; ValueData: "DimensionalRadio.WebWallpaper"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.WebWallpaper"; ValueType: string; ValueName: ""; ValueData: "次元电台网页壁纸包"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.WebWallpaper\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"",0"
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.WebWallpaper\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""
Root: HKA; Subkey: "Software\Classes\.drvid"; ValueType: string; ValueName: ""; ValueData: "DimensionalRadio.EncryptedVideo"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\.drvid"; ValueType: string; ValueName: "PerceivedType"; ValueData: "video"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\.drvid\ShellEx\{{e357fccd-a995-4576-b01f-234630154e96}"; ValueType: string; ValueName: ""; ValueData: "{{6F9A3C7E-4D1B-4E2A-9B8D-7C1E5F2A3B4C}"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.EncryptedVideo"; ValueType: string; ValueName: ""; ValueData: "次元电台特供视频壁纸"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.EncryptedVideo"; ValueType: dword; ValueName: "Treatment"; ValueData: "3"
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.EncryptedVideo"; ValueType: string; ValueName: "TypeOverlay"; ValueData: """{app}\{#MyAppExeName}"",0"
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.EncryptedVideo\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"",0"
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.EncryptedVideo\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""
Root: HKA; Subkey: "Software\Classes\CLSID\{{6F9A3C7E-4D1B-4E2A-9B8D-7C1E5F2A3B4C}"; ValueType: string; ValueName: ""; ValueData: "DimensionalRadio .drvid Thumbnail Provider"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\CLSID\{{6F9A3C7E-4D1B-4E2A-9B8D-7C1E5F2A3B4C}\InprocServer32"; ValueType: string; ValueName: ""; ValueData: "{app}\shell-thumbnail\DimensionalRadio.ShellThumbnail.comhost.dll"
Root: HKA; Subkey: "Software\Classes\CLSID\{{6F9A3C7E-4D1B-4E2A-9B8D-7C1E5F2A3B4C}\InprocServer32"; ValueType: string; ValueName: "ThreadingModel"; ValueData: "Apartment"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "DimensionalRadio"; ValueData: """{app}\{#MyAppExeName}"""; Tasks: autostart; Flags: uninsdeletevalue
; 在 Windows 图形设置中登记本程序，默认高性能显卡（0=让 Windows 决定，1=节能，2=高性能）。
; createvalueifdoesntexist 保住用户自己改过的选择；uninsdeletevalue 卸载时清掉，免得留下指向空路径的条目。
Root: HKCU; Subkey: "Software\Microsoft\DirectX\UserGpuPreferences"; ValueType: string; ValueName: "{app}\{#MyAppExeName}"; ValueData: "GpuPreference=2;"; Flags: createvalueifdoesntexist uninsdeletevalue

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent

[Code]
var
  FooterLabel: TLabel;

procedure InitializeWizard;
begin
  // 内页左下角透明版本标注：不读取 Height，避开 Inno Setup 6.7 样式初始化时的 Canvas 异常
  FooterLabel := TLabel.Create(WizardForm);
  FooterLabel.Parent := WizardForm;
  FooterLabel.Transparent := True;
  FooterLabel.AutoSize := True;
  FooterLabel.Caption := '次元电台 Dimensional Radio · v{#MyAppVersion}';
  FooterLabel.Left := ScaleX(20);
  FooterLabel.Top := WizardForm.CancelButton.Top + ScaleY(5);
  FooterLabel.Anchors := [akLeft, akBottom];
  FooterLabel.Visible := False;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  FooterLabel.Visible := (CurPageID <> wpWelcome);
end;
