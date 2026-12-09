"""Free, offline spelling correction that asks the OCR model, not a language model.

For each word that isn't a known Persian word, it tries the spellings one edit
away that are known words. Each candidate goes back to the Bina line reader:
how likely is the line image to say this? (the CTC score of the whole line with
the candidate in place). A candidate wins only if the image supports it almost
as well as the original reading, so the dictionary proposes and the page
decides. Valid but rare words, names and the book's own old spellings stay as
printed unless the image itself points elsewhere.

Word list: wordfreq's Persian list (CC BY-SA 4.0 data), plus every word the book
itself uses often with high OCR confidence.
"""
from __future__ import annotations

import hashlib
import json
import math
import re
import sys
import time
from collections import Counter
from pathlib import Path

import numpy as np

from .bidi import visual_label
from .ocr import MODEL_DIR, render_pages

ZWNJ = "‌"
LETTERS = "ابپتثجچحخدذرزژسشصضطظعغفقکگلمنوهیآأئؤةءي" + "ك"
ALPHABET = "ابپتثجچحخدذرزژسشصضطظعغفقکگلمنوهیآئ" + ZWNJ
MARKS = "\u064b-\u0652\u0654\u0655\u0670"  # vowel marks, shadda, hamza above/below: part of a word
WORD = re.compile(f"[{LETTERS}{ZWNJ}]+")
BARE = re.compile(f"[{MARKS}]")
MARK_CHARS = re.compile(f"[{MARKS}]+")


def inside_marks(text: str, m: re.Match) -> bool:
    """A fragment of a word with a vowel mark inside it («بن» of «بنّایی»): not a word on its
    own, so not a spelling suspect. A mark at the end of a word («مثلاً») doesn't count."""
    after = MARK_CHARS.match(text, m.end())
    if after and after.end() < len(text) and WORD.match(text, after.end()):
        return True
    return m.start() > 0 and bool(MARK_CHARS.match(text[m.start() - 1]))
PREFIXES = ("نمی", "می", "بی", "ن", "ب")
SUFFIXES = ("هایشان", "هایمان", "هایتان", "هایی", "های", "ها", "یشان", "یمان", "ترین", "تر", "شان", "مان", "تان",
            "ای", "ی", "ات", "ان", "ین", "ند", "ید", "یم", "م", "ت", "ش", "ه", "را")
MIN_ZIPF = 2.5       # a candidate must be at least this common (Zipf scale, 1 = once per 100M words)
MIN_ZIPF_SHORT = 4.0 # ... and short candidates (3 letters or fewer) much more common
MIN_LEN = 3          # shorter readings have too many neighbours to correct safely
JOINED = ("و", "را", "به", "ب", "که", "از", "در", "با", "تا", "هم", "این", "آن")  # older books join these to the next word
MARGIN = 4.0         # how much less likely (nats of CTC log-probability) the image may find a candidate
BOOK_MIN_COUNT = 3   # a word the book uses this often, read confidently, counts as a known word
CACHE_VERSION = 6


class Lexicon:
    def __init__(self, book_words: Counter):
        from wordfreq import zipf_frequency
        self._zipf = lambda w: zipf_frequency(w, "fa")
        self.book = {w for w, n in book_words.items() if n >= BOOK_MIN_COUNT}

    def zipf(self, w: str) -> float:
        w = BARE.sub("", w)  # word lists are written without vowel marks
        return max(self._zipf(w), self._zipf(w.replace(ZWNJ, "")))

    def known(self, w: str) -> bool:
        w = BARE.sub("", w)
        if w in self.book or self.zipf(w) > 0:
            return True
        bare = w.replace(ZWNJ, "")
        # two words printed without a space, as older typesetting often does: «وانتقام», «راکشت», «ازسه»
        for i in range(1, len(bare)):
            a, b = bare[:i], bare[i:]
            if (a in JOINED or self.zipf(a) >= 3.5) and len(b) >= 2 and (self.zipf(b) >= 3 or b in self.book):
                return True
        for p in ("",) + PREFIXES:  # a known stem with common prefixes/suffixes
            if not bare.startswith(p):
                continue
            stem = bare[len(p):]
            for s in ("",) + SUFFIXES:
                if stem.endswith(s) and len(stem) - len(s) >= 2:
                    base = stem[: len(stem) - len(s)]
                    if (p or s) and (self.zipf(base) >= 3 or base in self.book):
                        return True
        return False


def _edits1(w: str):
    splits = [(w[:i], w[i:]) for i in range(len(w) + 1)]
    for a, b in splits:
        if b:
            yield a + b[1:]                                  # delete (e.g. kashida read as an extra س)
            for c in ALPHABET:
                if c != b[0]:
                    yield a + c + b[1:]                      # substitute (dots, ئ read as ن)
        for c in ALPHABET:
            yield a + c + b                                  # insert (a letter lost in a kashida)


def _ctc_logprob(lp: np.ndarray, labels: list[int]) -> float:
    """log P(labels | line image) under the reader's CTC output (blank = 0)."""
    T = lp.shape[0]
    ext = [0]
    for l in labels:
        ext += [l, 0]
    S = len(ext)
    if S > 2 * T + 1:
        return -math.inf
    ext = np.array(ext)
    skip = np.zeros(S, bool)
    skip[3::2] = ext[3::2] != ext[1:-2:2]  # may jump over a blank between different labels
    a = np.full(S, -np.inf)
    a[0], a[1] = lp[0, 0], lp[0, ext[1]] if S > 1 else -np.inf
    for t in range(1, T):
        prev1 = np.concatenate(([-np.inf], a[:-1]))
        prev2 = np.where(skip, np.concatenate(([-np.inf, -np.inf], a[:-2])), -np.inf)
        a = np.logaddexp(np.logaddexp(a, prev1), prev2) + lp[t, ext]
    return float(np.logaddexp(a[-1], a[-2]) if S > 1 else a[-1])


class Reader:
    """The Bina line reader alone: line image -> per-frame log-probabilities."""

    def __init__(self):
        import onnxruntime as ort
        sys.path.insert(0, str(MODEL_DIR))
        from bina_rtl import flip
        from microscopy import crop_line64
        self.flip, self.crop = flip, crop_line64
        self.sess = ort.InferenceSession(str(MODEL_DIR / "reader.onnx"), providers=["CPUExecutionProvider"])
        alpha = json.loads((MODEL_DIR / "vocab.json").read_text())["chars"]
        self.ids = {c: i + 1 for i, c in enumerate(alpha)}

    def logprobs(self, gray, box) -> np.ndarray:
        crop = self.crop(gray, box)
        w = crop.shape[1]
        x = np.zeros((1, 1, 64, math.ceil(w / 8) * 8), np.float32)
        x[0, 0, :, :w] = crop
        lp, ln = self.sess.run(None, {"x": x, "widths": np.array([w], np.int64)})
        return lp[0, : int(ln[0])]

    def score(self, lp, text: str) -> float:
        visual = visual_label(text)  # the reader emits characters left to right, as displayed
        if any(c not in self.ids for c in visual):
            return -math.inf
        return _ctc_logprob(lp, [self.ids[c] for c in visual])


JUNK_CONF = 0.85     # stamps, seals, handwriting: read with low confidence ...
JUNK_KNOWN = 0.5     # ... and mostly not words


def drop_junk(ocr: dict) -> int:
    """Removes lines that are stamps, library seals or handwriting rather than
    printed text: low OCR confidence and mostly unknown words. Returns how many."""
    book = Counter(BARE.sub("", w) for p in ocr["pages"] for l in p["lines"] if l["confidence"] >= 0.95 for w in WORD.findall(l["text"]))
    lex = Lexicon(book)
    dropped = 0
    for p in ocr["pages"]:
        keep = []
        for l in p["lines"]:
            words = [w for w in WORD.findall(l["text"]) if len(w) > 1]
            known = sum(lex.known(w) for w in words) / len(words) if words else 0
            if l["confidence"] < JUNK_CONF and known < JUNK_KNOWN:
                dropped += 1
            else:
                keep.append(l)
        p["lines"] = keep
    return dropped


def correct(ocr: dict, pdf_path: Path) -> list[dict]:
    """Corrects `ocr` in place (cached next to the PDF); returns the changes."""
    key = hashlib.sha256(json.dumps(ocr["pages"], ensure_ascii=False).encode()).hexdigest()[:16]
    cache_path = pdf_path.parent / f".{pdf_path.stem}.correct-v{CACHE_VERSION}-{key}.json"
    if cache_path.exists():
        changes = json.loads(cache_path.read_text(encoding="utf-8"))
    else:
        changes = _find(ocr, pdf_path)
        cache_path.write_text(json.dumps(changes, ensure_ascii=False), encoding="utf-8")
    for c in changes:
        ocr["pages"][c["page"]]["lines"][c["line"]]["text"] = c["new_line"]
    return changes


def _find(ocr: dict, pdf_path: Path) -> list[dict]:
    book = Counter(w for p in ocr["pages"] for l in p["lines"] if l["confidence"] >= 0.95
                   for w in WORD.findall(l["text"]))
    lex = Lexicon(book)
    if ocr.get("reader") == "ketab":
        from .ketab import Reader as KetabReader, ensure_models
        reader = KetabReader(ensure_models())
    else:
        reader = Reader()
    changes, start, n = [], time.time(), len(ocr["pages"])
    for pi, image in render_pages(pdf_path, ocr.get("dpi", 200)):
        lines = ocr["pages"][pi]["lines"]
        suspects = [(li, m) for li, l in enumerate(lines) for m in WORD.finditer(l["text"])
                    if len(m.group()) >= MIN_LEN and not inside_marks(l["text"], m) and not lex.known(m.group())]
        if suspects:
            gray = np.asarray(image.convert("L"))
            by_line: dict[int, list] = {}
            for li, m in suspects:
                by_line.setdefault(li, []).append(m)
            for li, ms in by_line.items():
                text = lines[li]["text"]
                lp = reader.logprobs(gray, lines[li]["box"])
                base = reader.score(lp, text)
                new_text = text
                for m in reversed(ms):  # right to left in the string keeps earlier offsets valid
                    w = m.group()
                    cands = {c for c in _edits1(w)
                             if len(c) >= MIN_LEN and c[0] != ZWNJ and c[-1] != ZWNJ
                             and lex.zipf(c) >= (MIN_ZIPF_SHORT if len(c.replace(ZWNJ, "")) <= 3 else MIN_ZIPF)}
                    best, best_score = None, -math.inf
                    for c in cands:
                        s = reader.score(lp, new_text[: m.start()] + c + new_text[m.end():]) - base
                        if s >= -MARGIN and s + lex.zipf(c) > best_score:
                            best, best_score = c, s + lex.zipf(c)
                    if best:
                        new_text = new_text[: m.start()] + best + new_text[m.end():]
                        base = reader.score(lp, new_text)
                        changes.append({"page": pi, "line": li, "old": w, "new": best, "new_line": None,
                                        "image_delta": round(best_score - lex.zipf(best), 2)})
                if new_text != text:
                    for c in changes:
                        if c["page"] == pi and c["line"] == li:
                            c["new_line"] = new_text
        print(f"\r  checking spelling, page {pi + 1}/{n}  ({time.time() - start:.0f}s)", end="", file=sys.stderr)
    print(file=sys.stderr)
    return changes
