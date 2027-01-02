# Barg: development notes

Technical notes for working on Barg and its Python prototype. For what Barg is
and how to use it, see the [README](../README.md).

- **Barg** (`mac/`) is the native Mac app: a SwiftUI app (`mac/Barg`) on a
  Swift package with the whole pipeline (`mac/BargCore`).
- **Barg for Windows** (`windows/`) is the same app for Windows: WinUI 3 on
  .NET (`windows/Barg`), with the pipeline ported to C# (`windows/BargCore`).
- **pdf2epub** (`pdf2epub/`) is the Python prototype. It is the reference
  implementation and the test oracle for the app.
- `fixtures/` has synthetic test books and scorers; `tools/` has a small Swift
  helper the prototype uses for Apple Vision.

```
PDF ─► render pages (pypdfium2, 200 dpi)
    ─► Bina OCR: text lines + boxes, in right-to-left reading order
               (+ line boxes followed along long kashidas, cut lines re-joined)
    ─► spelling: unknown words → nearby known words, scored by the OCR model
    ─► layout: drop running headers/page numbers, find headings, title page,
               parts/chapters from «قسمت/بخش» and «فصل» labels, index pages,
               rebuild paragraphs (also across page breaks)
    ─► EPUB 3: lang="fa", dir="rtl", page-progression-direction="rtl",
               one file per chapter, nested table of contents, first page as cover
```

The apps can also have an online AI service propose corrections to the finished
text, if the reader asks for it: see [Fix with AI](#fix-with-ai-online-off-unless-chosen).

## Mac app: Barg

Barg («برگ», leaf or page) does what the prototype does in a native SwiftUI app.
You drop or open a PDF and see each page being read and spell-checked; you can
cancel at any point. The EPUB is saved next to the PDF and opens in Books.
You can also open a PDF with Barg from Finder or drop one on its Dock icon.

- **Requires** macOS 15 or later on Apple Silicon.
- **First run:** Barg explains what it will download (Bina 0.4 Microscopy in
  Core ML form, by Reza2kn, 19.5 MB, CC BY-NC 4.0) and downloads nothing until
  you accept the licence. It fetches the model from the author's
  [Core ML repository](https://huggingface.co/Reza2kn/Bina-0.4-Microscopy-CoreML)
  at a pinned commit (`8ec2dce`), checks every file's SHA-256, and keeps it in
  `~/Library/Application Support/Barg/Models`. Barg only downloads Core ML
  packages and the vocabulary, never Python code or pickles. The files are
  checked again at every launch. Settings can check them, show them in Finder
  or delete them, and Barg then asks again before downloading.
- **Spelling check** is on by default and can be turned off in Settings. The
  wordfreq Persian word list ships inside the app.

### Build and release

```bash
open mac/Barg.xcodeproj                      # Xcode 27; scheme "Barg"
(cd mac/BargCore && swift test)              # unit tests against the prototype's outputs
mac/Scripts/build-release.sh                 # signed, notarized zip in mac/build/
PUBLISH=1 mac/Scripts/build-release.sh       # the same, then a GitHub release v<version>
ADHOC=1 mac/Scripts/build-release.sh         # ad-hoc signed zip, for anyone without the team
```

**Releasing.** Every release has both apps at the same version, because installed
copies look for updates only in the latest release:

1. Bump `MARKETING_VERSION` in Xcode and `<Version>` in
   `windows/Barg/Barg.csproj` to the same version.
2. Write what's new in `releases/<version>.md`. The update windows and the
   release page show it.
3. Commit and push.
4. Build the Windows installer from that commit, on Windows, with
   `windows\Scripts\build-release.ps1`. Copy it to `windows/artifacts/` on the Mac.
5. Run `PUBLISH=1 mac/Scripts/build-release.sh`. It checks all of this first,
   and that the update key is there (see [Updates](#updates)). After notarization
   it tags `v<version>` on the current commit and publishes both apps, their
   SHA-256 values and both update feeds as a GitHub release, using the GitHub
   CLI (`gh`).

Signing uses Xcode's automatic signing with your Apple team, with hardened
runtime on. Ad-hoc builds have it off, because it refuses to load Sparkle's
framework when neither has a team. The team ID stays out of the repository. Set
it up once:

```bash
cp mac/Config/Signing.local.xcconfig.example mac/Config/Signing.local.xcconfig
# then replace YOUR_TEAM_ID (Xcode → Settings → Accounts) and YOUR_PROFILE in it
```

Without that file, or `BARG_TEAM_ID` in the environment, the project builds
ad hoc. The app is not sandboxed. A
sandboxed app could read the dropped PDF but not write the EPUB beside it,
and the model would move into a container that `barg-cli` can't share.

`build-release.sh` takes these steps:

1. `xcodebuild archive -allowProvisioningUpdates` (arm64).
2. `xcodebuild -exportArchive` with export options the script writes for your
   team (`method` developer-id, `signingStyle` automatic) signs it with the
   team's Developer ID certificate.
3. `notarytool submit --wait` sends it to Apple's notary service, and
   `stapler staple` attaches the ticket.
4. `spctl --assess` and `codesign --verify --deep --strict`, then a zip made
   with `ditto`.

This needs the team signed in under Xcode → Settings → Accounts, and a login for
the notary service: save one with `xcrun notarytool store-credentials` and name
it in `Signing.local.xcconfig` as `NOTARY_PROFILE`.

Verified end to end on 2026-12-31 with 0.4.0: Apple's notary service accepted the
app, Sparkle's helpers in it have the Developer ID signature and hardened
runtime too, and `spctl` accepts the unzipped, quarantined app as "Notarized
Developer ID". The ad-hoc build works too.

### Updates

Both apps use their platform's usual updater:
[Sparkle](https://sparkle-project.org) on the Mac and its Windows counterpart,
[WinSparkle](https://winsparkle.org), which runs the normal installer. Microsoft's own
way, App Installer, needs a signed MSIX package, and Barg for Windows isn't signed.

There is no server. Each GitHub release carries two feeds, made by
`mac/Scripts/make-appcasts.sh`, which installed copies read from
`https://github.com/sallar/barg/releases/latest/download/`: `appcast.xml` for
the Mac and `appcast-windows.xml` for Windows. A release without them, or
with only one app, stops updates until the next complete one. Pre-releases
aren't "latest", so nobody is offered them.

**The update key.** Both feeds' downloads are signed with one EdDSA key, and
installed copies refuse anything else. The private key is in the login keychain
of the Mac that releases, under the account `barg`; the public key is in
`mac/Barg/Info.plist` and `windows/Barg/Updates.cs`. **Keep a backup of the private key and
never change it.** Without it, installed copies on Windows could never update
again. Sparkle's tools are in `mac/build/SourcePackages/artifacts/sparkle/Sparkle/bin` after a build
with `build-release.sh`:

```bash
generate_keys --account barg              # makes the key, or prints the public one
generate_keys --account barg -x key.txt   # exports it, to keep in a password manager
generate_keys --account barg -f key.txt   # imports it on another Mac
```

Both apps ask on their second launch whether to check automatically, once a day.
The Mac's build number (`CURRENT_PROJECT_VERSION`) follows `MARKETING_VERSION`,
because Sparkle compares build numbers.

Checked on 2026-12-31 with test builds, a test key and local feeds, on a Mac
and a Windows 11 ARM64 VM: updating from one version to the next, notes, Settings and
reopening included; refusing a download whose signature doesn't match; on
Windows, a download through GitHub's redirect, and that an update can't close Barg
during a conversion (on the Mac, **Install and Relaunch** does). With the 0.4.0
builds: the installer updates 0.3.1 and reopens Barg, and the x64 build starts
under emulation. If the latest release has no feed, a check on the Mac says it
couldn't get the update information. On 2027-01-01 the released 0.4.0 updated itself
to the released 0.5.0 on the Windows VM. Not checked yet: the same on a Mac, an
update of the x64 build, and Sparkle's automatic installs.

### For testers

The notarized zip opens normally: unzip it, move `Barg.app` to Applications
and open it. Only an ad-hoc build (`ADHOC=1`) is blocked the first time:

1. Unzip `Barg-<version>-mac.zip` and move `Barg.app` to Applications.
2. Open it. macOS says it can't verify the app. Click **Done**.
3. Open **System Settings → Privacy & Security**, scroll to *Security*, and
   click **Open Anyway** next to "Barg was blocked". Confirm with your password,
   then click **Open**.

Since macOS 15, right-click → Open no longer skips this check, so step 3 is
needed. In Terminal, `xattr -dr com.apple.quarantine /Applications/Barg.app`
does the same.

The pipeline lives in a Swift package, `mac/BargCore`, which the app links to.
It has one file per stage of the prototype:

| Stage | Python | Swift |
|---|---|---|
| Page rendering, 200 dpi | `ocr.py` (PDFium) | `PageImage.swift` (CoreGraphics) |
| Line detection, both detectors, router | the model's `microscopy.py` | `LineDetection.swift`, `PageOCR.swift` |
| Ketab: line boxes, crops, reader, note numbers | `ketab.py`, `marks.py` (`_find_ketab`) | `KetabOCR.swift`, `KetabText.swift`, `KetabCoreML.swift` |
| `extend_left`, `merge_rows`, reading order | `ocr.py` | `ReadingOrder.swift` |
| Line crops, CTC decoding and scoring | the model's `microscopy.py`, `correct.py` | `LineReader.swift` |
| Visual → logical order, as printed | `bidi.py`, `ocr.as_printed` | `Bidi.swift`, `LineReader.swift` (`PrintedOrder`) |
| Stamps, seals and handwriting dropped | `correct.py` (`drop_junk`) | `SpellingCheck.swift` (`dropJunk`) |
| Superscript note markers | `marks.py` | `NoteMarkers.swift` |
| Latin lines re-read with Vision | `latin.py`, `tools/vision_ocr.swift` | `LatinLines.swift` (Vision called directly) |
| Spelling check | `correct.py` | `SpellingCheck.swift` |
| Layout, footnotes | `layout.py` | `Layout.swift`, `LayoutNotes.swift` |
| EPUB, footnote pop-ups | `epub.py` | `EPUBWriter.swift`, `ZipArchive.swift` |
| Plain text and Markdown (**Save As…**) | none | `TextExport.swift` |

The steps after OCR run in the prototype's order (`pipeline.py`): junk filter,
note markers, Latin lines, spelling check. Barg reads each line's
superscripts while the page image is still in memory, and merges them after
the junk filter. This gives the same result as the prototype's separate pass.

**Save As…** on the finished screen writes the book again as plain text or
Markdown, from the blocks the conversion already has, so nothing is read twice.
`TextExport.swift` and `windows/BargCore/TextExport.cs` must write the same
bytes: both test suites compare them with the same files, `<name>.txt` and
`<name>.md` in `mac/BargCore/Tests/BargCoreTests/Fixtures/`. The prototype and the
command-line tools don't have these formats. `export.layout.json` is made by
hand, with every kind of block and text that looks like Markdown; the others
come from the prototype's OCR fixtures.

- Blocks are in the EPUB's order, UTF-8 without a byte order mark, with LF line ends.
- **Plain text:** a note's number stays in the text as `[۱]`, and the note is
  `[۱] …` after the last block of its page.
- **Markdown:** CommonMark with footnotes. The title is `#` and headings have
  the EPUB's levels. Footnote ids have the page (`[^n12-3]`), because printed
  numbers start again on every page. A note that no marker links to is a plain
  paragraph, because Markdown readers leave out footnotes nothing links to.
  Anything else that would be formatting is escaped, web addresses too: GitHub
  links them by itself and would show the backslashes in them.

Detectors run on the GPU and the reader on the CPU, as the Core ML model card
recommends. Up to 8 pages are processed at once.

`barg-cli` runs the same pipeline from the command line, for comparing with
the prototype:

```bash
cd mac/BargCore && swift build -c release
.build/release/barg-cli install-model --accept-license
.build/release/barg-cli convert book.pdf -o book.epub --dump   # also writes .ocr/.layout/.corrections.json
.build/release/barg-cli layout prototype.ocr.json -o out.epub   # layout + EPUB from the prototype's OCR
.build/release/barg-cli clean prototype.ocr.json book.pdf -o out.json  # the clean-up steps on the prototype's OCR
.build/release/barg-cli ocr page.png                            # OCR JSON for one page image
```

### Barg against the prototype

Measured on an M4 Max, 2026-11-30.

| Input | Prototype | Barg |
|---|---|---|
| `scanned.pdf` | 0.04% CER, 9/9 paragraphs, 3/3 headings | 0.04% CER, 9/9, 3/3 |
| `scanned-hard.pdf` | 0.89% CER (1.01% without spelling), 9/9, 3/3 | 1.16% CER (1.20% without spelling), 9/9, 3/3 |
| 345-page book: time | 169 s (OCR 132 s, spelling 37 s) | **16 s** (OCR 10.4 s or 0.030 s/page, spelling 5.0 s) |
| 345-page book: structure | 2,149 paragraphs, 125 headings, 748 fixes | 2,137 paragraphs, 134 headings, 845 fixes |

With the real-book fixes from `main` (footnotes, markers, Latin lines, junk
filter), measured 2026-11-30:

| Input | Prototype | Barg |
|---|---|---|
| book1 (125 pages) | 90 notes, 48 linked, 519 paragraphs, 19 headings | 92 notes, 46 linked, 523 paragraphs, 18 headings; 16.9 s |
| book2 (120 pages) | 42 notes, 21 linked, 490 paragraphs, 20 headings | 43 notes, 22 linked, 497 paragraphs, 17 headings; 19.9 s |
| Gold pages (`fixtures/score_pages.py`) | body CER 0.70% relaxed, notes 2.80% | body CER 0.65% relaxed, notes 3.74% |

The gold-page figures above were measured against a reference with two year
ranges written in the wrong order; against the corrected reference the
prototype scores 1.07% before the as-printed fix and 0.88% after it.
| 345-page book | | 16.7 s (OCR 11.1 s, clean-up 5.4 s) |

Barg's gold-page score was computed on its own cleaned OCR, using the
prototype's layout, which is identical to Barg's.

Each stage was also checked on its own:

- **OCR on identical pixels.** On PDFium's page images, Barg's text differs from
  the prototype's by 0.05% of characters, from the FP16 reader. Line counts
  and boxes are the same. On `scanned-hard.pdf` without spelling, both score
  1.01% CER.
- **Rendering.** CoreGraphics and PDFium anti-alias edges differently. That is
  enough to flip the router, which keeps the reading with more confident text,
  on pages where the two detectors score nearly the same. Then a whole page
  reads slightly differently. This explains the CER gap on `scanned-hard.pdf`
  and the 2% text difference on the book. Mean line confidence is the same
  (0.960).
- **Layout and EPUB** are exact. From the prototype's cleaned OCR, Barg
  produces the same blocks and the same EPUB files, apart from the book ID
  and date. This holds for the two fixtures, the 345-page book and both real
  books, including every footnote and note link.
- **Clean-up steps.** On the prototype's OCR:
  - The junk filter drops exactly the same lines.
  - On identical page images, marker detection and the re-read match the
    prototype on all 145 lines tested.
  - On Barg's own renderings, the differences in markers (89 vs 94 on book1)
    and Latin lines (177 vs 181) come from rendering.
- **The router and layout.** On 20–35% of pages the two detectors score
  nearly the same. Rendering differences then make Barg and the prototype
  keep different detectors, in both directions, so line boxes differ in
  height by about 1.2×. Layout rules that measure heights and gaps can then
  decide differently. That is why book2 p11's text-size heading is found by
  the prototype but not by Barg.
- **Spelling check.** From the prototype's OCR of the book, Barg makes 748
  fixes, the same count as the prototype, and 691 of them are identical. The
  others are near the acceptance margin, where FP16 scores tip the decision.
- **EPUB structure.** Mimetype first and stored, container, manifest, spine
  (`page-progression-direction="rtl"`), well-formed XHTML, and every nav link
  and anchor were checked with a script. The EPUB has not yet been opened in
  Books or run through `epubcheck`.

## Windows app: Barg for Windows

The same app as on the Mac, with the same screens: model setup with the
licence, drop or open a PDF, page-by-page progress with Cancel (or Escape),
the finished book with its cover, contents and **Save As…** (plain text or
Markdown), and errors. It is native
Windows UI: WinUI 3 from the Windows App SDK, with Mica, the Windows 11 title
bar, light, dark and high-contrast themes, and keyboard access (Ctrl+O opens a
PDF).

- **Requires** Windows 10 1809 or later, x64 or ARM64, and the Microsoft
  Visual C++ Redistributable (Barg says so if it is missing). Tested only on
  Windows 11 ARM64 so far, with x64 running under emulation there.
- **Models:** the ONNX version of Bina 0.4 Microscopy from the author's main
  repository, pinned to commit `af1c776` (47 MB, including the optional 8-bit
  reader), and Ketab OCR (iw4p/ketab-ocr, Apache-2.0, pinned to `8a01638`, reader v11,
  28 MB). Neither needs the other's files.
- **First run:** the setup page shows both models as equal, selectable cards
  (side by side, stacked in a narrow window): name, a one-line summary and
  Download and License rows, with the same content, copy and order as the Mac
  app (authors are credited in About). It makes no
  comparative claims (those stay in this file). Bina is selected to start with,
  only because it came first. The button below names the selected model and
  its size ("Download Ketab (28.2 MB)"), with its licence tick beside it, as
  on the Mac: every download waits for the tick. Switching models clears it and
  nothing remembers it, so damaged files found at launch or a model removed in
  Settings ask again; a retry after a failure on the same page keeps it. A line
  says each can work better on different books and the other can be
  downloaded later in Settings. Settings
  keeps the picker, and a model that isn't on this PC has a Download button
  there that opens the same page with it selected. `barg-cli --reader ketab`
  picks Ketab on the command line. Every file is checked by SHA-256 and kept in
  `%LOCALAPPDATA%\Barg\Models`, shared with `barg-cli`. Only `.onnx` files and
  `vocab.json` are fetched.
- **Pipeline:** `windows/BargCore` is a file-by-file port of `mac/BargCore`.
  PDFium renders pages, ONNX Runtime runs the detectors and the full-precision
  reader on the CPU, and `Windows.Media.Ocr` re-reads Latin lines. Settings
  live in `%LOCALAPPDATA%\Barg\settings.json`.
- **No XAML pages.** The views are built in C# and the few theme styles are in
  `Styles.xaml`, loaded at run time, so the build has no XAML compiler step.
  The app itself still builds only on Windows (but see the quirks below for
  compiling and trying it from a Mac).

### Build, test and release

Use the .NET 10 SDK. On a Mac only `BargCore`, `BargCli` and the tests build;
the app needs Windows (the Windows App SDK's build tools are Windows-only).

```powershell
cd windows
dotnet test BargCore.Tests                               # oracle tests, on Windows and on a Mac
dotnet build Barg -c Release                             # the app (Windows)
dotnet run --project BargCli -c Release -- install-model --accept-license
dotnet run --project BargCli -c Release -- install-model --reader ketab   # the optional Ketab OCR
dotnet run --project BargCli -c Release -- convert book.pdf --dump   # same flags as the Mac's barg-cli, plus --reader
powershell -File Scripts\build-release.ps1               # artifacts\Barg-<version>-windows-setup.exe
```

`build-release.ps1` needs Inno Setup 7 (`winget install JRSoftware.InnoSetup.7`;
free under its zlib-style licence). It publishes x64 and ARM64 as
self-contained folders (.NET, the Windows App SDK, ONNX Runtime and PDFium
inside, with their licences in `Licenses\`), keeps only WinUI's `en-us` and
`fa-IR` language folders (the Windows App SDK has no setting for this, and
other languages fall back to English), and packs both into one installer,
`Installer\Barg.iss`, of about 111 MB. It is unsigned. The script uploads
nothing: the Mac's `PUBLISH=1` publishes the installer with the Mac app.

The installer:

- Installs the build that fits the PC, for the current user only, with no
  administrator prompt, in `%LOCALAPPDATA%\Programs\Barg`. It adds a Start menu
  shortcut, an optional desktop shortcut and an Add/Remove Programs entry
  under HKCU.
- Updates an earlier install: a newer installer finds it by its `AppId` and
  installs into the same folder, with one Add/Remove Programs entry showing
  the new version. **Never change the `AppId` in `Barg.iss`**, or the next
  installer will add a second Barg instead of updating the first. Before
  copying, it closes a running Barg through Restart Manager and clears the
  program folder, so no files of the old version are left behind. The model
  and settings in `%LOCALAPPDATA%\Barg` are outside it and stay. WinSparkle
  runs it with `/SILENT /SP- /relaunch=1`, which shows only its progress and
  opens Barg again afterwards.
- On uninstall, asks whether to remove `%LOCALAPPDATA%\Barg` (the model and
  settings). The default is No. A silent uninstall (`/VERYSILENT`) still asks;
  with `/SUPPRESSMSGBOXES` too it keeps them.
- Offers Microsoft's Visual C++ runtime only if it's missing or older than
  14.44, the toolset ONNX Runtime 1.32 was linked with. It downloads it from
  `aka.ms/vc14`, runs it only if Windows finds it validly signed by Microsoft,
  and Windows then asks for permission. Declining or a failed download still
  installs Barg. A silent install (`/VERYSILENT`) does the same unless given
  `/MERGETASKS="!vcruntime"`.
- `/arch=x64` installs the x64 build on an ARM64 PC, to test it under
  emulation.

The Visual C++ runtime isn't bundled. App-local copies of its DLLs may only
come from a licensed Visual Studio's `VC\Redist` folder, and Microsoft
recommends the central installer so the DLLs get security updates. Barg itself
still detects a missing runtime and links to Microsoft's download.

### For testers (Windows)

1. Run `Barg-<version>-windows-setup.exe`. Because it isn't signed, Windows
   SmartScreen may say "Windows protected your PC". Click **More info**, then
   **Run anyway**.
2. If the installer offers the Microsoft Visual C++ Runtime, keep it ticked.
   Windows asks for permission to install it.
3. Open Barg from the Start menu.

### Checked on Windows

On a Windows 11 ARM64 VM (build 26300, 4 cores, display at 175%), against the
prototype:

- **Tests:** all 44 pass, the same 22 on each target, on Windows and on the Mac.
- **Same output as the prototype:** identical OCR lines and boxes, layout and
  spelling fixes on the fixtures. scanned-hard scores 0.89% CER (1.01% without
  the spelling check), scanned 0.00%, digital 0.12%, digital-hard 0.08%, all
  with 9/9 paragraphs and 3/3 headings. The 8-bit reader scores 1.16%, so it
  stays off by default.
- **Release builds:** started with no .NET installed, both convert
  scanned-hard (5 pages) to the same EPUB. From launch to the saved EPUB:
  about 5–7 s for ARM64 and 12–13 s for x64 under emulation, including
  start-up and loading the model. OCR alone takes 0.35–1.4 s per page on this
  VM. An 81-page synthetic book takes about 38 s on ARM64. The install folder
  has the licences of everything it redistributes in `Licenses\`, PDFium's 19
  and Inno Setup's included.
- **The installer (0.2.1):** every page, in light and dark mode, with no
  administrator prompt. It
  installs the ARM64 build on ARM64, or the x64 build with `/arch=x64`, and
  each converts scanned-hard. It adds the Start menu and desktop shortcuts and
  the HKCU Add/Remove Programs entry. Installing over a running Barg closes it
  without a reboot, and switching architecture leaves no files of the other
  one. Upgrading from 0.2.0 (the published ARM64 app wrapped in a throwaway
  0.2.0 installer, left running) closed it and left one Add/Remove entry at
  0.2.1, a folder identical to the 0.2.1 build with none of 0.2.0's 89
  language folders, and the model; Barg then converted, and uninstalling
  left only the model. The uninstaller removes the program files, shortcuts and entry, and
  keeps the model when you answer No. Reinstalled, Barg opens straight to its
  drop page. Silent install and uninstall work the same, and the folder is
  removed even after installing over an earlier copy. The UI, Settings
  included, looks right with only the English and Persian language folders.
  Twice, the first conversion after installing took longer (23 s on ARM64,
  58 s for x64), for no clear reason; a third took 5.7 s, and later ones the
  times above.
- **Without the Visual C++ runtime:** the installer offers it, downloads
  Microsoft's 14.52 runtime and installs it once Windows' permission prompt is
  accepted, after which Barg converts (in the wizard and in a silent install).
  With the prompt declined, Barg still
  installs and shows its own message asking for the runtime, with no crash and
  no fallback to System32's ONNX Runtime.
- **Ketab OCR:** the tests, the Ketab oracle vectors and
  `scanned-hard.ketab.*` included, pass on Windows and on the Mac (32 per
  target, two of them opt-in). On Windows, with `BARG_TEST_PDF` set,
  `dotnet test BargCore.Tests --filter TestCategory=Model` converts
  scanned-hard with each model to the prototype's layout under a 3 GB memory
  guard. `barg-cli --reader ketab` gives the prototype's OCR text, line for
  line, and the same layout: 0.19% CER (0.25% relaxed), 9/9 paragraphs and
  3/3 headings, peaking at 488 MB. Bina on the same build: 0.89% (0.90%).
  In the app, Settings switches the model and the book converts with Ketab,
  scoring the same (checked before the setup page was redesigned; the new
  page's Ketab download was checked on its own). The installer's `Licenses\Apache-2.0.txt` was checked by reading
  `build-release.ps1` (and that the file is where it looks), not by building
  an installer.
- **Ketab's line boxes can differ from the prototype's by 1–2 px.** Given the
  same probability map, the C# box step gives the prototype's boxes exactly;
  the difference is the detector's input, shrunk by `OpenCvResize.Linear`.
  That follows OpenCV 4's 8-bit `INTER_LINEAR` formula (not checked against
  an OpenCV 4 build), but the prototype's OpenCV 5.1 rounds differently (±1 on about a sixth of the pixels), and
  OpenCV 5.1's rule wasn't pinned down. On scanned-hard this changes no text;
  line confidences differ in the third decimal (the reader's `INTER_AREA`
  upscale has the same cause). On a synthetic two-page book with four raised
  note numbers, a box 2 px taller put one number inside its line, so Barg
  found three where the prototype found four; the text and layout were still
  the same, because Ketab had also read that number glued to its word.
- **The app:** every screen in light and dark, switching theme while running,
  the model download, Ctrl+O, dropping a PDF from File Explorer, Open EPUB,
  Show in File Explorer, and the taskbar flash when a book finishes in the
  background.
- **Save As…:** both formats saved from the finished screen of a two-page
  synthetic book with footnotes, PDF names with dots in them, the dialog opening
  in the PDF's folder after saving in another, and the message when the file
  can't be replaced, which leaves the old file as it was.

Not checked yet: the download progress bar, Cancel during a conversion, high
contrast, an x64 PC, Windows 10, SmartScreen on the downloaded installer, a
Windows display language other than English (the UI
falls back to WinUI's English strings), and a failed or tampered Visual C++
download.

### Windows quirks worth knowing

- **ONNX Runtime from System32.** Windows 11 ships an old `onnxruntime.dll`
  (1.17) in System32. Without the Visual C++ runtime, Barg's own copy can't
  load and Windows falls back to that one. `OnnxRuntimeLibrary.cs` loads Barg's
  copy explicitly and explains the problem if it can't.
- **`Barg.pri` and `dotnet publish`.** Publishing an unpackaged WinUI app
  leaves out its resource index unless `EnableMsixTooling` is on. Without it
  the app exits at start with 0xC000027B.
- **Don't subclass WinUI controls in C#.** With no XAML pages there is no
  generated type information, so XAML can't apply the base control's style to
  a C# subclass, and the app crashes at start (also 0xC000027B).
- **Title bar.** The stock `TitleBar` reserves the caption buttons' width in
  physical pixels as if they were effective pixels, which pushed the settings
  button toward the middle at 175%. `MainWindow.FitCaptionButtons` corrects
  it. The caption buttons are set to tall so they match the control's 48 px
  height.
- **Display scale changed after sign-in.** If the scale changes after you sign
  in (a VM window resized, a monitor swapped), Windows draws caption buttons at
  a different scale from the app until you sign out and back in. On the test VM
  they then sat a few pixels above the title, in Notepad too.
- The new file picker labels its filter "All Files", but it does show only
  PDFs.
- **Running out of memory can end the app without an error.** Reading several
  pages at once takes a few GB: a 516-page scan with Bina peaked at 3.0 GB on
  ARM64 and 3.3 GB on x64 with 4 pages at once (0.9 GB with one), and Ketab at
  1.6 GB. With memory capped at 2 GB, Barg 0.3.0 failed differently from run to
  run: an error screen, or a crash inside .NET (0xC0000005 in `coreclr.dll`).
  `PageConcurrency.cs` therefore picks the number of pages from the free memory
  as well as the processors, when a conversion starts. `GlobalMemoryStatusEx`
  doesn't see a job object's limit, so to test this, occupy real memory; a job
  limit alone changes nothing.
- **Windows' OCR engine reads one line at a time.** Asked for a second line
  meanwhile, `OcrEngine.RecognizeAsync` fails with "Another RecognizeAsync
  operation is already running!". Up to 0.3.0 the pages shared one engine
  without taking turns, so a book with Latin text on several pages could fail
  after its pages were read, with either model. `LatinLinesTests` covers it, on
  Windows only.
- **Compiling the app on a Mac.** The C# compiles there, but two build steps
  run Windows programs. `dotnet publish Barg -r win-arm64 --self-contained
  -p:EnableMsixTooling=false -p:AppxGeneratePriEnabled=false
  -p:ManifestTool=<script>` gets past them, where the script stands in for
  `mt.exe` and writes the merged manifest. The result needs a `Barg.pri` before
  it starts: on Windows, run `makepri.exe new` (Windows SDK) over the Windows
  App SDK's own `.pri` files. Use it for trying changes in a VM, never for a
  release.
- **A `ContentDialog` takes the focus after `Opened`.** It gives it to the
  first control in its content, later than any focus set in `Opened`, and
  Return then presses that control. The confirmation in `FixViews.cs` hands the
  focus on to its main button the first time that control gets it.
- **A window gets one more layout pass after it closes**, when its `AppWindow`
  is null. Reading it there ended the app with 0xC000027B on every close, up to
  0.3.0.

## Setup (Python prototype)

```bash
python3 -m venv .venv
.venv/bin/pip install -r requirements.txt
.venv/bin/hf download Reza2kn/Bina-0.4-Microscopy --local-dir models/Bina-0.4-Microscopy
```

## Use

```bash
.venv/bin/python -m pdf2epub book.pdf                     # writes book.epub
.venv/bin/python -m pdf2epub book.pdf -o out.epub --author "..." --fast --dump-layout
```

- `--reader ketab`: read with [Ketab OCR](https://github.com/iw4p/ketab-ocr)
  (Apache-2.0) instead of Bina; see below. The first run downloads its two
  model files (28 MB) into `models/ketab-ocr/`.
- `--fast`: Bina only. One detector and the INT8 reader, about 2× faster with
  slightly more errors.
- `--dump-layout`: writes `out.layout.json` with every detected block, for
  debugging the layout rules.
- OCR results are cached next to the PDF (`.<name>.ocr-*.json`), so changing
  layout rules and re-running is instant.

## Reading models

Two reading models find and read the lines; everything after that (stamp
filter, footnote markers, Latin lines, spelling check, layout, EPUB) is the
same for both.

| | Bina 0.4 Microscopy (default) | Ketab OCR (`--reader ketab`) |
|---|---|---|
| Licence | CC BY-NC 4.0 (non-commercial) | Apache-2.0 |
| Lines found by | Bina's two detectors and router | PaddleOCR PP-OCRv5 detector, as exported by Ketab |
| Lines read by | Bina's CTC reader, 64 px | Ketab's CTC reader, 48 px, one line per run |
| Download | 20–47 MB | 28 MB (`models/v11.onnx`, `book/lines.onnx`, commit `8a01638`) |
| Code | the model's own `microscopy.py` (prototype) | `pdf2epub/ketab.py`, `reading_order` in `ocr.py` |
| Windows | `PageRecognizer.cs`, `LineReader.cs` | `KetabRecognizer.cs`, `KetabReader.cs` (with `KetabLines`) |

Both readers' output goes through `pdf2epub/bidi.py` (from Ketab OCR), which
turns the left-to-right reading into text that displays exactly as printed;
before it, Bina wrote number ranges such as «۱۳۲۰-۱۲۵۰» in the opposite
order.

Ketab-specific steps, each measured on real books:
- **Crop:** 0.3 line heights left and right, none above or below. Ketab's own
  0.1 above and below picked up strokes of neighbouring lines.
- **«هٔ»:** Ketab writes the printed «هٔ» as «ة», «ةٔ» or «هة» at the end of a
  word; 16 of 16 sampled cases were «هٔ», so `persian_he` rewrites them («ه»
  before a half-space).
- **One line per run:** Ketab's reading of a line changes slightly with what
  shares its batch, so each line is read alone and every port gets the same text.
- **Symbols that aren't text:** v11 writes U+E0F1 before a raised note number,
  which its author says to take out, and «ي» for a final ye printed with two
  dots, which Persian text spells «ی». Each port adds the first one's probability
  to CTC's blank and the second's to «ی» in the reader's output (`FOLDS`), so
  decoding, note placement and the spelling check's scores stay in step. The
  U+E0F1 marker isn't used to find notes yet.
- **Note markers:** Ketab usually reads a raised note number itself, glued to
  its word. Where it doesn't, the number is found on the image
  (`marks.find_superscripts`), read again with 0.15 line heights of room above
  the line, and placed by the reader's frame positions. A mark with no digits
  is dropped, and so are marks on pages with no numbered footnote. The number
  is written into the text, so links go by number, not by order.

Two layout changes came out of this and apply to both readers: a footnote line
can be recognised by its narrower letters as well as its box height (Ketab's
boxes grow with tall letters), and by a note that starts mid-line
(«…است. ۲. نام…»). A note number glued to the start of the next word
(«در خانه ۱ماند») is moved back to the word before it and linked.

Ketab's bidi step writes a footnote that starts with a Latin word as
«Euclid .۴ از…»; `ketab.tidy` puts the number first («۴. Euclid از…»).

Measured 2027-01-01 with Ketab's reader v11, Bina on 2026-12-09 (relaxed character error rate;
hand-checked pages in `eval/gold`, not in the repository):

| | Bina | Ketab |
|---|---:|---:|
| Two hand-checked real book pages | 0.88% | 0.14% |
| `scanned.pdf` / `scanned-hard.pdf` | 0.05% / 0.90% | 0.00% / 0.00% |
| Footnotes found / linked, two real books | 98/56, 66/32 | 120/98, 86/85 |
| 345-page typewriter book, time | 184 s | 127 s (v9) |

The first two rows are in-sample: Ketab's crop and «هٔ» rule were tuned on
those pages and fixtures. The blind comparisons and link samples below were made
with reader v7. On the rows above, v7 scored 0.42%, 0.00% / 0.25% and found /
linked 117/109 and 77/68 footnotes; v9 scored 0.37%, 0.00% / 0.20% and 114/100
and 72/65. v11 links other notes than v9 in the first book (14 lost, 12 gained),
mostly where the line's crop cuts the raised number; more room above helps that
book and costs the second one and the hand-checked pages, so the crop stayed. Two
blind comparisons of lines where the readers disagree, judged against the page without knowing which reader wrote which:
40 lines of the raw readers on the two real books favoured Ketab 21 to 2; 24
lines of the final output (spelling check on) on pages not used for tuning
favoured Ketab 11 to 2 on the two real books and 4 to 4 on the typewriter book.
Ketab's footnote links were checked against the page in two samples of 20:
20 of 20 right with the final rules, and 18 of 18 checkable before the last
change. Bina's links, sampled the same way, were right 12 times and wrong 4
(see Known gaps).
Ketab also finds headings set in the body text's size that Bina's evenly sized
line boxes hide. The spelling check's changes to Ketab's text were right
about 80% of the time in a 25-change sample, against about 95% for Bina's.

### Ketab in Barg for Mac

Settings has a reading-model picker, and the first-run screen asks people to
choose between the two models before anything is downloaded. Bina is
preselected. Each model has its own licence and install.

Ketab runs on **Core ML, on the CPU**, from its author's own Core ML files:
- the eight `coreml/v11-fixed/v11-*.mlpackage` packages (the reader, one per line width) and `coreml/v11_alphabet.json`;
- `coreml/book/lines.mlpackage` (the detector).

They are pinned to commit `8a01638` of `iw4p/ketab-ocr`, 28 MB. The reader
comes as one package per width (128 to 1600 px), so `KetabCoreML` loads all
eight and pads each line on the right to the next width. The author replaced the
single package that took several widths because it can make macOS 26 and 27 end
the whole app on some Macs. The eight weights files are identical, so
`ModelStore` downloads one and hard-links the others to it, in the compiled models too. Like the prototype with the ONNX reader,
it passes the line's own width (before the 16 blank columns) as `widths`, and
decodes only the frames over the line. The prototype runs the same v11 reader
from `models/v11.onnx`, and the shared Ketab fixtures are v11.

Installing a model deletes its older revisions, on both platforms. A new pin means
that people who use that model see the first-run screen once after the update, and
download it again.

Everything around the networks is `KetabOCR.swift`, behind a `KetabRuntime`
protocol.

**Choosing the runtime.** Measured 2026-12-09 on an M4 Max, 345-page book, 8
pages in flight, with our own v7 conversion (since removed):

| | Core ML (chosen) | ONNX Runtime 1.32 (C API, evaluated) |
|---|---:|---:|
| OCR time | 16.9 s | 35.5 s |
| CPU time | 170 s | 282 s |
| Peak memory | 1.03 GB | 1.21 GB (arena off; 1.47 GB on) |
| Adds to the app zip | nothing | 13.5 MB (Microsoft's Swift package is gone) |

Both gave the same text. Bina on the same book: 11.0 s, 0.61 GB.

**Fidelity of the port (v7, against the prototype):**
- On PDFium's page images Barg's Ketab matched the prototype to 0.039% of
  characters (365 of 369 lines identical). The note-marker image work matched
  on all 51 lines checked.
- `scanned-hard.pdf`: 0.04% strict CER (prototype 0.19%).
- The gold pages: 0.51% relaxed body CER and 2.80% notes (prototype 0.42% and
  3.74%).

**With the author's v11 files, against the prototype's v11 (2027-01-01):**
- 20 real-book and fixture pages, same images: 443 of 450 lines identical, 0.028%
  of characters differ.
- `scanned-hard.pdf` through Barg's own rendering: 0.00%.
- The gold pages: 0.77% strict / 0.19% relaxed body CER, 0.00% notes (prototype
  0.73% / 0.14% / 0.00%; Barg with v9 1.06% / 0.42% / 2.80%).
- 345-page book: 18.1 s OCR, about as fast as v9 (18.4 s then; 25.7 s in one run
  the same day), and 1.35 GB at peak (v9 1.08 GB).
- Run on macOS 27.2 only, not on 15 or 26. The packages have the same Core ML
  specification version as v9's (7, macOS 13).

**With the author's v9 files, against the prototype's v9:**
- `scanned-hard.pdf` on PDFium's page images: identical to the shared oracle
  (`scanned-hard.ketab.ocr.json`) after the spelling check, 41 of 41 lines;
  0.15% strict / 0.20% relaxed CER for both. Through Barg's own rendering:
  0.12% / 0.15%.
- 21 real-book and fixture pages, same images: 0.054% of characters differ
  (361 of 369 lines identical; v7 was 0.039%, 365 of 369).
  - 4 of the 8 lines have boxes 1–2 px apart (the detector's resize, below).
  - The other 4 come from padding. The ONNX reader's output depends a little
    on how far the image is padded, even with `widths` (logprobs move by up
    to about 1). The prototype pads to the longest line in the batch plus 16
    columns; the Core ML file has to pad to a fixed width. Padded to the same
    fixed widths, the ONNX reader gives Barg's text on all 351 lines whose
    boxes match.
- The gold pages: 1.06% strict / 0.42% relaxed body CER, 2.80% notes
  (prototype 0.84% / 0.37% / 2.80%). The difference is a few characters on
  book2 p11 from Barg's own rendering of the page.
- 345-page book: 18.4 s OCR (v7 with our own conversion: 16.9 s).

**Notes:**
- OpenCV's resize on Apple silicon goes through hardware backends. The reader
  crops use its NEON fixed-point arithmetic bit for bit. The detector's
  bilinear shrink differs by at most one grey level, which moves a few boxes
  by a pixel.
- Our own conversions crashed in Metal's graph compiler on the GPU on macOS
  27.2, so the CPU is used; the author reports identical results on the GPU
  for these two models. Not yet checked on macOS 15.

## Spelling check (offline, on by default)

After OCR, every word not in a Persian word list (wordfreq, plus words the book
itself uses often) is a suspect. The corrector tries the known words one edit
away from it: a dot, a letter lost in a kashida, an extra «س», or «ن» for «ئ».
Each candidate is scored by the **Bina line reader itself**: how likely the
line image is to say that. A candidate replaces the reading only if the image
supports it almost as well.

So the dictionary proposes and the page decides. Names, rare words and old
spellings stay as printed. Words that older books join («وانتقام», «راکشت»,
«ازسه») count as two known words, not as errors.

- `--dump-layout` also writes `book.corrections.json`, with every change.
- `--no-correct` turns the check off.

## Fix with AI (online, off unless chosen)

An optional step after a book is finished, in both apps. The reader picks an AI
service and uses their own key; the service proposes corrections to the OCR
text, and the page image decides which go in. None of the book's text is
sent before they press **Send Text and Fix** (testing a key sends one made-up
sentence), and never the page images or the PDF. The Python prototype doesn't
have it.

```
finished book ─► each page's text, lines numbered ─► the chosen service
              ◄─ a list of changes: line, old words, new words
              ─► drop malformed ones; score old and new against the line's image
                 with the model that read the book
              ─► supported: applied        not supported: listed as suggestions
              ─► layout and EPUB again from the corrected lines
```

- **A change must name whole words that are in its line exactly once.**
  Anything else is dropped without a message (`AIText.place`): models sometimes
  quote text that isn't there. So are changes that change nothing or that
  contain control, private-use or invisible characters. Digits and the Arabic
  forms of «ی» and «ک» match their Persian look-alikes.
- **Image check, margin 8.** A change passes if the line image finds the new
  wording at most 8 nats less likely than the old. It is the spelling check's
  method with its own setting (`imageMargin` in `ai-models.json`); the spelling
  check's 4 stays as it is. At 4, even perfect fixes would lose 46% of the
  real-word errors on Bina's text; at 8 they lose 26%. Without the check, 10%
  (Bina) to 20% (Ketab) of GPT-6 Luna's changes on the test pages are wrong;
  with it 2% and 4%. It also blocks some good ones (134 of 907 on Bina, 12 of
  287 on Ketab), which is why those are shown as suggestions and not thrown
  away. Don't call the suggestions wrong in the app: Barg just couldn't
  confirm them.
- **Everything saved comes from one review.** `AIReview` holds the OCR text as
  read plus the changes and whether each is applied. Undo, accept, Undo All and
  Put Back Fixes rebuild the lines from it, then the layout, the EPUB, and what
  Save As… writes as text and Markdown. Of two changes that overlap, only one
  is in the book: accepting one takes the other out.
- **Failures keep the finished pages.** Ten pages are asked about at once. A
  "slow down" answer halves that and pauses (for as long as the service asks,
  up to a minute). A page is tried 8 times then, and 4 times after other
  temporary problems. A wrong key, no credit, a reached limit or several failed
  pages in a row end the run. Pages that weren't checked are counted in the
  review, and Try Again sends only those.
- **A review is saved as it happens**, so closing Barg or a crash doesn't cost
  another run: see [Saved reviews](#saved-reviews).
- **Keys** are stored per service in the macOS Keychain and in Windows
  Credential Manager (`CredentialStore.cs`), on that computer only. They never
  go into the preferences, `settings.json`, logs or error messages.

| | Mac | Windows |
|---|---|---|
| Services, prompt, prices, results | `BargCore/…/Resources/ai-models.json` | the same file, embedded at build time |
| Estimates | `AIModels.swift` | `AIModels.cs` |
| Requests, answers, errors | `AIService.swift` | `AIService.cs` |
| Checking and placing changes, review | `AIChanges.swift` | `AIChanges.cs` |
| Pages at once, retries | `AIFixer.swift` | `AIFixer.cs` |
| Saving and continuing a review | `SavedReview.swift` | `SavedReview.cs` |
| Choosing a service | `AIServiceView.swift`, `AISetup.swift` | `AIServiceDialog.cs`, `AISetup.cs` |
| Confirmation, progress, review | `FixView.swift` | `FixViews.cs` |

Both apps' tests read `Fixtures/ai.json` and `Fixtures/review.jsonl`, so a rule
changed in one app fails in the other until it follows. They use made-up
answers in each service's format and never call a service.

### Saved reviews

Each book has one file, in `~/Library/Application Support/Barg/Reviews/` or
`%LOCALAPPDATA%\Barg\Reviews\`, in the same format. It holds the book's text,
so it stays on that computer, and it never holds a key. The start screen lists
the files under **AI Reviews** until the reader removes them, and opening the
same PDF again offers to continue.

The file is JSON Lines and only ever added to, one line at a time, each flushed
to disk:

```
{"book":{…}}                      the PDF and EPUB, and the PDF's size and hash
{"pages":[…],"corrections":[…]}   the text as read, before any AI change
{"run":{"model":…,"startsOver":…}}
{"page":4,"changes":[…],"cost":…} one line per checked page
{"cost":…}                        paid for, but no page came of it
{"applied":[…]}                   the changes in the book after each decision
{"isInBook":true}                 the EPUB matches
{"pdf":…,"epub":…}                the files were moved
```

- **A crash is the same as Stop.** The pages that are in the file are kept, and
  the others count as not checked, so **Check Them…** sends only those. What is
  lost is at most ten pages: answers still waiting for their image check count
  towards the ten pages at once, so a slow computer doesn't build up a queue of
  paid but unsaved pages.
- **Convert Again keeps the old review.** Fixing the new EPUB with AI starts a
  second one, and opening the PDF offers the one worked on last.
- **Continuing sends nothing.** It reads the file, and writes the EPUB again only
  if the last line about it isn't `isInBook` or the EPUB is gone.
- **Run Again replaces a review only when its first page is done**, so a run that
  fails at once doesn't cost the reader the old one.
- A line that was cut off or isn't known is skipped. A file that can't be read,
  or has a newer `version`, is left alone and not listed. Raise `version` only
  for a change that older apps would read wrongly.

### Where the numbers come from

From a test on 2 January 2027, run with the Python prototype:

- **Test pages:** 35 simulated scans in four print styles, of Persian Wikipedia
  text whose exact wording is known, each read by Bina and by Ketab. All the
  figures in the app come from these, with the image check at 8.
- **Real pages:** 12 pages from three scanned books, as a check, with GPT-6
  Luna and Claude Sonnet 5.6 only. The check blocked 14 of Luna's 15 wrong or
  doubtful changes in the part that was judged, and 8 of its 76 good ones. The
  judge was an AI model looking at the page images, not a person.

| Service and model | Effort | Misread words fixed (Bina / Ketab) | Changes that are right | Seconds per page | 300 pages |
|---|---|---:|---:|---:|---:|
| GPT-6 Luna (suggested) | medium | 56% / 49% | 98% / 96% | 12.2 / 7.2 | $0.56 / $0.34 |
| Claude Sonnet 5.6 | medium | 63% / 59% | 99% / 98% | 8.9 / 5.5 | $5.72 / $3.32 |
| Claude Haiku 5.5 | high | 46% / 41% | 98% / 96% | 22.0 / 11.5 | $0.94 / $0.53 |
| Gemini 3.5 Flash-Lite | medium | not tested | | | |

- **Misread words fixed** is the share of real words read as other real words
  (582 on Bina's pages, 131 on Ketab's, after the spelling check) that were put
  right. Words run together or cut in two aren't in it.
- **Changes that are right** is the share of applied changes that move the text
  towards the true text.
- **Cost** is the measured tokens per page and per character (`tokens`) times
  the list price on `pricesChecked`. Output depends on the reading model,
  because a text with more mistakes takes more thinking. On the 12 real pages
  the actual cost was 0.45 to 2.58 times the estimate, so the app calls it an
  estimate, rounds it, and shows the actual cost from the tokens the service
  reports afterwards.
- **Time** is the measured median for one page divided by ten pages at once. The
  image check isn't included.
- For an open book the app uses that book's text length and the model that read
  it. In Settings it shows 300 pages of 1,712 characters, the test pages'
  average, as a range over both reading models, so that it doesn't compare
  them. Keep it that way in the app; the comparison belongs here.

Limits of the test: margin 8 was chosen on the same pages it was measured on,
the models may know Wikipedia's text, and Haiku wasn't tried on real pages.
GPT-6.2 Sol and Claude Opus 5.6 did somewhat better on Bina's text at about 9
and 23 times Luna's cost, and are left out. Local models were worse: Gemma 4
12B made the text worse without the image check.

### Adding a model or a service

1. **A model of a service that's there:** add it under `models` in
   `ai-models.json`, with its prices, and set `pricesChecked` after comparing
   *every* price with the providers' pages. Without `measured` and `tokens` the
   app says "Not tested yet" and shows only the price. Never fill those in from
   anything but a run like the one above, with this prompt and margin.
2. **A new service:** add a provider with its key and billing pages, and a
   `dataPolicy` that says only what its own documents say, linked in
   `policyPages`. Then add its request and answer format to `AIService.swift`
   and `AIService.cs`, and its cases to `Fixtures/ai.json`. Many services
   already work as **Other Service**, which speaks OpenAI's
   `/chat/completions` and needs no code.
3. **The prompt or the margin:** the measured figures belong to the ones in the
   file. Changing either means testing again.

### What was checked

One real run, on 2 January 2027: the Mac app's code sent a generated 30-page
book to OpenAI (GPT-6 Luna). All 31 requests succeeded in 46 seconds, and it
cost $0.066 against an estimate of $0.06. Everything else was with a stand-in
service on this computer and generated books:

- **Mac:** the tests (52 in 5 suites), and in the app: choosing a service,
  confirming, progress, stopping, reviewing, accepting, undoing one and all,
  putting fixes back, trying again after failed pages, a wrong key, and the
  corrected text in the saved EPUB, in light and dark.
- **Windows 11 ARM64 (VM):** the tests (87 on the Windows target: 85 passed, and
  the two that read the synthetic book were skipped as it wasn't there),
  and in the app the same steps except stopping and putting fixes back, plus no
  credit, rate limits, removing a key, the smallest window, and Save As… plain
  text with the fixes in it. The book was read with Bina.
- **Saved reviews, both apps:** ended in the middle of a 30-page run, both by
  force and by closing the app normally, then opened again, continued, and the
  rest checked. Each time the saved pages were all kept, the next run sent only
  the missing pages, and continuing sent nothing. Ten requests were unfinished
  each time; the Mac app was ended by force only before waiting pages counted
  towards the ten, and had 11. Also
  undone changes after a restart, the question when the same PDF is opened, a
  missing PDF, removing a review, the smallest window, and dark mode.
- **Not checked:** the Mac app's button for removing a key, Anthropic or Gemini
  from these apps, any real service from the Windows app (the request formats
  follow the providers' documents), a full disk while a review is saved, Windows on
  x64 or Windows 10, Ketab with this feature in the Windows app, high contrast,
  screen readers, and a Windows build made by `build-release.ps1` or CI.

## Test fixtures and scoring

`fixtures/book.txt` is a short original Persian text with two chapters.
`make_fixture.py` typesets it as an A5 book with headers and page numbers
(headless Chrome), then makes a simulated scan of it.

```bash
.venv/bin/python fixtures/make_fixture.py
.venv/bin/python -m pdf2epub fixtures/out/scanned-hard.pdf -o fixtures/out/hard.epub
.venv/bin/python fixtures/score.py fixtures/out/hard.epub fixtures/out/truth.json
```

Results on an M4 Max (2026-11-30):

| Input | CER | Paragraphs | Headings | Time |
|---|---:|---:|---:|---:|
| `scanned.pdf`: clean 200 dpi scan | 0.04% | 9/9 | 3/3 | 1.0 s / 5 pages |
| `scanned-hard.pdf`: Amiri font, 11pt, rotated, noisy, JPEG, 150 dpi | 0.89% (1.01% with `--no-correct`) | 9/9 | 3/3 | 1.2 s / 4 pages |
| `scanned-hard.pdf` with `--fast` | 1.43% (before the spelling check) | 9/9 | 3/3 | 0.4 s / 4 pages |

These are synthetic pages with clean, modern layout.

**Larger model tried: Bina 0.4 Rizeh (71M).** On the fixtures it reached
0.00% and 0.66% CER, against Microscopy's 0.04% and 1.01%. The cost:

- about 60 s per page on an M4 Max CPU, against 0.2 s;
- no Apple-GPU support;
- a pinned PyTorch/Surya stack with pickled helper models;
- licences that add Surya's commercial limits.

Dropped in favour of Microscopy plus the offline spelling check above.

**A real book.** A 345-page, 1980-era typewriter-set scan was used for
testing. It has bilevel images, letter-spaced type, long kashidas and
calligraphic headings, and it is not included in this repo.

- **Speed:** 345 pages took 132 s on the CPU (0.38 s per page).
- **Structure:** 1,145 body paragraphs over pages 3–299, about 4 per page.
  Only about 6% don't end on a sentence. The table of contents correctly
  showed 4 parts, their chapters and sections.
- **Spelling check:** 748 words corrected in 37 s. In a random sample of 50,
  about 47 were clearly right (fixes such as شعطیل→تعطیل, فرماشدار→فرماندار
  and البتسه→البته). The rest were harmless or debatable.
- **OCR:** good enough to read comfortably, with roughly one or two slips per
  paragraph. There's no ground truth, so no CER figure.
  - The old «ئ» spelling is read as «ن» or «ش» (طلائی → طلانی).
  - Some kashida stretches are read as an extra «س» (است → اسست).

## Known gaps

These apply to the Mac app too.

- Single-column body text only. No tables, images or poetry (two-column
  hemistich) layout. A date | event chronology comes out as a column of dates
  followed by a column of events.
- Words the print itself glues together (tight justified lines with no
  space) stay glued.
- With Bina, about half of all footnotes are linked to their marker, and a
  marker is linked to the page's next note in order, so one lost or extra
  marker shifts the page's later links (4 wrong of 16 checkable in a sample).
  Ketab reads the printed number and links by it (about 90% linked). Unlinked
  notes are kept as plain notes after their page's text.
- A footnote number written as a separate word («بخوانم ۱ وقتی») is not
  linked: it can't be told from a real number.
- The spelling check's changes to Ketab's text are right about 80% of the
  time (about 95% for Bina's); its errors are mostly short words that lose or
  change their last letter.
- The spelling check only fixes words one edit away from a known word, and
  wordfreq's Persian list is small (about 31,000 words). Real-word errors,
  where one valid word is misread as another, are not caught.
- Headings set bold at text size are found only from the space around them.
- Layout thresholds are at the top of `pdf2epub/layout.py`.
- Always OCRs, even when the PDF has a text layer. Persian text layers are
  often unusable: reversed order or presentation-form glyphs.

## License

This repository's code is MIT ([LICENSE](../LICENSE)). The model is
**CC BY-NC 4.0: non-commercial use only**. See [NOTICE.md](../NOTICE.md) for
the model attribution, an open question about its OCRia-nano-1 lineage, and
dependency licences.
