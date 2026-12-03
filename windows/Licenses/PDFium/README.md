# PDFium licences

The `licenses/` folder and `LICENSE` (here `pdfium-binaries.txt`) from
pdfium-binaries' release `chromium/8152`, PDFium 159.0.8152.0, at
<https://github.com/bblanchon/pdfium-binaries/releases/tag/chromium%2F8152>.
They cover PDFium and the third-party code built into `pdfium.dll`. The
`bblanchon.PDFium.Win32` 159.0.8152 NuGet package that Barg uses carries the
same `pdfium.dll` (byte-identical for x64 and ARM64) but no licence files.
`Scripts/build-release.ps1` copies this folder into every release zip.

Update these files together with the package version.
