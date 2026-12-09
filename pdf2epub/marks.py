"""Footnote markers: find superscript note numbers on the page, erase them,
re-read the line, and leave a marker where they were.

The line reader has no notion of superscripts: a small raised «۲» comes out as
a stray letter glued to a word (أ, آ, و). On the page image a superscript is
easy to tell apart: a mark that sits wholly above the line's main body, taller
than a dot or a hamza, with blank space below it (dots sit right over their
letter). Each one is painted out, the line is read again, and the reader's own
frame positions place a marker (layout.SUPERSCRIPT) in the text at that spot.
"""
from __future__ import annotations

import hashlib
import re
import json
import sys
import time
from difflib import SequenceMatcher
from pathlib import Path

import cv2
import numpy as np

from collections import Counter

from .correct import BOOK_MIN_COUNT, WORD, Lexicon, Reader
from .layout import NOTE_START, SUPERSCRIPT
from .ocr import as_printed, render_pages

CACHE_VERSION = 12
ABOVE = 0.15      # a superscript's bottom is at least this x line height above the baseline
MAX_ASPECT = 0.85  # digits are taller than wide (the separate top stroke of ک/گ is not)
MIN_H = 0.30      # taller than this x line height (dots, hamza, tanwin and diacritics are smaller)
CLEAR = 0.15      # blank space under a superscript, in line heights (a letter's dots sit closer to it)
MAX_MARKS = 3     # more than this on one line is pen marks or noise, not note numbers
MIN_SAME = 0.9    # the re-read line must match the first reading this closely, apart from the marks
MAX_W = 0.60      # narrower than this x line height
PAD_Y, PAD_X = 0.2, 0.3   # the line reader's crop margins (model card: 20% vertical, 30% horizontal)
PLACEHOLDER = "⁂"  # a neutral character that survives right-to-left reordering


def find_superscripts(gray: np.ndarray, box) -> list[tuple[int, int, int, int]]:
    """Bounding boxes (x, y, w, h) in page pixels of superscript marks on one line."""
    x0, y0, x1, y1 = (int(round(v)) for v in box[:4])
    H = y1 - y0
    top = max(0, y0 - int(0.3 * H))
    crop = gray[top:y1, max(0, x0):x1]
    if crop.size == 0 or H < 8:
        return []
    _, ink = cv2.threshold(crop, 0, 1, cv2.THRESH_BINARY_INV + cv2.THRESH_OTSU)
    rows = ink[y0 - top:].sum(axis=1)
    baseline = (y0 - top) + int(np.argmax(rows))  # Persian text is densest along its baseline
    n, _, stats, _ = cv2.connectedComponentsWithStats(ink.astype(np.uint8), 8)
    out = []
    for i in range(1, n):
        x, y, w, h, area = stats[i]
        if h < MIN_H * H or w > MAX_W * H or w > MAX_ASPECT * h or area < 6 or y + h > baseline - ABOVE * H:
            continue
        below = ink[y + h: y + h + max(1, int(CLEAR * H)), max(0, x - 1): x + w + 1]
        if below.size and below.any():
            continue  # ink right below: a letter's dots or the top of a letter
        out.append((max(0, x0) + x, top + y, w, h))
    return out


def _reread(reader: Reader, gray: np.ndarray, box, marks) -> str | None:
    """The line read again with the marks painted out, with PLACEHOLDER where each was."""
    clean = gray.copy()
    for x, y, w, h in marks:
        clean[y: y + h + 1, x: x + w + 1] = 255
    lp = reader.logprobs(clean, box)
    best = lp.argmax(-1)
    x0, y0, x1, y1 = box[:4]
    height = y1 - y0
    ix0 = np.floor(x0 - PAD_X * height)
    ch = np.ceil(y1 + PAD_Y * height) - np.floor(y0 - PAD_Y * height)
    frame_x = lambda t: ix0 + (4 * t + 2) * ch / 64  # one reader frame per 4 pixels of the 64 px high crop
    alpha = {v: k for k, v in reader.ids.items()}
    visual: list[tuple[float, str]] = []
    prev = 0
    for t, z in enumerate(best):
        if z != 0 and z != prev:
            visual.append((frame_x(t), alpha[int(z)]))
        prev = z
    for x, _, w, _ in marks:
        visual.append((x + w / 2, PLACEHOLDER))
    visual.sort(key=lambda v: v[0])  # left to right, as the reader sees the line
    if not any(c != PLACEHOLDER for _, c in visual):
        return None
    text = as_printed("".join(c for _, c in visual))
    # a note number follows a word: a mark with letters right after it was part of the word
    if re.search(PLACEHOLDER + r"[^\s.,،؛:!?؟»«()\[\]\-–0-9۰-۹" + PLACEHOLDER + "]", text):
        return None
    return " ".join(text.replace(PLACEHOLDER, SUPERSCRIPT).split())


def mark_notes(ocr: dict, pdf_path: Path) -> int:
    """Rewrites lines that carry superscripts (cached next to the PDF); returns how many marks."""
    key = hashlib.sha256(json.dumps(ocr["pages"], ensure_ascii=False).encode()).hexdigest()[:16]
    cache_path = pdf_path.parent / f".{pdf_path.stem}.marks-v{CACHE_VERSION}-{key}.json"
    if cache_path.exists():
        changes = json.loads(cache_path.read_text(encoding="utf-8"))
    else:
        changes = _find_ketab(ocr, pdf_path) if ocr.get("reader") == "ketab" else _find(ocr, pdf_path)
        cache_path.write_text(json.dumps(changes, ensure_ascii=False), encoding="utf-8")
    for c in changes:
        ocr["pages"][c["page"]]["lines"][c["line"]]["text"] = c["text"]
    return sum(c.get("marks", c["text"].count(SUPERSCRIPT)) for c in changes)


DEBRIS = set("أآاءو؟?'،,ٔ()" + "۰۱۲۳۴۵۶۷۸۹0123456789")  # what a misread superscript turns into
MAX_DEBRIS = 2


def _merge(old: str, new: str, real_word) -> str | None:
    """Put the marks from the re-read `new` into the first reading `old`.

    The re-read only says where each mark is and which characters of `old` it
    caused: those must be superscript debris (a digit, «أ», «و», ...), at most
    two, and not part of a real word («آ» of «آنچه» means the "mark" was a
    madda, so the line is left alone). Everything else in `old` is kept, even
    where the re-read differs."""
    plain = new.replace(SUPERSCRIPT, "")
    marks, k = [], 0
    for c in new:
        if c == SUPERSCRIPT:
            marks.append(k)
        else:
            k += 1
    ops = SequenceMatcher(None, old, plain, autojunk=False).get_opcodes()

    def to_old(j: int) -> int:
        for tag, i1, i2, j1, j2 in ops:
            if j1 <= j <= j2:
                return i1 + min(j - j1, i2 - i1)
        return len(old)

    out, cut, last = [], set(), 0
    for j in marks:
        i = to_old(j)
        debris = [x for tag, i1, i2, j1, j2 in ops if tag in ("delete", "replace") and i1 - 2 <= i <= i2 + 2
                  for x in range(i1, i2)]
        if len(debris) > MAX_DEBRIS or any(old[x] not in DEBRIS for x in debris):
            return None
        for x in debris:
            m = next((m for m in WORD.finditer(old) if m.start() <= x < m.end()), None)
            if m and real_word(m.group()):
                return None
        cut |= set(debris)
        pos = max([i] + [x + 1 for x in debris])
        out.append(pos)
    chars = []
    for x, c in enumerate(old):
        chars.append(SUPERSCRIPT * out.count(x))
        if x not in cut:
            chars.append(c)
    chars.append(SUPERSCRIPT * out.count(len(old)))
    text = " ".join("".join(chars).split())
    # a note marker belongs to the word before it: «کهنه» ⟦*⟧نوشته» -> «کهنه»⟦*⟧ نوشته»
    text = re.sub(f" ({SUPERSCRIPT}+)(?=\\S)", r"\1 ", text)
    return re.sub(f"({SUPERSCRIPT}+)(?=[^\\s{SUPERSCRIPT}.,،؛:!?؟»)])", r"\1 ", text)


def _find(ocr: dict, pdf_path: Path) -> list[dict]:
    reader = Reader()
    book = Counter(w for p in ocr["pages"] for l in p["lines"] if l["confidence"] >= 0.95 for w in WORD.findall(l["text"]))
    lex = Lexicon(book)
    real_word = lambda w: lex.zipf(w) > 0 or book[w] >= BOOK_MIN_COUNT
    changes, start, n = [], time.time(), len(ocr["pages"])
    for pi, image in render_pages(pdf_path, ocr.get("dpi", 200)):
        gray = np.asarray(image.convert("L"))
        for li, line in enumerate(ocr["pages"][pi]["lines"]):
            marks = find_superscripts(gray, line["box"])
            if not marks or len(marks) > MAX_MARKS:
                continue
            reread = _reread(reader, gray, line["box"], marks)
            text = reread and _merge(line["text"], reread, real_word)
            if text and text != line["text"]:
                changes.append({"page": pi, "line": li, "text": text})
        print(f"\r  finding note markers, page {pi + 1}/{n}  ({time.time() - start:.0f}s)", end="", file=sys.stderr)
    print(file=sys.stderr)
    return changes


def _find_ketab(ocr: dict, pdf_path: Path) -> list[dict]:
    """Ketab never sees a raised note number (its line crops stop at the line). For each mark
    found on the image, the line is read again with room above it to read the number printed
    there; a mark with no number is dropped (a dot, a pen mark, a letter's tall stroke). The
    number is written into the text right after the word it follows («دریا۲»), where the
    layout links it to the note with that number. The line changes only if its text otherwise
    stays exactly the same."""
    from .ketab import MODEL_DIR, Reader as KetabReader
    reader = KetabReader(MODEL_DIR)
    changes, start, n = [], time.time(), len(ocr["pages"])
    for pi, image in render_pages(pdf_path, ocr.get("dpi", 200)):
        gray = np.asarray(image.convert("L"))
        lines = ocr["pages"][pi]["lines"]
        # no numbered note at the foot of the page, no note markers (an index page's «تهران ۱۴۶»)
        if not any(NOTE_START.match(l["text"]) for l in lines[len(lines) // 2:]):
            continue
        for li, line in enumerate(lines):
            marks = find_superscripts(gray, line["box"])
            if not marks or len(marks) > MAX_MARKS:
                continue
            numbers = reader.mark_numbers(gray, line["box"], marks)
            marks = [m for m, num in zip(marks, numbers) if num]
            numbers = [num for num in numbers if num]
            if not marks:
                continue
            text = place_numbers(reader.read_with_marks(gray, line["box"], marks, HOLDERS), line["text"], numbers)
            if text is None:
                continue
            changes.append({"page": pi, "line": li, "text": text, "marks": len(numbers)})
        print(f"\r  finding note markers, page {pi + 1}/{n}  ({time.time() - start:.0f}s)", end="", file=sys.stderr)
    print(file=sys.stderr)
    return changes


HOLDERS = "⁂⁑※"  # where the first, second and third mark of a line sit in a re-read line
FA_DIGITS = str.maketrans("0123456789", "۰۱۲۳۴۵۶۷۸۹")


def place_numbers(text: str, line_text: str, numbers: list[str]) -> str | None:
    """The line with each mark's number written in: `text` is the line re-read with HOLDERS[i]
    where mark i sits, `numbers` the digits read over each mark. None when the re-read differs
    from the line, a mark sits inside a word, or nothing changes."""
    holders = HOLDERS[:len(numbers)]
    if re.sub(f"[{HOLDERS}\\s]", "", text) != line_text.replace(" ", "") or any(text.count(h) != 1 for h in holders):
        return None
    numbers = [num.translate(FA_DIGITS) for num in numbers]
    for h, num in zip(holders, numbers):
        # Ketab often reads a raised number itself, next to the mark («باران۱⁂»,
        # «سفر دوم» ⁂۴و»): drop its copy, the mark shows where the number belongs
        text = re.sub(f"(?<![0-9۰-۹]){num}\\s?{h}", h, text)
        text = re.sub(f"{h}(\\s?){num}(?![0-9۰-۹])", h + r"\1", text)
    # a mark in the gap between two words belongs to the word before it
    text = re.sub(f" ([{HOLDERS}])(?=\\S)", r"\1 ", text)
    for h, num in zip(holders, numbers):
        at = text.index(h)
        # a note number follows a word: a mark between letters or digits is part of the word
        if re.match(r"[^\s.,،؛:!?؟»«()\[\]\-–" + HOLDERS + "]", text[at + 1:at + 2]) or \
                re.match(r"[0-9۰-۹]", text[at - 1:at]):
            return None
        text = text.replace(" " + h, h).replace(h, num)
    return None if text.split() == line_text.split() else " ".join(text.split())
