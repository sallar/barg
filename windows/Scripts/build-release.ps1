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
foreach ($a in $Arch) {
    $out = "artifacts\Barg-$version-win-$a"
    Remove-Item -Recurse -Force $out, "$out.zip" -ErrorAction SilentlyContinue
    # ReadyToRun: compiled ahead of time, so the window opens without waiting for the JIT.
    dotnet publish Barg -c Release -r "win-$a" --self-contained -p:PublishReadyToRun=true -o $out
    if ($LASTEXITCODE -ne 0) { throw "publish for $a failed" }
    # Debug symbols and an import library (ONNX Runtime's 21 MB Azure provider .lib) that nothing loads.
    Get-ChildItem $out -Recurse -Include *.pdb, *.lib | Remove-Item
    Compress-Archive -Path "$out\*" -DestinationPath "$out.zip"
    "{0}  {1:N1} MB" -f "$out.zip", ((Get-Item "$out.zip").Length / 1MB)
}
