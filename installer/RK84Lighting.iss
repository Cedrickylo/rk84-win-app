; RK84 Lighting — Compact Windows 11 Dark/Light Native Installer & Zero-Residue Uninstaller
; Built with Inno Setup 6.6+ (WizardStyle=modern dynamic)

#define MyAppName "RK84 Lighting"
#ifndef MyAppVersion
  #error MyAppVersion must be passed via /DMyAppVersion=<version> (use scripts\build-installer.ps1).
#endif
#define MyAppPublisher "RK84 Lighting"
#define MyAppExeName "RK84Lighting.exe"
#define PublishDir "..\publish\win-x64"

[Setup]
AppId={{8D4F6A2E-9C1B-4E7A-A521-4C8B9E0D1F34}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\RK84Lighting
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=RK84Lighting-Setup-{#MyAppVersion}
SetupIconFile=..\src\RK84Lighting.App\Assets\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/max
SolidCompression=yes
; Native Windows 11 Dark / Light Mode for both Installer and Uninstaller
WizardStyle=modern dynamic
CloseApplications=force
CloseApplicationsFilter=*.exe
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "Start {#MyAppName} minimized when Windows starts"; GroupDescription: "Startup options"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Optional autostart entry, always cleaned on uninstall
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "RK84Lighting"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Tasks: autostart; Flags: uninsdeletevalue
; Ensure any startup entry toggled later inside the app is also removed cleanly on uninstall
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "RK84Lighting"; Flags: uninsdeletevalue

[UninstallDelete]
; Clean zero-residue uninstall: removes user profiles, settings, logs, and install directory
Type: filesandordirs; Name: "{userappdata}\RK84Lighting"
Type: filesandordirs; Name: "{app}"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#MyAppExeName}"; Flags: nowait skipifnotsilent; Check: HasLaunchAfterUpdateParam

[Code]
var
  DownloadPage: TDownloadWizardPage;

function HasLaunchAfterUpdateParam: Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    if CompareText(ParamStr(I), '/LAUNCHAFTERUPDATE') = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function IsDotNet11DesktopInstalled: Boolean;
var
  FindRec: TFindRec;
  SearchPath: String;
begin
  Result := False;
  SearchPath := ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\11.*');
  if FindFirst(SearchPath, FindRec) then
  begin
    try
      Result := True;
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(
    'Installing Prerequisite',
    'Downloading Microsoft .NET 11 Desktop Runtime (x64)...',
    nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  ResultCode: Integer;
  InstallerPath: String;
begin
  Result := True;
  if (CurPageID = wpReady) and (not IsDotNet11DesktopInstalled) then
  begin
    DownloadPage.Clear;
    DownloadPage.Add('https://aka.ms/dotnet/11.0/windowsdesktop-runtime-win-x64.exe', 'windowsdesktop-runtime-11-x64.exe', '');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
        InstallerPath := ExpandConstant('{tmp}\windowsdesktop-runtime-11-x64.exe');
        if not Exec(InstallerPath, '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
        begin
          MsgBox('Failed to install Microsoft .NET 11 Desktop Runtime automatically. Please install it from https://dotnet.microsoft.com/download/dotnet/11.0.', mbError, MB_OK);
          Result := False;
        end;
      except
        if DownloadPage.AbortedByUser then
          Log('Runtime download canceled by user.')
        else
          SuppressibleMsgBox(AddPeriod(GetExceptionMessage), mbCriticalError, MB_OK, IDOK);
        Result := False;
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
end;
