# Third-party notices

This repository's own code (`pdf2epub/`, `fixtures/`, `mac/`, `windows/`) is MIT-licensed
(see [LICENSE](LICENSE)) and contains no weights from the projects below.

- The Python prototype loads the model from `models/`, which you download
  yourself from the author's repository and which is not part of this
  repository.
- The Mac app, Barg, downloads the Core ML model from the author's repository
  after the user accepts its licence. The model is never bundled with the app.
- The Windows app, also called Barg, downloads the ONNX model from the
  author's repository after the user accepts its licence. The model is never
  bundled with the app either.
- Both apps bundle one data file, the wordfreq Persian word list (see below).

## Bina 0.4 Microscopy (OCR model)

- **Author:** Reza2kn
- **Source:** <https://huggingface.co/Reza2kn/Bina-0.4-Microscopy>
- **License:** [Creative Commons Attribution-NonCommercial 4.0 International (CC BY-NC 4.0)](https://creativecommons.org/licenses/by-nc/4.0/)
- **Used:** unmodified (`microscopy.py`, `bina_rtl.py`, `det_main.onnx`,
  `det_print.onnx`, `reader.onnx`, `reader.int8.onnx`, `vocab.json`).
- **Training data:** `Reza2kn/persian-handwriting-pages-3.69m`,
  `Reza2kn/persian-printed-ocr-3.5m` (non-commercial, per the model card).

### Core ML version (used by the Mac app)

- **Source:** <https://huggingface.co/Reza2kn/Bina-0.4-Microscopy-CoreML>,
  pinned to commit `8ec2dce662531a496521c9a200517a951732ac20`
- **License:** CC BY-NC 4.0. Its metadata names `Reza2kn/Bina-0.4-Microscopy`
  as the base model.
- **Used:** downloaded at run time and checked against SHA-256 values in
  `mac/BargCore/Sources/BargCore/ModelStore.swift`: `det_main.fp16.mlpackage`,
  `det_print.fp16.mlpackage`, `reader.fp16.mlpackage`, `vocab.json`.
- **Pipeline code.** The app does not include or translate `microscopy.py`,
  `microscopy_coreml.py` or `bina_rtl.py`. Its Swift implementation follows the
  steps and constants on the model cards: detector thresholds 0.3 and 0.2,
  components of at least 4 pixels, minimum-area rectangles, box expansion
  ×1.6 and ×1.9 plus 0.6 line heights, column gaps of 0.4 line heights, crop
  margins of 20% and 30%, 64-pixel crops, greedy CTC, the 0.5 confidence
  cut-off, removal of noise and duplicates, and the router.
  Some details are not on the cards: the row tolerance (0.55 line heights),
  the light-on-dark test, the duplicate thresholds, the router's 0.8
  confidence floor, and the exact rules for putting right-to-left text in
  logical order. These were read from the reference implementation and
  checked against its output. They are algorithms and constants, written
  again in Swift with their own structure.
  - `mac/BargCore/Sources/BargCore/VisualOrder.swift`, `PageOCR.swift`
    (`removeNoise`), `LineReader.swift` (`LineCrop`) and `LineDetection.swift`
    reimplement those steps.
  - If the model's author would rather such code carry the model's licence,
    move these four files into their own folder under CC BY-NC 4.0.
- **Test vectors.** `mac/Scripts/make-test-vectors.py` runs `bina_rtl.flip`
  to produce expected values for the unit tests. The script stores outputs
  only, no model code.

### ONNX version (used by the Windows app)

- **Source:** <https://huggingface.co/Reza2kn/Bina-0.4-Microscopy>, pinned to
  commit `af1c77607bf5fc779628e66cb7ace4dc3889fdd1`, the commit the prototype
  was built and tested with.
- **Used:** downloaded at run time and checked against SHA-256 values in
  `windows/BargCore/ModelStore.cs`: `det_main.onnx`, `det_print.onnx`,
  `reader.onnx`, `reader.int8.onnx`, `vocab.json`. Only the ONNX files and the
  vocabulary are fetched, never Python code.
- **Pipeline code.** `windows/BargCore` is a C# port of the Mac app's Swift
  code, not of `microscopy.py` or `bina_rtl.py`, so the note above applies to it
  as well. The counterparts of the four Swift files are `VisualOrder.cs`,
  `PageRecognizer.cs` (`RemoveNoise`), `LineReader.cs` (`LineCrop`) and
  `LineDetection.cs`.

**Non-commercial use only.** You may not use the model, or this tool together
with the model, primarily for commercial advantage or money. That includes
selling the tool or its output, or putting it behind ads or a paid tier.

### Open question: OCRia-nano-1 lineage

The model's Hugging Face metadata lists `base_model: llamaindex/OCRia-nano-1`
(`base_model_relation: finetune`). The model card's text does not mention
OCRia. It says the detector and reader were distilled from Bina 0.4 Rizeh. If
the metadata is right, the
[OCRia-nano-1 Model License](https://huggingface.co/llamaindex/OCRia-nano-1/blob/main/LICENSE)
may also apply. That license is based on Open RAIL-M and includes:

- share-alike: derivatives carry the same license and use restrictions;
- revenue and funding thresholds;
- a ban on "Competing Services": document OCR or parsing that competes with
  LlamaParse or LlamaCloud.

Evaluation and research use is allowed under both licenses. Ask the model's
author to clarify which license applies before you redistribute the model or a
port of its pipeline.

## wordfreq (Persian word frequencies for the spelling check)

- **Source:** <https://github.com/rspeer/wordfreq>
- **License:** code Apache-2.0. Word-frequency data CC BY-SA 4.0, built from
  Wikipedia, OPUS subtitles and other sources listed in its README.
- **Used by the prototype:** installed via pip, not vendored.
- **Bundled with the Mac app:**
  `mac/BargCore/Sources/BargCore/Resources/wordfreq-fa.tsv`, made by
  `mac/Scripts/export-wordlist.py` from wordfreq 3.1.1's `small` Persian list.
  - Changes: kept only the 29,998 words written in Persian letters (and the
    zero-width non-joiner); stored as `word<TAB>Zipf frequency`, the value
    `zipf_frequency(word, "fa")` returns.
  - The file is licensed **CC BY-SA 4.0**
    (<https://creativecommons.org/licenses/by-sa/4.0/>), © Robyn Speer and the
    wordfreq contributors. The app credits it in its Licenses window. The app's
    own code stays MIT.
- **Bundled with the Windows app:** the same file, embedded in `BargCore.dll`
  from its place in `mac/`. The Windows app credits it in Settings.

## Mac app dependencies

None beyond Apple's frameworks: SwiftUI, Core ML, CoreGraphics, Vision (Latin lines), CryptoKit,
Compression, and ICU's character-direction table (`libicucore`, part of macOS).

## Windows app dependencies

The installer carries these libraries, and the licence and notice files of
each are in the `Licenses` folder where Barg is installed. PDFium's NuGet package has none, so
`windows/Licenses/PDFium` keeps the licences from the matching pdfium-binaries
release: PDFium's own and those of the code built into `pdfium.dll` (FreeType,
HarfBuzz, ICU, libjpeg-turbo, libpng, OpenJPEG, Little CMS, zlib, Abseil and
others).

| Component | License |
|---|---|
| .NET runtime | MIT |
| Windows App SDK (WinUI 3) | Microsoft Software License Terms, redistributable runtime |
| ONNX Runtime (`Microsoft.ML.OnnxRuntime`) | MIT, with its third-party notices |
| PDFium 159.0.8152, built by [pdfium-binaries](https://github.com/bblanchon/pdfium-binaries) | PDFium: BSD-3-Clause and Apache-2.0; the build: MIT; built-in libraries: see `Licenses\PDFium` |
| [Inno Setup](https://jrsoftware.org/isinfo.php) 7, the installer and uninstaller | Inno Setup License (zlib-style) |

Text recognition for Latin lines uses `Windows.Media.Ocr`, part of Windows.
`windows/BargCore/BidiTable.g.cs` is generated by
`windows/Scripts/make-bidi-table.py` from the Unicode Character Database 16.0
(© Unicode, Inc., [Unicode License v3](https://www.unicode.org/license.txt)).

## Python dependencies (installed via pip, not vendored)

| Package | License |
|---|---|
| onnxruntime | MIT |
| opencv-python-headless | Apache-2.0 |
| pypdfium2 / PDFium | Apache-2.0 or BSD-3-Clause / BSD-3-Clause |
| numpy | BSD-3-Clause |
| pillow | MIT-CMU (HPND) |
| rapidfuzz | MIT |
| huggingface_hub | Apache-2.0 |
| wordfreq | Apache-2.0 (code), CC BY-SA 4.0 (data) |

## Test fixture fonts

`fixtures/make_fixture.py` loads Noto Naskh Arabic, Amiri and Vazirmatn from
Google Fonts (all SIL Open Font License 1.1) to typeset test PDFs. The fonts are
not stored in this repository.
