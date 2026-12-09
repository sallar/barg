#!/usr/bin/env python3
"""Expected values for the Swift unit tests, computed by the Python prototype (the oracle).

usage: .venv/bin/python mac/Scripts/make-test-vectors.py
needs: models/Bina-0.4-Microscopy (for its right-to-left helper) and fixtures/out (make_fixture.py)

Writes mac/BargCore/Tests/BargCoreTests/Fixtures/:
  vectors.json             visual order, CTC scores, fuzzy ratios, word-list lookups
  scanned-hard.ocr.json    the prototype's spelling-corrected OCR of fixtures/out/scanned-hard.pdf
  scanned-hard.layout.json the prototype's layout of that OCR
  scanned-hard.epub        the prototype's EPUB of that OCR (no cover)
  notes.ocr.json, notes.layout.json, notes.epub
                           a made-up two-page book with footnotes and note markers, and its layout and EPUB
  notes2.ocr.json, notes2.layout.json
                           a made-up page whose footnotes are found by letter width, a note starting
                           mid-line, «ا.» for «۱.», and a note number glued to the next word
  ketab.json               Ketab OCR: bidi (visual -> logical), its clean-up (tidy), our reading order,
                           and note-number placement (marks.place_numbers)
  scanned-hard.ketab.ocr.json, scanned-hard.ketab.layout.json, scanned-hard.ketab.epub
                           the same as scanned-hard.*, read with Ketab (needs models/ketab-ocr, downloaded
                           on first use)
Everything here comes from the repository's own synthetic fixture text (fixtures/book.txt).
"""
import json
import re
import sys
from pathlib import Path

import numpy as np
from rapidfuzz import fuzz

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / "mac/BargCore/Tests/BargCoreTests/Fixtures"
sys.path.insert(0, str(ROOT))
sys.path.insert(0, str(ROOT / "models/Bina-0.4-Microscopy"))
from bina_rtl import flip  # noqa: E402  (only run here, to produce expected values)
from pdf2epub.correct import WORD, ZWNJ, Lexicon, MIN_LEN, MIN_ZIPF, MIN_ZIPF_SHORT, _ctc_logprob, _edits1  # noqa: E402
from pdf2epub.epub import write_epub  # noqa: E402
from pdf2epub.layout import analyze  # noqa: E402
from pdf2epub.ocr import ocr_pdf  # noqa: E402
from pdf2epub.pipeline import clean  # noqa: E402
from pdf2epub.marks import _merge  # noqa: E402
from pdf2epub.layout import SUPERSCRIPT  # noqa: E402
from pdf2epub.ocr import as_printed, reading_order  # noqa: E402

from pdf2epub.bidi import logical_from_visual, visual_label  # noqa: E402
from pdf2epub.ketab import tidy  # noqa: E402
from pdf2epub.marks import place_numbers, HOLDERS  # noqa: E402
from collections import Counter  # noqa: E402
from difflib import SequenceMatcher  # noqa: E402
import cv2  # noqa: E402

book = (ROOT / "fixtures/book.txt").read_text(encoding="utf-8").replace("+", ZWNJ)
sentences = [l.strip("# ") for l in book.splitlines() if len(l) > 20][:6]
visual = sentences + ["سال ۱۳۲۰ (برابر 1941 میلادی) «آغاز»", "کتابِ تازه، ABC و 42 صفحه", "نمی‌دانم [چرا]؟", "plain latin",
                      "نویسنده (۱۳۲۰-۱۲۵۰) در", "تقریباً هر روز", "از ص ۱۲ تا ۱۹ (۹۰-۱۲۸۵)"]

rng = np.random.default_rng(7)
ctc = []
for T, labels in [(6, [1, 2, 2, 3]), (9, [4, 1]), (5, [3]), (3, [1, 2, 3, 4])]:
    z = rng.normal(size=(T, 5))
    lp = z - np.log(np.exp(z).sum(axis=1, keepdims=True))
    score = _ctc_logprob(lp, labels)
    ctc.append({"frames": lp.tolist(), "labels": labels, "expected": None if np.isinf(score) else score})  # null: impossible

pairs = [("سرگذشت", "سرگذشت"), ("فصل دوم", "فصل‌دوم"), ("خانه", "کتابخانه"), ("abcdef", "xbcdyf"), ("رودخانه", "خانهای رود")]
fuzzy = [{"a": a, "b": b, "ratio": fuzz.ratio(a, b), "partial": fuzz.partial_ratio(a, b)} for a, b in pairs]

lex = Lexicon(Counter())
words = sorted({w for w in WORD.findall(book) if len(w) >= MIN_LEN})
probes = set(words)
for w in words[::3]:
    probes.update(sorted(_edits1(w))[::97])
lexicon = []
for w in sorted(probes):
    entry = {"word": w, "known": lex.known(w), "zipf": lex.zipf(w)}
    if not entry["known"] and len(w) >= MIN_LEN:
        entry["candidates"] = sorted(c for c in set(_edits1(w)) if len(c) >= MIN_LEN and c[0] != ZWNJ and c[-1] != ZWNJ
                                     and lex.zipf(c) >= (MIN_ZIPF_SHORT if len(c.replace(ZWNJ, "")) <= 3 else MIN_ZIPF))
    lexicon.append(entry)

diff_pairs = [("abcdefg", "axcdyfg"), ("خانه‌ها", "خانهها"), ("است.۱ و", "است. و"), ("aaab", "abbb"), ("", "abc")]
opcodes = [{"a": a, "b": b, "opcodes": [list(o) for o in SequenceMatcher(None, a, b, autojunk=False).get_opcodes()]} for a, b in diff_pairs]

real_word = lambda w: lex.zipf(w) > 0
S = SUPERSCRIPT
merges = []
for old, new in [("این سخن را گفته است.۱ و رفت", f"این سخن را گفته است{S}. و رفت"),
                 ("کتابأ دیگر", f"کتاب{S} دیگر"), ("آنچه گفتیم", f"{S}نچه گفتیم"),
                 ("سخن او بود.", f"سخن او بود{S}."), ("یک دو ۱۲۳ سه", f"یک دو {S} سه"), ("عرفی» مقاله", f"عرفی» {S}مقاله")]:
    merges.append({"old": old, "new": new, "expected": _merge(old, new, real_word)})

otsu = []
for seed in range(4):
    img = np.clip(rng.normal(200, 30, size=(20, 60)), 0, 255).astype(np.uint8)
    img[5:15, 10 + 10 * seed: 30 + 10 * seed] = rng.integers(0, 90, size=(10, 20))
    otsu.append({"pixels": img.ravel().tolist(), "threshold": int(cv2.threshold(img, 0, 1, cv2.THRESH_BINARY_INV + cv2.THRESH_OTSU)[0])})

(OUT / "vectors.json").write_text(json.dumps({"visualOrder": [{"text": s, "flipped": flip(s, base_rtl=True),
                                                                "printed": as_printed(flip(s, base_rtl=True))} for s in visual],
                                              "ctc": ctc, "fuzzy": fuzzy, "lexicon": lexicon, "opcodes": opcodes,
                                              "merges": merges, "otsu": otsu}, ensure_ascii=False, indent=1), encoding="utf-8")

# A made-up book with footnotes: body lines 40 px high, notes 28 px, a superscript marker and a glued number.
paras = [p for p in book.split("\n\n") if len(p) > 200 and not p.startswith("#")]
def page(i: int) -> dict:
    words = paras[i].split()
    lines, y = [], 150
    for k in range(0, min(len(words), 9 * 12), 9):
        text = " ".join(words[k:k + 9])
        if k == 18:
            text += f" پایان{S}"
        if k == 45:
            text += " سخن.۲"
        lines.append({"box": [200.0 if k else 260.0, float(y), 1000.0, float(y + 40)], "text": text, "confidence": 0.97})
        y += 60
    for n, note in ((1, "۱. یادداشت نخست دربارهٔ این صفحه است."), (2, "۲. یادداشت دوم که کمی بلندتر است و ادامه دارد")):
        y += 20
        lines.append({"box": [300.0, float(y), 1000.0, float(y + 28)], "text": note, "confidence": 0.97})
    lines.append({"box": [300.0, float(y + 40), 1000.0, float(y + 68)], "text": "به سطر بعد.", "confidence": 0.97})
    return {"width": 1200, "height": 1800, "lines": lines}
notes_ocr = {"dpi": 200, "pages": [page(0), page(1)]}
(OUT / "notes.ocr.json").write_text(json.dumps(notes_ocr, ensure_ascii=False), encoding="utf-8")
note_blocks = analyze(json.loads(json.dumps(notes_ocr)))
(OUT / "notes.layout.json").write_text(json.dumps(
    [{"kind": b.kind, "level": b.level, "page": b.page + 1, "text": b.text} for b in note_blocks], ensure_ascii=False, indent=1), encoding="utf-8")
write_epub(note_blocks, OUT / "notes.epub", title="notes")

# The same layout rules on footnotes that are set in the body's line height but narrower letters.
def page2() -> dict:
    words = paras[2].split()
    lines, y = [], 150
    for k in range(0, 9 * 10, 9):
        text = " ".join(words[k:k + 9])
        if k == 9:
            text += " در خانه ۱ماند؟"
        if k == 27:
            text += " پایان سخن۲"
        lines.append({"box": [200.0, float(y), 1000.0, float(y + 40)], "text": text, "confidence": 0.97})
        y += 60
    for text in ("ا. یادداشت نخست که با حرف الف خوانده شده است و ادامه دارد", "و تمام می‌شود. ۲. یادداشت دوم که در همان سطر آغاز شد"):
        y += 20
        lines.append({"box": [420.0, float(y), 1000.0, float(y + 42)], "text": text, "confidence": 0.97})
    return {"width": 1200, "height": 1800, "lines": lines}
notes2_ocr = {"dpi": 200, "pages": [page2()]}
(OUT / "notes2.ocr.json").write_text(json.dumps(notes2_ocr, ensure_ascii=False), encoding="utf-8")
(OUT / "notes2.layout.json").write_text(json.dumps(
    [{"kind": b.kind, "level": b.level, "page": b.page + 1, "text": b.text} for b in analyze(json.loads(json.dumps(notes2_ocr)))],
    ensure_ascii=False, indent=1), encoding="utf-8")

logical = sentences + ["نویسنده (۱۳۲۰-۱۲۵۰) در", "سال ۱۳۲۰ (برابر 1941 میلادی) «آغاز»", "تقریباً هر روز", "دفتر دوم، ص ۴)."]
rboxes = [rng.uniform(0, 1, size=(12, 4)) for _ in range(3)]
rboxes = [[[float(x), float(y), float(x + 0.4 + w * 0.5), float(y + 0.03)] for x, y, w, _ in (b * [1, 1.5, 1, 1])] for b in rboxes]
rboxes.append([[620.0, 100.0, 1000.0, 140.0], [100.0, 100.0, 480.0, 140.0], [620.0, 160.0, 1000.0, 200.0], [100.0, 161.0, 480.0, 201.0],
               [700.0, 230.0, 1000.0, 268.0], [100.0, 232.0, 690.0, 270.0]])
place = [("دربارهٔ «باغ کهنه» ⁂نوشته‌ای کوتاه", "دربارهٔ «باغ کهنه» نوشته‌ای کوتاه", ["3"]),
         ("واژه‌های باران۱⁂، دریا، کوهستان۲⁑ در این دفتر", "واژه‌های باران۱، دریا، کوهستان۲ در این دفتر", ["1", "2"]),
         ("امّا «سفر دوم» ⁂۴و بازگشت", "امّا «سفر دوم» ۴و بازگشت", ["4"]),
         ("کتاب⁂دیگر", "کتابدیگر", ["1"]), ("آن نویسنده ⁂(۱۳۲۰-۱۲۵۰) در", "آن نویسنده (۱۳۲۰-۱۲۵۰) در", ["1"]),
         ("درخت⁂ بلندتر و ⁑تر", "درخت بلندتر و تر", ["۵", "12"]), ("سال ۱۳۴۰⁂ خورشیدی", "سال ۱۳۴۰ خورشیدی", ["2"]),
         ("یک دو سه", "یک دو سه چهار", ["1"])]
(OUT / "ketab.json").write_text(json.dumps({
    "holders": HOLDERS,
    "bidi": [{"visual": v, "logical": logical_from_visual(v)} for v in (visual_label(t) for t in logical)],
    "tidy": [{"text": t, "tidy": tidy(t)} for t in ("دربارهٔ خانة کهنه", "خانةٔ کهنه", "خانهة او", "خانة‌ای کوتاه", "ة تنها",
                                                    "Euclid  .۴ از دانشمندان", "the old garden .۱ (نام باغی است",
                                                    "متن عادی .۱ است", "River .۲ (در")],
    "readingOrder": [{"boxes": b, "ordered": reading_order(b)} for b in rboxes],
    "placeNumbers": [{"text": t, "line": l, "numbers": n, "expected": place_numbers(t, l, n)} for t, l, n in place],
}, ensure_ascii=False, indent=1), encoding="utf-8")

pdf = ROOT / "fixtures/out/scanned-hard.pdf"
kocr = ocr_pdf(pdf, reader="ketab")
clean(kocr, pdf)
(OUT / "scanned-hard.ketab.ocr.json").write_text(json.dumps(kocr, ensure_ascii=False), encoding="utf-8")
kblocks = analyze(kocr)
(OUT / "scanned-hard.ketab.layout.json").write_text(json.dumps(
    [{"kind": b.kind, "level": b.level, "page": b.page + 1, "text": b.text} for b in kblocks], ensure_ascii=False, indent=1), encoding="utf-8")
write_epub(kblocks, OUT / "scanned-hard.ketab.epub", title=next(b.text for b in kblocks if b.kind == "title"))

ocr = ocr_pdf(pdf)
clean(ocr, pdf)
(OUT / "scanned-hard.ocr.json").write_text(json.dumps(ocr, ensure_ascii=False), encoding="utf-8")
blocks = analyze(ocr)
(OUT / "scanned-hard.layout.json").write_text(json.dumps(
    [{"kind": b.kind, "level": b.level, "page": b.page + 1, "text": b.text} for b in blocks], ensure_ascii=False, indent=1), encoding="utf-8")
write_epub(blocks, OUT / "scanned-hard.epub", title=next(b.text for b in blocks if b.kind == "title"))
print(f"{len(lexicon)} lexicon probes, {len(blocks)} blocks -> {OUT}")
