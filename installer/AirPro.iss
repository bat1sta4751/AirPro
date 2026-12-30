; AirPro Windows Installer Script (Inno Setup 6)
; Compiles a signed-ready, LZMA2-compressed native Windows setup wizard for AirPro.

#define MyAppName "AirPro"
#define MyAppVersion "1.1.0"
#define MyAppPublisher "AirPro"
#define MyAppExeName "AirPro.exe"
#define MyAppDescription "High-Performance AirPlay Mirroring & Audio Receiver for Windows"

[Setup]
AppId={{B7E4F31A-9D52-4C8E-A1F4-6A9C3E2D8B01}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL=https://github.com/bat1sta4751/AirPro
AppSupportURL=https://github.com/bat1sta4751/AirPro/issues
AppUpdatesURL=https://github.com/bat1sta4751/AirPro/releases
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Setup
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}.0
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
UsedUserAreasWarning=no
OutputDir=..\Release\Installer
OutputBaseFilename=AirPro-Setup-{#MyAppVersion}
SetupIconFile=..\src\AirPro.App\Assets\AirPro.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
AppMutex=Global\AirPro_SingleInstance_Mutex
CloseApplications=force
CloseApplicationsFilter={#MyAppExeName}
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "Start {#MyAppName} minimized to the system tray with Windows"; GroupDescription: "Startup & Network:"; Flags: unchecked
Name: "firewall"; Description: "Allow {#MyAppName} through Windows Defender Firewall (AirPlay && mDNS)"; GroupDescription: "Startup & Network:"; Check: IsAdminInstallMode
Name: "ffmpeg"; Description: "Download && install FFmpeg audio codecs (required for iPhone AirPlay audio)"; GroupDescription: "Audio && Codecs:"; Check: not HasFfmpegDlls

[Files]
Source: "..\Release\Portable\AirPro.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\SECURITY.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Comment: "{#MyAppDescription}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Comment: "{#MyAppDescription}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "AirPro"; ValueData: """{app}\{#MyAppExeName}"" --tray"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
; Configure inbound Windows Firewall rules when installed with administrator privileges
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""AirPro AirPlay Receiver"""; Flags: runhidden; Tasks: firewall
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""AirPro AirPlay Receiver"" dir=in action=allow program=""{app}\{#MyAppExeName}"" enable=yes profile=private,domain"; Flags: runhidden; Tasks: firewall
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""AirPro mDNS Discovery"""; Flags: runhidden; Tasks: firewall
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""AirPro mDNS Discovery"" dir=in action=allow protocol=UDP localport=5353 enable=yes profile=private,domain"; Flags: runhidden; Tasks: firewall

; Offer to launch AirPro right after installation
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Ensure AirPro is closed cleanly and remove firewall rules on uninstall
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM {#MyAppExeName}"; Flags: runhidden; RunOnceId: "KillAirPro"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""AirPro AirPlay Receiver"""; Flags: runhidden; Check: IsAdminInstallMode; RunOnceId: "DelFwApp"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""AirPro mDNS Discovery"""; Flags: runhidden; Check: IsAdminInstallMode; RunOnceId: "DelFwMdns"

[UninstallDelete]
Type: filesandordirs; Name: "{app}\libs"

[Code]
var
  DownloadPage: TDownloadWizardPage;
  FfmpegDownloaded: Boolean;

const
  FfmpegArchiveName = 'ffmpeg-n8.1-latest-win64-gpl-shared-8.1.zip';
  FfmpegArchiveUrl = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n8.1-latest-win64-gpl-shared-8.1.zip';
  FfmpegChecksumsUrl = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/checksums.sha256';

function HasFfmpegDllsInDir(const Dir: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if not DirExists(Dir) then Exit;
  if FindFirst(AddBackslash(Dir) + 'avcodec-*.dll', FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0 then
        begin
          Result := True;
          Break;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function HasFfmpegDlls(): Boolean;
begin
  Result :=
    HasFfmpegDllsInDir(ExpandConstant('{app}')) or
    HasFfmpegDllsInDir(ExpandConstant('{app}\libs')) or
    HasFfmpegDllsInDir(ExpandConstant('{userappdata}\AirPro\libs')) or
    HasFfmpegDllsInDir(ExpandConstant('{commonpf64}\ffmpeg\bin'));
end;

procedure InitializeWizard;
begin
  FfmpegDownloaded := False;
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = wpReady) and WizardIsTaskSelected('ffmpeg') then
  begin
    FfmpegDownloaded := False;
    DownloadPage.Clear;
    DownloadPage.Add(FfmpegChecksumsUrl, 'checksums.sha256', '');
    DownloadPage.Add(FfmpegArchiveUrl, FfmpegArchiveName, '');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
        FfmpegDownloaded := True;
      except
        if DownloadPage.AbortedByUser then
          Log('FFmpeg codec download aborted by user.')
        else
          MsgBox(
            'Could not download FFmpeg audio codecs:' + #13#10 + GetExceptionMessage + #13#10 + #13#10 +
            'AirPro installation will continue without audio codecs. You can install them later from Settings -> Audio -> Codecs.',
            mbInformation, MB_OK);
        FfmpegDownloaded := False;
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
end;

procedure InstallFfmpegFromTemp();
var
  ZipPath, SumPath, DestDir, ScriptPath, ScriptContent, Params: String;
  ResultCode: Integer;
begin
  ZipPath := ExpandConstant('{tmp}\') + FfmpegArchiveName;
  SumPath := ExpandConstant('{tmp}\checksums.sha256');
  DestDir := ExpandConstant('{app}\libs');
  if (not FileExists(ZipPath)) or (not FileExists(SumPath)) then Exit;

  ScriptPath := ExpandConstant('{tmp}\install-ffmpeg.ps1');
  ScriptContent :=
    'param([string]$ZipPath, [string]$ChecksumsPath, [string]$DestDir, [string]$ArchiveName)' + #13#10 +
    '$ErrorActionPreference = "Stop"' + #13#10 +
    '$expected = $null' + #13#10 +
    'foreach ($line in Get-Content -LiteralPath $ChecksumsPath) {' + #13#10 +
    '  if ($line -match "^([0-9a-fA-F]{64})\s+\*?(.+)$") {' + #13#10 +
    '    if ($matches[2].Trim() -ieq $ArchiveName) { $expected = $matches[1].ToLowerInvariant(); break }' + #13#10 +
    '  }' + #13#10 +
    '}' + #13#10 +
    'if (-not $expected) { throw "Checksum entry not found for $ArchiveName" }' + #13#10 +
    '$actual = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()' + #13#10 +
    'if ($actual -ne $expected) { throw "SHA-256 mismatch (expected $expected, got $actual)" }' + #13#10 +
    'Add-Type -AssemblyName System.IO.Compression.FileSystem' + #13#10 +
    'New-Item -ItemType Directory -Force -Path $DestDir | Out-Null' + #13#10 +
    '$zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)' + #13#10 +
    'try {' + #13#10 +
    '  foreach ($entry in $zip.Entries) {' + #13#10 +
    '    if ([string]::IsNullOrEmpty($entry.Name)) { continue }' + #13#10 +
    '    $norm = $entry.FullName -replace "\\", "/"' + #13#10 +
    '    if ($norm -match "(^|/)\.\.(/|$)") { continue }' + #13#10 +
    '    $name = $entry.Name' + #13#10 +
    '    $parts = $norm.Split("/")' + #13#10 +
    '    $isDll = $name -match "^(avcodec|avutil|swresample)-\d+\.dll$"' + #13#10 +
    '    $isLicense = ($parts.Length -le 2) -and ($name -match "^LICENSE")' + #13#10 +
    '    if ($isDll -or $isLicense) {' + #13#10 +
    '      $target = Join-Path $DestDir $name' + #13#10 +
    '      [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)' + #13#10 +
    '    }' + #13#10 +
    '  }' + #13#10 +
    '} finally {' + #13#10 +
    '  $zip.Dispose()' + #13#10 +
    '}' + #13#10;

  if not SaveStringToFile(ScriptPath, ScriptContent, False) then
  begin
    MsgBox('Could not prepare FFmpeg installer script. You can install audio codecs later from Settings -> Audio -> Codecs.', mbInformation, MB_OK);
    Exit;
  end;

  Params :=
    '-NoProfile -ExecutionPolicy Bypass -File "' + ScriptPath + '"' +
    ' -ZipPath "' + ZipPath + '"' +
    ' -ChecksumsPath "' + SumPath + '"' +
    ' -DestDir "' + DestDir + '"' +
    ' -ArchiveName "' + FfmpegArchiveName + '"';

  if (not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
  begin
    MsgBox(
      'FFmpeg audio codecs could not be verified or extracted (exit code ' + IntToStr(ResultCode) + ').' + #13#10 +
      'AirPro will still work for video mirroring. You can install or repair audio codecs later from Settings -> Audio -> Codecs.',
      mbInformation, MB_OK);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('ffmpeg') and FfmpegDownloaded then
    InstallFfmpegFromTemp();
end;

function HasDotNet10DesktopRuntime(): Boolean;
var
  FindRec: TFindRec;
  DotNetDir: String;
begin
  Result := False;
  DotNetDir := ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\10.*');
  if FindFirst(DotNetDir, FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        begin
          Result := True;
          Break;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function InitializeSetup(): Boolean;
var
  ErrCode: Integer;
  Res: Integer;
begin
  Result := True;
  if not HasDotNet10DesktopRuntime() then
  begin
    Res := MsgBox(
      'AirPro requires the .NET 10 Desktop Runtime (x64), which was not detected on this PC.' + #13#10 + #13#10 +
      'Click Yes to open the Microsoft .NET 10 download page, or No to continue installing anyway.',
      mbConfirmation, MB_YESNOCANCEL);
    if Res = IDYES then
    begin
      ShellExec('open', 'https://dotnet.microsoft.com/en-us/download/dotnet/10.0', '', '', SW_SHOWNORMAL, ewNoWait, ErrCode);
      Result := False;
    end
    else if Res = IDCANCEL then
    begin
      Result := False;
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AppDataDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    // Remove startup entry even if it was later toggled from inside AirPro Settings
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'AirPro');

    AppDataDir := ExpandConstant('{userappdata}\AirPro');
    if DirExists(AppDataDir) and not UninstallSilent then
    begin
      if MsgBox('Do you also want to remove AirPro settings, logs, and user-installed codecs (' + AppDataDir + ')?',
                mbConfirmation, MB_YESNO) = IDYES then
      begin
        DelTree(AppDataDir, True, True, True);
      end;
    end;
  end;
end;
