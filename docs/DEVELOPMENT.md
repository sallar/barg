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

**Releasing:** bump `MARKETING_VERSION` in Xcode, commit and push, then run
`PUBLISH=1 mac/Scripts/build-release.sh`. It checks first that the tree is
clean, the commit is pushed and the version tag is new. After notarization
it tags `v<version>` on the current commit and publishes the zip, its
SHA-256 and install notes as a GitHub release, using the GitHub CLI (`gh`).

Signing uses Xcode's automatic signing with your Apple team, with hardened
runtime on. The team ID stays out of the repository. Set it up once:

```bash
cp mac/Config/Signing.local.xcconfig.example mac/Config/Signing.local.xcconfig
# then replace YOUR_TEAM_ID in it (Xcode → Settings → Accounts)
```

Without that file, or `BARG_TEAM_ID` in the environment, the project builds
ad hoc. The app is not sandboxed. A
sandboxed app could read the dropped PDF but not write the EPUB beside it,
and the model would move into a container that `barg-cli` can't share.

`build-release.sh` takes these steps:

1. `xcodebuild archive -allowProvisioningUpdates` (arm64).
2. `xcodebuild -exportArchive` with export options the script writes for your
   team (`method` developer-id, `signingStyle` automatic, `destination` upload).
   Xcode signs with the team's cloud-managed Developer ID certificate and
   sends the app to Apple's notary service through the Xcode account, so no
   app-specific password is needed.
3. `xcodebuild -exportNotarizedApp`, retried every 30 s until notarization
   finishes, gives the stapled app.
4. `stapler validate`, `spctl --assess` and `codesign --verify --deep --strict`,
   then a zip made with `ditto`.

This needs the team signed in under Xcode → Settings → Accounts, as Account
Holder or as an Admin with access to cloud-managed Developer ID certificates.

Verified end to end on 2026-11-30. The script produced `Barg-0.1.0.zip`
(arm64, hardened runtime), signed with the team's Developer ID Application
certificate. Notarization was ready on the first retry. `stapler validate`
and `codesign --verify --deep --strict` pass. Unzipped and marked as
downloaded (quarantined), the app is accepted by `spctl` as "Notarized
Developer ID". The ad-hoc build works too.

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
| `extend_left`, `merge_rows`, reading order | `ocr.py` | `ReadingOrder.swift` |
| Line crops, CTC decoding and scoring | the model's `microscopy.py`, `correct.py` | `LineReader.swift` |
| Visual → logical order | the model's `bina_rtl.py` | `VisualOrder.swift` |
| Stamps, seals and handwriting dropped | `correct.py` (`drop_junk`) | `SpellingCheck.swift` (`dropJunk`) |
| Superscript note markers | `marks.py` | `NoteMarkers.swift` |
| Latin lines re-read with Vision | `latin.py`, `tools/vision_ocr.swift` | `LatinLines.swift` (Vision called directly) |
| Spelling check | `correct.py` | `SpellingCheck.swift` |
| Layout, footnotes | `layout.py` | `Layout.swift`, `LayoutNotes.swift` |
| EPUB, footnote pop-ups | `epub.py` | `EPUBWriter.swift`, `ZipArchive.swift` |

The steps after OCR run in the prototype's order (`pipeline.py`): junk filter,
note markers, Latin lines, spelling check. Barg reads each line's
superscripts while the page image is still in memory, and merges them after
the junk filter. This gives the same result as the prototype's separate pass.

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
the finished book with its cover and contents, and errors. It is native
Windows UI: WinUI 3 from the Windows App SDK, with Mica, the Windows 11 title
bar, light, dark and high-contrast themes, and keyboard access (Ctrl+O opens a
PDF).

- **Requires** Windows 10 1809 or later, x64 or ARM64, and the Microsoft
  Visual C++ Redistributable (Barg says so if it is missing). Tested only on
  Windows 11 ARM64 so far, with x64 running under emulation there.
- **Model:** the ONNX version of Bina 0.4 Microscopy from the author's main
  repository, pinned to commit `af1c776` (47 MB, including the optional 8-bit
  reader). Every file is checked by SHA-256 and kept in
  `%LOCALAPPDATA%\Barg\Models`, shared with `barg-cli`. Only `.onnx` files and
  `vocab.json` are fetched.
- **Pipeline:** `windows/BargCore` is a file-by-file port of `mac/BargCore`.
  PDFium renders pages, ONNX Runtime runs the detectors and the full-precision
  reader on the CPU, and `Windows.Media.Ocr` re-reads Latin lines. Settings
  live in `%LOCALAPPDATA%\Barg\settings.json`.
- **No XAML pages.** The views are built in C# and the few theme styles are in
  `Styles.xaml`, loaded at run time, so the build has no XAML compiler step.
  The app itself still builds only on Windows.

### Build, test and release

Use the .NET 10 SDK. On a Mac only `BargCore`, `BargCli` and the tests build;
the app needs Windows (the Windows App SDK's build tools are Windows-only).

```powershell
cd windows
dotnet test BargCore.Tests                               # oracle tests, on Windows and on a Mac
dotnet build Barg -c Release                             # the app (Windows)
dotnet run --project BargCli -c Release -- install-model --accept-license
dotnet run --project BargCli -c Release -- convert book.pdf --dump   # same flags as the Mac's barg-cli
powershell -File Scripts\build-release.ps1               # artifacts\Barg-<version>-windows-setup.exe
```

`build-release.ps1` needs Inno Setup 7 (`winget install JRSoftware.InnoSetup.7`;
free under its zlib-style licence). It publishes x64 and ARM64 as
self-contained folders (.NET, the Windows App SDK, ONNX Runtime and PDFium
inside, with their licences in `Licenses\`), keeps only WinUI's `en-us` and
`fa-IR` language folders (the Windows App SDK has no setting for this, and
other languages fall back to English), and packs both into one installer,
`Installer\Barg.iss`, of about 111 MB. It is unsigned and is never uploaded
anywhere; the `PUBLISH=1` release flow is the Mac's only.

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
  and settings in `%LOCALAPPDATA%\Barg` are outside it and stay. Barg doesn't
  check for updates itself; people get a new version by running its
  installer.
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
- **The app:** every screen in light and dark, switching theme while running,
  the model download, Ctrl+O, dropping a PDF from File Explorer, Open EPUB,
  Show in File Explorer, and the taskbar flash when a book finishes in the
  background.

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

- `--fast`: one detector and the INT8 reader, about 2× faster with slightly
  more errors.
- `--dump-layout`: writes `out.layout.json` with every detected block, for
  debugging the layout rules.
- OCR results are cached next to the PDF (`.<name>.ocr-*.json`), so changing
  layout rules and re-running is instant.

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
- About half of all footnotes are linked to their marker; the rest are kept as
  plain notes after their page's text.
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
