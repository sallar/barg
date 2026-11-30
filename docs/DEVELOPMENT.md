# Barg: development notes

Technical notes for working on Barg and its Python prototype. For what Barg is
and how to use it, see the [README](../README.md).

- **Barg** (`mac/`) is the native Mac app: a SwiftUI app (`mac/Barg`) on a
  Swift package with the whole pipeline (`mac/BargCore`).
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

1. Unzip `Barg-0.1.0.zip` and move `Barg.app` to Applications.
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
