; Barg's Windows installer, built by Scripts\build-release.ps1 with Inno Setup 7.
;
; One setup.exe carries the x64 and ARM64 builds and installs the one that fits the PC, for the
; current user only: no administrator rights, nothing outside the user's profile. The reading
; model and settings in %LOCALAPPDATA%\Barg belong to the app, not the installer, and are kept
; on uninstall unless the user asks to remove them.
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

OutputDir=..\artifacts
OutputBaseFilename=Barg-{#AppVersion}-windows-setup
Compression=lzma2/ultra64
SolidCompression=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
WelcomeLabel2=This will install [name/ver] on this PC.%n%nBarg turns Persian PDF books, scanned or digital, into right-to-left EPUB e-books. The first time you open it, Barg asks to download its reading model (about 47 MB). Books are converted on this PC and never uploaded.
FinishedLabel=Barg is installed. You can open it from the Start menu.%n%nThe first time, Barg asks to download its reading model. This happens only once.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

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

[Icons]
Name: "{autoprograms}\Barg"; Filename: "{app}\Barg.exe"
Name: "{autodesktop}\Barg"; Filename: "{app}\Barg.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Barg.exe"; Description: "{cm:LaunchProgram,Barg}"; Flags: nowait postinstall skipifsilent

[Code]
function InstallArm64: Boolean;
begin
  Result := IsArm64 and (CompareText(ExpandConstant('{param:arch|}'), 'x64') <> 0);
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
    if SuppressibleMsgBox('Also remove Barg’s reading model and settings from this PC?' + #13#10#13#10 +
        'Keep them if you might install Barg again: the model won’t need to be downloaded a second time.',
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      DelTree(Data, True, True, True);
end;
