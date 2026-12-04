# Builds Barg for testers on Windows: windows/artifacts/Barg-<version>-win-<arch>.zip
#
#   powershell -File windows\Scripts\build-release.ps1            # x64 and ARM64
#   powershell -File windows\Scripts\build-release.ps1 -Arch arm64
#
# Each zip is a portable, self-contained folder (.NET, the Windows App SDK, ONNX Runtime,
# PDFium): unzip anywhere and run Barg.exe. Unsigned, so SmartScreen asks once (see README).
# It still needs the Microsoft Visual C++ Redistributable, which Barg asks for if it's missing.
param([ValidateSet("x64", "arm64")] [string[]] $Arch = @("x64", "arm64"))
$ErrorActionPreference = "Stop"
Set-Location (Join-Path $PSScriptRoot "..")

$version = (dotnet msbuild Barg\Barg.csproj -getProperty:Version).Trim()
New-Item -ItemType Directory -Force artifacts | Out-Null
$packages = (dotnet nuget locals global-packages --list) -replace "^global-packages: ", ""
foreach ($a in $Arch) {
    $out = "artifacts\Barg-$version-win-$a"
    Remove-Item -Recurse -Force $out, "$out.zip" -ErrorAction SilentlyContinue
    # ReadyToRun: compiled ahead of time, so the window opens without waiting for the JIT.
    dotnet publish Barg -c Release -r "win-$a" --self-contained -p:PublishReadyToRun=true -o $out
    if ($LASTEXITCODE -ne 0) { throw "publish for $a failed" }
    # Debug symbols and an import library (ONNX Runtime's 21 MB Azure provider .lib) that nothing loads.
    Get-ChildItem $out -Recurse -Include *.pdb, *.lib | Remove-Item
    # The licences of what the zip redistributes, beside Barg's own.
    New-Item -ItemType Directory "$out\Licenses" | Out-Null
    Copy-Item ..\LICENSE "$out\Licenses\Barg-LICENSE.txt"
    Copy-Item ..\NOTICE.md "$out\Licenses\NOTICE.md"
    # PDFium's NuGet package has no licence files; these come from the matching pdfium-binaries release.
    New-Item -ItemType Directory "$out\Licenses\PDFium" | Out-Null
    Copy-Item Licenses\PDFium\* "$out\Licenses\PDFium" -Exclude README.md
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
    # Windows' tar, not Compress-Archive or ZipFile: in Windows PowerShell both write "\" in entry
    # names, which breaks the zip standard and other unzippers.
    tar.exe -a -c -f "$out.zip" -C $out @(Get-ChildItem $out -Name)
    if ($LASTEXITCODE -ne 0) { throw "zipping $a failed" }
    "{0}  {1:N1} MB" -f "$out.zip", ((Get-Item "$out.zip").Length / 1MB)
}
