; Barg's Windows installer, built by Scripts\build-release.ps1 with Inno Setup 7.
;
; One setup.exe carries the x64 and ARM64 builds and installs the one that fits the PC, for the
; current user only: no administrator rights, nothing outside the user's profile. The reading
; model and settings in %LOCALAPPDATA%\Barg belong to the app, not the installer, and are kept
; on uninstall unless the user asks to remove them.
;
; If the Microsoft Visual C++ runtime that ONNX Runtime needs is missing or too old, Setup offers
; to download Microsoft's own installer for it, checks its signature and runs it. Only that step
; asks for administrator rights. Declining it, or a failed download, still installs Barg, which
; then explains how to get the runtime.
;
; Barg updates itself by running a newer version of this installer with /SILENT /relaunch=1, which shows
; only the progress and opens Barg again at the end (see windows/Barg/Updates.cs and
; mac/Scripts/make-appcasts.sh).
;
; For testing, /arch=x64 installs the x64 build on an ARM64 PC (it runs under emulation).

#ifndef AppVersion
  #error Build with Scripts\build-release.ps1, which passes AppVersion.
#endif
#define X64Dir "..\artifacts\Barg-" + AppVersion + "-win-x64"
#define Arm64Dir "..\artifacts\Barg-" + AppVersion + "-win-arm64"

[Setup]
; Identifies Barg in Add/Remove Programs across versions. Never change it.
AppId={{A359C31A-0E72-4884-B0D9-06AB14FE5028}
AppName=Barg
AppVersion={#AppVersion}
AppVerName=Barg {#AppVersion}
AppPublisherURL=https://github.com/sallar/barg
AppSupportURL=https://github.com/sallar/barg/issues
AppUpdatesURL=https://github.com/sallar/barg/releases/latest
VersionInfoVersion={#AppVersion}
VersionInfoProductName=Barg
VersionInfoDescription=Barg Setup

; Per user: %LOCALAPPDATA%\Programs\Barg, with no UAC prompt.
PrivilegesRequired=lowest
DefaultDirName={autopf}\Barg
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableWelcomePage=no
CloseApplications=yes
RestartApplications=no

; Windows 10 1809 or later (as the app), on x64 or ARM64 PCs.
MinVersion=10.0.17763
ArchitecturesAllowed=x64compatible or arm64
ArchitecturesInstallIn64BitMode=x64compatible or arm64

LicenseFile=..\..\LICENSE
SetupIconFile=..\Barg\Assets\Barg.ico
UninstallDisplayIcon={app}\Barg.exe
UninstallDisplayName=Barg
WizardStyle=modern dynamic windows11
WizardImageFile=WizardImage-*.png
WizardSmallImageFile=WizardSmall-*.png
; The same transparent images in dark mode, instead of Inno's own dark artwork.
WizardImageFileDynamicDark=WizardImage-*.png
WizardSmallImageFileDynamicDark=WizardSmall-*.png

OutputDir=..\artifacts
OutputBaseFilename=Barg-{#AppVersion}-windows-setup
Compression=lzma2/ultra64
SolidCompression=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
WelcomeLabel2=This will install [name/ver] on this PC.%n%nBarg turns Persian PDF books, scanned or digital, into right-to-left EPUB e-books. The first time you open it, Barg asks you to choose a reading model and downloads it (28 or 47 MB). Books are converted on this PC, and nothing is uploaded unless you choose Fix with AI.
FinishedLabel=Barg is installed. You can open it from the Start menu.%n%nThe first time, Barg asks you to choose a reading model to download. This happens only once.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "vcruntime"; Description: "Install the Microsoft Visual C++ Runtime from Microsoft (Windows asks for permission)"; GroupDescription: "Barg needs this, and it isn’t on this PC yet:"; Check: VCRuntimeMissing

[InstallDelete]
; Clear an earlier install first, so files from another version or architecture don't linger.
; Only the program folder, and only if it is Barg's; never %LOCALAPPDATA%\Barg.
Type: filesandordirs; Name: "{app}\*"; Check: IsBargFolder

[UninstallDelete]
; The program folder, once empty. An install over an earlier one doesn't record creating it.
Type: dirifempty; Name: "{app}"

[Files]
Source: "{#Arm64Dir}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion; Check: InstallArm64
Source: "{#X64Dir}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion; Check: not InstallArm64

[Registry]
; WinSparkle's settings, such as whether to check for updates.
Root: HKCU; Subkey: "Software\Barg"; Flags: dontcreatekey uninsdeletekey

[Icons]
Name: "{autoprograms}\Barg"; Filename: "{app}\Barg.exe"
Name: "{autodesktop}\Barg"; Filename: "{app}\Barg.exe"; Tasks: desktopicon

[Run]
Filename: "{tmp}\vc_redist.exe"; Parameters: "/install /passive /norestart"; StatusMsg: "Installing the Microsoft Visual C++ Runtime…"; Flags: shellexec waituntilterminated skipifdoesntexist; Tasks: vcruntime
Filename: "{app}\Barg.exe"; Description: "{cm:LaunchProgram,Barg}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\Barg.exe"; Flags: nowait; Check: Relaunch

[Code]
function InstallArm64: Boolean;
begin
  Result := IsArm64 and (CompareText(ExpandConstant('{param:arch|}'), 'x64') <> 0);
end;

// Barg started this update and closed itself for it.
function Relaunch: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:relaunch|0}') = '1');
end;

function RuntimeArchitecture: String;
begin
  if InstallArm64 then Result := 'arm64' else Result := 'x64';
end;

// True if the runtime for the build being installed is missing or older than 14.44, the toolset
// ONNX Runtime 1.32 was linked with (the runtime must be at least as new as the build tools).
// Microsoft's installer records it in the 32-bit or the 64-bit registry view; either will do.
function VCRuntimeMissing: Boolean;
var
  Key: String;
  Installed, Major, Minor: Cardinal;
begin
  Key := 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\' + RuntimeArchitecture;
  Result := True;
  if RegQueryDWordValue(HKLM32, Key, 'Installed', Installed) and (Installed = 1) and
     RegQueryDWordValue(HKLM32, Key, 'Major', Major) and RegQueryDWordValue(HKLM32, Key, 'Minor', Minor) and
     ((Major > 14) or ((Major = 14) and (Minor >= 44))) then
    Result := False;
  if RegQueryDWordValue(HKLM64, Key, 'Installed', Installed) and (Installed = 1) and
     RegQueryDWordValue(HKLM64, Key, 'Major', Major) and RegQueryDWordValue(HKLM64, Key, 'Minor', Minor) and
     ((Major > 14) or ((Major = 14) and (Minor >= 44))) then
    Result := False;
end;

// Microsoft's installer runs only if Windows finds it validly signed by Microsoft.
function SignedByMicrosoft(const Path: String): Boolean;
var
  Code: Integer;
  Quoted: String;
begin
  // A PowerShell single-quoted string, with any ' in the path doubled.
  Quoted := Path;
  StringChangeEx(Quoted, '''', '''''', True);
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "$s = Get-AuthenticodeSignature -LiteralPath ''' + Quoted + '''; ' +
    'if ($s.Status -eq ''Valid'' -and $s.SignerCertificate.Subject -like ''*O=Microsoft Corporation*'') { exit 0 } else { exit 1 }"',
    '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

var
  DownloadPage: TDownloadWizardPage;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage('Downloading the Visual C++ Runtime', 'Barg needs it to read pages. It comes from Microsoft.', nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Installer, Failure: String;
begin
  Result := True;
  if (CurPageID <> wpReady) or not WizardIsTaskSelected('vcruntime') then Exit;
  Installer := ExpandConstant('{tmp}\vc_redist.exe');
  Failure := '';
  DownloadPage.Clear;
  // Microsoft's permanent link to the latest supported Visual C++ runtime.
  DownloadPage.Add('https://aka.ms/vc14/vc_redist.' + RuntimeArchitecture + '.exe', 'vc_redist.exe', '');
  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
      if not SignedByMicrosoft(Installer) then
        Failure := 'The file that was downloaded isn’t signed by Microsoft, so it won’t be run.';
    except
      if not DownloadPage.AbortedByUser then
        Failure := 'It couldn’t be downloaded: ' + GetExceptionMessage;
    end;
  finally
    DownloadPage.Hide;
  end;
  if Failure <> '' then begin
    DeleteFile(Installer);
    SuppressibleMsgBox('The Microsoft Visual C++ Runtime won’t be installed. ' + Failure + #13#10#13#10 +
      'Barg will be installed anyway and explains how to get the runtime when you open it.', mbError, MB_OK, IDOK);
  end;
end;

function IsBargFolder: Boolean;
begin
  Result := FileExists(ExpandConstant('{app}\Barg.exe'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Data: String;
begin
  Data := ExpandConstant('{localappdata}\Barg');
  if (CurUninstallStep = usPostUninstall) and DirExists(Data) then
    if SuppressibleMsgBox('Also remove Barg’s reading models and settings from this PC?' + #13#10#13#10 +
        'Keep them if you might install Barg again: the models won’t need to be downloaded a second time.',
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      DelTree(Data, True, True, True);
end;
