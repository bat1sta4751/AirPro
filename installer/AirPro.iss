; AirPro Windows Installer Script (Inno Setup 6)
; Compiles a signed-ready, LZMA2-compressed native Windows setup wizard for AirPro.

#define MyAppName "AirPro"
#define MyAppVersion "1.0.0"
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

[Code]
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
      if MsgBox('Do you also want to remove AirPro settings and log files (' + AppDataDir + ')?',
                mbConfirmation, MB_YESNO) = IDYES then
      begin
        DelTree(AppDataDir, True, True, True);
      end;
    end;
  end;
end;
