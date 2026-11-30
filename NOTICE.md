# Third-party notices

This repository's own code (`pdf2epub/`, `fixtures/`) is MIT-licensed (see
[LICENSE](LICENSE)) and contains no code or weights from the projects below.
At run time it loads them from `models/`, which you download yourself from the
authors' own repositories and which is not part of this repository.

## Bina 0.4 Microscopy (OCR model)

- **Author:** Reza2kn
- **Source:** <https://huggingface.co/Reza2kn/Bina-0.4-Microscopy>
- **License:** [Creative Commons Attribution-NonCommercial 4.0 International (CC BY-NC 4.0)](https://creativecommons.org/licenses/by-nc/4.0/)
- **Used:** unmodified (`microscopy.py`, `bina_rtl.py`, `det_main.onnx`,
  `det_print.onnx`, `reader.onnx`, `reader.int8.onnx`, `vocab.json`).
- **Training data:** `Reza2kn/persian-handwriting-pages-3.69m`,
  `Reza2kn/persian-printed-ocr-3.5m` (non-commercial, per the model card).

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
- **Used:** installed via pip, not vendored. If an app bundles the Persian
  list, that file stays CC BY-SA 4.0 and needs credit. Your own code can keep
  its own licence.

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
