; ============================================================================
; TelegramDrive Windows x64 Installer Script (Inno Setup 6)
; ============================================================================

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

#define MyAppName "TelegramDrive"
#define MyAppPublisher "TelegramDrive"
#define MyAppExeName "TelegramDrive.Desktop.exe"
#define MyAppURL "https://my.telegram.org"

[Setup]
AppId={{8F6E2C4D-9B3A-4E12-A8F1-5C3D7E9B2A10}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
WizardStyle=modern
OutputDir=..\..\artifacts\setup
OutputBaseFilename=TelegramDrive_Setup_x64
Compression=lzma2
SolidCompression=yes
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
CloseApplications=yes
RestartApplications=no

[Languages]
#if FileExists(AddBackslash(CompilerPath) + "Languages\Turkish.isl")
Name: "turkish"; MessagesFile: "compiler:Languages\Turkish.isl"
#endif
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "autostart"; Description: "Windows ile başlat"; GroupDescription: "Ek seçenekler:"; Flags: unchecked
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\..\artifacts\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#if !defined(SKIP_MISSING_REDIST) || FileExists("redist\winfsp-x64.msi")
Source: "redist\winfsp-x64.msi"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: NeedsWinFsp
#endif
#if !defined(SKIP_MISSING_REDIST) || FileExists("redist\windowsdesktop-runtime-10-win-x64.exe")
Source: "redist\windowsdesktop-runtime-10-win-x64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: NeedsDotNet10
#endif
#if !defined(SKIP_MISSING_REDIST) || FileExists("redist\VC_redist.x64.exe")
Source: "redist\VC_redist.x64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: NeedsVcRedist
#endif

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "TelegramDrive"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
#if !defined(SKIP_MISSING_REDIST) || FileExists("redist\VC_redist.x64.exe")
Filename: "{tmp}\VC_redist.x64.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: "Visual C++ Redistributable (x64) kuruluyor..."; Flags: waituntilterminated; Check: NeedsVcRedist
#endif
#if !defined(SKIP_MISSING_REDIST) || FileExists("redist\windowsdesktop-runtime-10-win-x64.exe")
Filename: "{tmp}\windowsdesktop-runtime-10-win-x64.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: ".NET 10 Desktop Runtime kuruluyor..."; Flags: waituntilterminated; Check: NeedsDotNet10
#endif
#if !defined(SKIP_MISSING_REDIST) || FileExists("redist\winfsp-x64.msi")
Filename: "msiexec.exe"; Parameters: "/i ""{tmp}\winfsp-x64.msi"" /qn /norestart"; StatusMsg: "WinFsp sanal sürücü bileşeni kuruluyor..."; Flags: waituntilterminated; Check: NeedsWinFsp
#endif
Filename: "{app}\{#MyAppExeName}"; Description: "Kurulum bitince TelegramDrive'ı çalıştır"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
var
  DependencyPage: TWizardPage;
  WinFspStatusLabel: TNewStaticText;
  DotNetStatusLabel: TNewStaticText;
  VcRedistStatusLabel: TNewStaticText;

  TelegramApiPage: TWizardPage;
  ApiIdEdit: TNewEdit;
  ApiHashEdit: TNewEdit;
  SkipApiCheckBox: TNewCheckBox;

function IsWinFspInstalled(): Boolean;
begin
  Result :=
    RegKeyExists(HKLM64, 'SOFTWARE\WinFsp') or
    RegKeyExists(HKLM32, 'SOFTWARE\WinFsp') or
    RegKeyExists(HKLM64, 'SOFTWARE\WOW6432Node\WinFsp');
end;

function CheckDotNet10SharedFxInRoot(const RootKey: Integer): Boolean;
var
  SubKey: string;
  ValueNames: TArrayOfString;
  I: Integer;
  Val: Cardinal;
begin
  Result := False;
  SubKey := 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App';
  if RegGetValueNames(RootKey, SubKey, ValueNames) then
  begin
    for I := 0 to GetArrayLength(ValueNames) - 1 do
    begin
      if Pos('10.', ValueNames[I]) = 1 then
      begin
        if RegQueryDWordValue(RootKey, SubKey, ValueNames[I], Val) then
        begin
          if Val > 0 then
          begin
            Result := True;
            Exit;
          end;
        end
        else
        begin
          Result := True;
          Exit;
        end;
      end;
    end;
  end;
end;

function IsDotNet10DesktopInstalled(): Boolean;
begin
  Result :=
    CheckDotNet10SharedFxInRoot(HKLM64) or
    CheckDotNet10SharedFxInRoot(HKLM32);
end;

function IsVcRedistInstalled(): Boolean;
var
  InstalledVal: Cardinal;
begin
  Result := False;
  if RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Installed', InstalledVal) then
  begin
    if InstalledVal = 1 then
    begin
      Result := True;
      Exit;
    end;
  end;
  if RegQueryDWordValue(HKLM32, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Installed', InstalledVal) then
  begin
    Result := (InstalledVal = 1);
  end;
end;

function NeedsWinFsp(): Boolean;
begin
  Result := not IsWinFspInstalled();
end;

function NeedsDotNet10(): Boolean;
begin
  Result := not IsDotNet10DesktopInstalled();
end;

function NeedsVcRedist(): Boolean;
begin
  Result := not IsVcRedistInstalled();
end;

procedure UpdateStatusLabel(const StatusLabel: TNewStaticText; const IsInstalled: Boolean);
begin
  if IsInstalled then
  begin
    StatusLabel.Caption := 'Yüklü';
    StatusLabel.Font.Color := $007A00;
  end
  else
  begin
    StatusLabel.Caption := 'Yüklenecek';
    StatusLabel.Font.Color := $B45309;
  end;
end;

procedure RefreshDependencyStatuses();
begin
  UpdateStatusLabel(WinFspStatusLabel, IsWinFspInstalled());
  UpdateStatusLabel(DotNetStatusLabel, IsDotNet10DesktopInstalled());
  UpdateStatusLabel(VcRedistStatusLabel, IsVcRedistInstalled());
end;

procedure CreateDependencyRow(
  const Page: TWizardPage;
  const TopPos: Integer;
  const TitleText: string;
  const DescText: string;
  var OutStatusLabel: TNewStaticText);
var
  TitleLabel: TNewStaticText;
  DescLabel: TNewStaticText;
  Divider: TBevel;
begin
  TitleLabel := TNewStaticText.Create(Page);
  TitleLabel.Parent := Page.Surface;
  TitleLabel.Left := 0;
  TitleLabel.Top := ScaleY(TopPos);
  TitleLabel.Width := Page.SurfaceWidth - ScaleX(110);
  TitleLabel.Font.Style := [fsBold];
  TitleLabel.ShowAccelChar := False;
  TitleLabel.Caption := TitleText;

  OutStatusLabel := TNewStaticText.Create(Page);
  OutStatusLabel.Parent := Page.Surface;
  OutStatusLabel.Left := Page.SurfaceWidth - ScaleX(100);
  OutStatusLabel.Top := ScaleY(TopPos);
  OutStatusLabel.Width := ScaleX(100);
  OutStatusLabel.Font.Style := [fsBold];
  OutStatusLabel.ShowAccelChar := False;
  OutStatusLabel.Caption := '';

  DescLabel := TNewStaticText.Create(Page);
  DescLabel.Parent := Page.Surface;
  DescLabel.Left := 0;
  DescLabel.Top := ScaleY(TopPos + 18);
  DescLabel.Width := Page.SurfaceWidth - ScaleX(110);
  DescLabel.Font.Color := clGrayText;
  DescLabel.ShowAccelChar := False;
  DescLabel.Caption := DescText;

  Divider := TBevel.Create(Page);
  Divider.Parent := Page.Surface;
  Divider.Left := 0;
  Divider.Top := ScaleY(TopPos + 42);
  Divider.Width := Page.SurfaceWidth;
  Divider.Height := ScaleY(2);
  Divider.Shape := bsTopLine;
end;

procedure MyTelegramLinkClick(Sender: TObject);
var
  ErrorCode: Integer;
begin
  ShellExec('open', '{#MyAppURL}', '', '', SW_SHOW, ewNoWait, ErrorCode);
end;

procedure UpdateApiInputsState();
var
  InputsEnabled: Boolean;
begin
  InputsEnabled := not SkipApiCheckBox.Checked;
  ApiIdEdit.Enabled := InputsEnabled;
  ApiHashEdit.Enabled := InputsEnabled;
  if InputsEnabled then
  begin
    ApiIdEdit.Color := clWindow;
    ApiHashEdit.Color := clWindow;
  end
  else
  begin
    ApiIdEdit.Color := clBtnFace;
    ApiHashEdit.Color := clBtnFace;
  end;
end;

procedure SkipApiCheckboxClick(Sender: TObject);
begin
  UpdateApiInputsState();
end;

function TryParsePositiveInt32(const S: string): Boolean;
var
  I: Integer;
  Acc: Int64;
  Digit: Integer;
begin
  Result := False;
  if Length(S) = 0 then
    Exit;

  Acc := 0;
  for I := 1 to Length(S) do
  begin
    if (S[I] < '0') or (S[I] > '9') then
      Exit;
    Digit := Ord(S[I]) - Ord('0');
    Acc := Acc * 10 + Digit;
    if Acc > 2147483647 then
      Exit;
  end;

  Result := Acc > 0;
end;

function IsValidApiHash(const S: string): Boolean;
var
  I: Integer;
  C: Char;
begin
  Result := False;
  if Length(S) <> 32 then
    Exit;

  for I := 1 to 32 do
  begin
    C := S[I];
    if not (((C >= '0') and (C <= '9')) or
            ((C >= 'a') and (C <= 'f')) or
            ((C >= 'A') and (C <= 'F'))) then
      Exit;
  end;

  Result := True;
end;

procedure InitializeWizard();
var
  DepIntroLabel: TNewStaticText;
  ApiHeaderLabel: TNewStaticText;
  ApiLinkLabel: TNewStaticText;
  ApiIdLabel: TNewStaticText;
  ApiHashLabel: TNewStaticText;
begin
  { Page 1: Bağımlılık Kontrolü }
  DependencyPage := CreateCustomPage(
    wpWelcome,
    'Sistem Bağımlılıkları',
    'TelegramDrive için gerekli çalışma zamanı ve sürücü bileşenlerinin durumu.'
  );

  DepIntroLabel := TNewStaticText.Create(DependencyPage);
  DepIntroLabel.Parent := DependencyPage.Surface;
  DepIntroLabel.Left := 0;
  DepIntroLabel.Top := 0;
  DepIntroLabel.Width := DependencyPage.SurfaceWidth;
  DepIntroLabel.Height := ScaleY(34);
  DepIntroLabel.WordWrap := True;
  DepIntroLabel.ShowAccelChar := False;
  DepIntroLabel.Caption :=
    'Kuruluma başlamadan önce sisteminizdeki gerekli bileşenler kontrol edildi. ' +
    '"Yüklenecek" olarak işaretlenen bileşenler kurulum sırasında otomatik kurulacaktır.';

  CreateDependencyRow(
    DependencyPage,
    46,
    'WinFsp (Windows File System Proxy)',
    'Sanal sürücü (T:\) bağlama altyapısı için gereklidir.',
    WinFspStatusLabel
  );

  CreateDependencyRow(
    DependencyPage,
    102,
    '.NET 10 Desktop Runtime (x64)',
    'TelegramDrive masaüstü uygulamasının çalışması için gereklidir.',
    DotNetStatusLabel
  );

  CreateDependencyRow(
    DependencyPage,
    158,
    'Microsoft Visual C++ Redistributable (x64)',
    'Yerel kütüphaneler ve SQLite/WinFsp uyumluluğu için gereklidir.',
    VcRedistStatusLabel
  );

  RefreshDependencyStatuses();

  { Page 2: Telegram API Anahtarı Yapılandırma }
  TelegramApiPage := CreateCustomPage(
    DependencyPage.ID,
    'Telegram API Yapılandırması',
    'Telegram hesabınızla bağlantı kurmak için API_ID ve API_HASH bilgilerinizi girin.'
  );

  ApiHeaderLabel := TNewStaticText.Create(TelegramApiPage);
  ApiHeaderLabel.Parent := TelegramApiPage.Surface;
  ApiHeaderLabel.Left := 0;
  ApiHeaderLabel.Top := 0;
  ApiHeaderLabel.Width := TelegramApiPage.SurfaceWidth;
  ApiHeaderLabel.AutoSize := True;
  ApiHeaderLabel.ShowAccelChar := False;
  ApiHeaderLabel.Caption := 'Kendi API anahtarınızı buradan alabilirsiniz:';

  ApiLinkLabel := TNewStaticText.Create(TelegramApiPage);
  ApiLinkLabel.Parent := TelegramApiPage.Surface;
  ApiLinkLabel.Left := 0;
  ApiLinkLabel.Top := ScaleY(20);
  ApiLinkLabel.AutoSize := True;
  ApiLinkLabel.Font.Color := clHotLight;
  ApiLinkLabel.Font.Style := [fsUnderline];
  ApiLinkLabel.Cursor := crHand;
  ApiLinkLabel.ShowAccelChar := False;
  ApiLinkLabel.Caption := '{#MyAppURL}';
  ApiLinkLabel.OnClick := @MyTelegramLinkClick;

  ApiIdLabel := TNewStaticText.Create(TelegramApiPage);
  ApiIdLabel.Parent := TelegramApiPage.Surface;
  ApiIdLabel.Left := 0;
  ApiIdLabel.Top := ScaleY(52);
  ApiIdLabel.AutoSize := True;
  ApiIdLabel.ShowAccelChar := False;
  ApiIdLabel.Caption := 'API_ID (ör. 12345678):';

  ApiIdEdit := TNewEdit.Create(TelegramApiPage);
  ApiIdEdit.Parent := TelegramApiPage.Surface;
  ApiIdEdit.Left := 0;
  ApiIdEdit.Top := ScaleY(70);
  ApiIdEdit.Width := TelegramApiPage.SurfaceWidth;
  ApiIdEdit.MaxLength := 12;
  ApiIdEdit.Text := '';

  ApiHashLabel := TNewStaticText.Create(TelegramApiPage);
  ApiHashLabel.Parent := TelegramApiPage.Surface;
  ApiHashLabel.Left := 0;
  ApiHashLabel.Top := ScaleY(104);
  ApiHashLabel.AutoSize := True;
  ApiHashLabel.ShowAccelChar := False;
  ApiHashLabel.Caption := 'API_HASH (32 karakterli hex):';

  ApiHashEdit := TNewEdit.Create(TelegramApiPage);
  ApiHashEdit.Parent := TelegramApiPage.Surface;
  ApiHashEdit.Left := 0;
  ApiHashEdit.Top := ScaleY(122);
  ApiHashEdit.Width := TelegramApiPage.SurfaceWidth;
  ApiHashEdit.MaxLength := 64;
  ApiHashEdit.Text := '';

  SkipApiCheckBox := TNewCheckBox.Create(TelegramApiPage);
  SkipApiCheckBox.Parent := TelegramApiPage.Surface;
  SkipApiCheckBox.Left := 0;
  SkipApiCheckBox.Top := ScaleY(158);
  SkipApiCheckBox.Width := TelegramApiPage.SurfaceWidth;
  SkipApiCheckBox.Caption := 'Daha sonra uygulama içinden gireceğim';
  SkipApiCheckBox.Checked := False;
  SkipApiCheckBox.OnClick := @SkipApiCheckboxClick;

  UpdateApiInputsState();
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = DependencyPage.ID then
    RefreshDependencyStatuses();
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  ApiIdStr: string;
  ApiHashStr: string;
begin
  Result := True;

  if CurPageID = TelegramApiPage.ID then
  begin
    if SkipApiCheckBox.Checked then
      Exit;

    ApiIdStr := Trim(ApiIdEdit.Text);
    ApiHashStr := Trim(ApiHashEdit.Text);
    ApiIdEdit.Text := ApiIdStr;
    ApiHashEdit.Text := ApiHashStr;

    if not TryParsePositiveInt32(ApiIdStr) then
    begin
      MsgBox(
        'Geçersiz API_ID değeri.' + #13#10 +
        'Lütfen pozitif bir tam sayı girin veya "Daha sonra uygulama içinden gireceğim" seçeneğini işaretleyin.',
        mbError,
        MB_OK
      );
      WizardForm.ActiveControl := ApiIdEdit;
      Result := False;
      Exit;
    end;

    if not IsValidApiHash(ApiHashStr) then
    begin
      MsgBox(
        'Geçersiz API_HASH değeri.' + #13#10 +
        'API_HASH tam olarak 32 adet onaltılık (0-9, a-f) karakterden oluşmalıdır.',
        mbError,
        MB_OK
      );
      WizardForm.ActiveControl := ApiHashEdit;
      Result := False;
      Exit;
    end;
  end;
end;

procedure WriteEncryptedConfig(const ApiIdStr, ApiHashStr: string);
var
  ScriptPath: string;
  ConfigPath: string;
  PsScript: string;
  StartWithWinArg: string;
  Params: string;
  ResultCode: Integer;
begin
  ScriptPath := ExpandConstant('{tmp}\td-write-config.ps1');
  ConfigPath := ExpandConstant('{userappdata}\TelegramDrive\config.json');

  if WizardIsTaskSelected('autostart') then
    StartWithWinArg := '1'
  else
    StartWithWinArg := '0';

  PsScript :=
    'param([int]$ApiId, [string]$ApiHash, [string]$ConfigPath, [int]$StartWithWindows)' + #13#10 +
    '$ErrorActionPreference = "Stop"' + #13#10 +
    'Add-Type -AssemblyName System.Security' + #13#10 +
    '$dir = Split-Path -Parent $ConfigPath' + #13#10 +
    'if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }' + #13#10 +
    '$bytes = [System.Text.Encoding]::UTF8.GetBytes($ApiHash)' + #13#10 +
    '$encrypted = [System.Security.Cryptography.ProtectedData]::Protect($bytes, $null, [System.Security.Cryptography.DataProtectionScope]::CurrentUser)' + #13#10 +
    '$protectedHash = [Convert]::ToBase64String($encrypted)' + #13#10 +
    '$driveLetter = "T"' + #13#10 +
    '$cacheMaxBytes = [int64]10737418240' + #13#10 +
    '$theme = "Dark"' + #13#10 +
    '$deviceName = $env:COMPUTERNAME' + #13#10 +
    'if (Test-Path -LiteralPath $ConfigPath) {' + #13#10 +
    '  try {' + #13#10 +
    '    $existing = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json' + #13#10 +
    '    if ($existing.driveLetter) { $driveLetter = [string]$existing.driveLetter }' + #13#10 +
    '    if ($existing.cacheMaxBytes) { $cacheMaxBytes = [int64]$existing.cacheMaxBytes }' + #13#10 +
    '    if ($existing.theme) { $theme = [string]$existing.theme }' + #13#10 +
    '    if ($existing.deviceName) { $deviceName = [string]$existing.deviceName }' + #13#10 +
    '  } catch {}' + #13#10 +
    '}' + #13#10 +
    '$cfg = [ordered]@{' + #13#10 +
    '  apiId = $ApiId' + #13#10 +
    '  apiHash = $null' + #13#10 +
    '  apiHashProtected = $protectedHash' + #13#10 +
    '  driveLetter = $driveLetter' + #13#10 +
    '  cacheMaxBytes = $cacheMaxBytes' + #13#10 +
    '  startWithWindows = ($StartWithWindows -ne 0)' + #13#10 +
    '  theme = $theme' + #13#10 +
    '  deviceName = $deviceName' + #13#10 +
    '}' + #13#10 +
    '$json = $cfg | ConvertTo-Json -Depth 4' + #13#10 +
    '[System.IO.File]::WriteAllText($ConfigPath, $json, [System.Text.UTF8Encoding]::new($false))' + #13#10;

  if not SaveStringToFile(ScriptPath, PsScript, False) then
  begin
    Log('Failed to write temporary PowerShell config script.');
    Exit;
  end;

  Params :=
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden ' +
    '-File "' + ScriptPath + '" ' +
    '-ApiId ' + ApiIdStr + ' ' +
    '-ApiHash "' + ApiHashStr + '" ' +
    '-ConfigPath "' + ConfigPath + '" ' +
    '-StartWithWindows ' + StartWithWinArg;

  if not Exec('powershell.exe', Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
  begin
    Log('PowerShell DPAPI config write failed with exit code: ' + IntToStr(ResultCode));
    if not WizardSilent() then
    begin
      MsgBox(
        'API yapılandırma dosyası yazılamadı. Telegram API bilgilerinizi uygulama içindeki Ayarlar ekranından girebilirsiniz.',
        mbInformation,
        MB_OK
      );
    end;
  end;

  DeleteFile(ScriptPath);
end;

function IsTelegramDriveRunning(): Boolean;
var
  ResultCode: Integer;
begin
  Result :=
    Exec(
      ExpandConstant('{cmd}'),
      '/c tasklist /FI "IMAGENAME eq {#MyAppExeName}" /NH | find /I "{#MyAppExeName}" >nul',
      '',
      SW_HIDE,
      ewWaitUntilTerminated,
      ResultCode
    ) and (ResultCode = 0);
end;

procedure StopRunningTelegramDrive(const AppExePath: string);
var
  ResultCode: Integer;
  Attempts: Integer;
begin
  if not IsTelegramDriveRunning() then
    Exit;

  if FileExists(AppExePath) then
  begin
    Exec(AppExePath, '--unmount-and-exit', '', SW_HIDE, ewNoWait, ResultCode);

    { Wait up to 10 seconds (40 * 250ms) for clean virtual drive unmount and exit }
    for Attempts := 1 to 40 do
    begin
      Sleep(250);
      if not IsTelegramDriveRunning() then
        Exit;
    end;
  end;

  { Fallback force kill only if process is still hung }
  if IsTelegramDriveRunning() then
  begin
    Exec('taskkill.exe', '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(500);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
begin
  Result := '';
  StopRunningTelegramDrive(ExpandConstant('{app}\{#MyAppExeName}'));
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ApiIdStr: string;
  ApiHashStr: string;
begin
  if CurStep = ssPostInstall then
  begin
    if not SkipApiCheckBox.Checked then
    begin
      ApiIdStr := Trim(ApiIdEdit.Text);
      ApiHashStr := Trim(ApiHashEdit.Text);
      if (ApiIdStr <> '') and (ApiHashStr <> '') then
      begin
        WriteEncryptedConfig(ApiIdStr, ApiHashStr);
      end;
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  RunValue: string;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopRunningTelegramDrive(ExpandConstant('{app}\{#MyAppExeName}'));
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    if RegQueryStringValue(HKCU, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Run', 'TelegramDrive', RunValue) then
    begin
      if Pos(Lowercase(ExpandConstant('{app}')), Lowercase(RunValue)) > 0 then
      begin
        RegDeleteValue(HKCU, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Run', 'TelegramDrive');
      end;
    end;
  end;
end;
