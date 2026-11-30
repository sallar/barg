# pdf2epub (prototype)

Turns a Persian PDF, scanned or digital, into a reflowable right-to-left EPUB
using the [Bina 0.4 Microscopy](https://huggingface.co/Reza2kn/Bina-0.4-Microscopy)
OCR model. Everything runs locally on the CPU.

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

## Setup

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

- Single-column body text only. No tables, footnotes, images or poetry
  (two-column hemistich) layout. A date | event chronology comes out as a
  column of dates followed by a column of events.
- The spelling check only fixes words one edit away from a known word, and
  wordfreq's Persian list is small (about 31,000 words). Real-word errors,
  where one valid word is misread as another, are not caught.
- Headings are found by line height. Same-size bold headings aren't detected.
- Layout thresholds are at the top of `pdf2epub/layout.py`.
- Always OCRs, even when the PDF has a text layer. Persian text layers are
  often unusable: reversed order or presentation-form glyphs.

## License

The model is **CC BY-NC 4.0: non-commercial use only**. See
[NOTICE.md](NOTICE.md) for the model attribution, an open question about its
OCRia-nano-1 lineage, and dependency licenses.
