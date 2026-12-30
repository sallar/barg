# Builds Barg's Windows installer: windows/artifacts/Barg-<version>-windows-setup.exe
#
#   powershell -File windows\Scripts\build-release.ps1
#
# Publishes the app for x64 and ARM64 as self-contained folders (.NET, the Windows App SDK,
# ONNX Runtime, PDFium), then packs both into one installer with Inno Setup 7
# (Installer\Barg.iss), which installs the build that fits the PC. Unsigned, so SmartScreen
# asks once (see README). Never uploads anything.
#
# Needs Inno Setup 7: winget install JRSoftware.InnoSetup.7
$ErrorActionPreference = "Stop"
Set-Location (Join-Path $PSScriptRoot "..")

$iscc = @(
    (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source,
    "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 7\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe") | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 7 not found: winget install JRSoftware.InnoSetup.7" }

$version = (dotnet msbuild Barg\Barg.csproj -getProperty:Version).Trim()
New-Item -ItemType Directory -Force artifacts | Out-Null
$packages = (dotnet nuget locals global-packages --list) -replace "^global-packages: ", ""
foreach ($a in @("x64", "arm64")) {
    $out = "artifacts\Barg-$version-win-$a"
    Remove-Item -Recurse -Force $out -ErrorAction SilentlyContinue
    # ReadyToRun: compiled ahead of time, so the window opens without waiting for the JIT.
    dotnet publish Barg -c Release -r "win-$a" --self-contained -p:PublishReadyToRun=true -o $out
    if ($LASTEXITCODE -ne 0) { throw "publish for $a failed" }
    # Debug symbols and an import library (ONNX Runtime's 21 MB Azure provider .lib) that nothing loads.
    Get-ChildItem $out -Recurse -Include *.pdb, *.lib | Remove-Item
    # WinUI's translations of its own controls come in about 90 language folders. Barg's UI is
    # English, so keep English and Persian. Windows falls back to en-us for the others.
    Get-ChildItem $out -Directory | Where-Object {
        $_.Name -notin @("en-us", "fa-IR") -and -not (Get-ChildItem $_.FullName -Recurse -File | Where-Object Extension -ne ".mui")
    } | Remove-Item -Recurse
    # The licences of what the installer redistributes, beside Barg's own.
    New-Item -ItemType Directory "$out\Licenses" | Out-Null
    Copy-Item ..\LICENSE "$out\Licenses\Barg-LICENSE.txt"
    Copy-Item ..\NOTICE.md "$out\Licenses\NOTICE.md"
    # Apache-2.0: BargCore's port of Ketab OCR's bidi.py and Ketab line preparation (the Ketab model itself is downloaded).
    Copy-Item ..\licenses\Apache-2.0.txt "$out\Licenses\Apache-2.0.txt"
    # PDFium's NuGet package has no licence files; these come from the matching pdfium-binaries release.
    New-Item -ItemType Directory "$out\Licenses\PDFium" | Out-Null
    Copy-Item Licenses\PDFium\* "$out\Licenses\PDFium" -Exclude README.md
    # WinSparkle and the code built into its DLL.
    Copy-Item -Recurse Licenses\WinSparkle "$out\Licenses\WinSparkle"
    foreach ($file in @(
            @("microsoft.netcore.app.runtime.win-$a", "LICENSE.TXT", "DotNet-LICENSE.txt"),
            @("microsoft.netcore.app.runtime.win-$a", "THIRD-PARTY-NOTICES.TXT", "DotNet-ThirdPartyNotices.txt"),
            @("microsoft.ml.onnxruntime", "LICENSE", "ONNXRuntime-LICENSE.txt"),
            @("microsoft.ml.onnxruntime", "ThirdPartyNotices.txt", "ONNXRuntime-ThirdPartyNotices.txt"),
            @("microsoft.windowsappsdk.winui", "license.txt", "WindowsAppSDK-LICENSE.txt"),
            @("microsoft.windowsappsdk.winui", "NOTICE.txt", "WindowsAppSDK-NOTICE.txt"))) {
        $package = Get-ChildItem (Join-Path $packages $file[0]) -Directory | Sort-Object { [version]$_.Name } | Select-Object -Last 1
        Copy-Item (Join-Path $package.FullName $file[1]) "$out\Licenses\$($file[2])"
    }
    # The uninstaller is Inno Setup's.
    Copy-Item (Join-Path (Split-Path $iscc) "license.txt") "$out\Licenses\InnoSetup-LICENSE.txt"
}

$setup = "artifacts\Barg-$version-windows-setup.exe"
Remove-Item -Force $setup -ErrorAction SilentlyContinue
& $iscc /Q "/DAppVersion=$version" Installer\Barg.iss
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed" }
"{0}  {1:N1} MB" -f $setup, ((Get-Item $setup).Length / 1MB)
