; RK84 Lighting — Compact Windows 11 Dark/Light Native Installer & Zero-Residue Uninstaller
; Built with Inno Setup 6.6+ (WizardStyle=modern dynamic)

#define MyAppName "RK84 Lighting"
#ifndef MyAppVersion
  #error MyAppVersion must be passed via /DMyAppVersion=<version> (use scripts\build-installer.ps1).
#endif
#define MyAppPublisher "RK84 Lighting"
#define MyAppExeName "RK84Lighting.exe"
#define PublishDir "..\publish\win-x64"
#ifdef BundleDotNetRuntime
  #ifndef PrereqInstallerPath
    #error PrereqInstallerPath must be passed via /DPrereqInstallerPath=<path> when BundleDotNetRuntime is defined.
  #endif
  #define MyOutputBaseFilename "RK84Lighting-Setup-" + MyAppVersion + "-offline"
#else
  #define MyOutputBaseFilename "RK84Lighting-Setup-" + MyAppVersion
#endif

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
OutputBaseFilename={#MyOutputBaseFilename}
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
#ifdef BundleDotNetRuntime
; Bundled .NET 11 Desktop Runtime (x64) for 100% offline installs; extracted only when missing
Source: "{#PrereqInstallerPath}"; DestDir: "{tmp}"; DestName: "windowsdesktop-runtime-11-x64.exe"; Flags: deleteafterinstall nocompression; Check: not IsDotNet11DesktopInstalled
#endif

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
#ifdef BundleDotNetRuntime
Filename: "{tmp}\windowsdesktop-runtime-11-x64.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: "Installing Microsoft .NET 11 Desktop Runtime (x64)..."; Flags: shellexec waituntilterminated; Check: not IsDotNet11DesktopInstalled
#endif
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#MyAppExeName}"; Flags: nowait skipifnotsilent; Check: HasLaunchAfterUpdateParam

[Code]
#ifndef BundleDotNetRuntime
var
  DownloadPage: TDownloadWizardPage;
#endif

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

#ifndef BundleDotNetRuntime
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
        if (not ShellExec('', InstallerPath, '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)) or
           ((ResultCode <> 0) and (ResultCode <> 3010)) then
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
#endif
