"""Turn OCR lines (boxes + text, per page) into book structure.

Rules, all relative to the body text's line height so they work at any DPI:

- Running headers/footers: lines near the top/bottom edge that repeat across
  pages (ignoring digits), and lone page numbers there, are dropped.
- Headings: lines clearly taller than body text, not full width.
- Title page: a first page with no body text; its tallest line is the title.
- Paragraphs (right-to-left): a new paragraph starts when a line is indented
  from the right margin, when the previous line stopped well short of the left
  margin, or after a larger-than-usual vertical gap. A paragraph that runs over
  a page break is joined back together.
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field
from statistics import median

from rapidfuzz import fuzz

EDGE = 0.08            # top/bottom fraction of the page where headers/footers live
REPEAT = 0.3           # share of pages a header must appear on
HEADING_H = 1.25       # heading if line height >= this x body line height
TITLE_H = 2.0          # top-level heading (h1) at or above this
INDENT = 0.8           # first-line indent, in body line heights
SHORT = 1.5            # previous line ends this far before the left margin -> paragraph end
GAP = 1.7              # vertical gap, in median line pitches, that breaks a block
SUB_H = 1.05           # subheading: one line at least this x body height ...
SUB_GAP = 2.0          # ... with this x the normal space between lines above and below
TITLE_PAGE_LINES = 12  # a first page with a heading and at most this many lines is a title page
SENTENCE_END = set(".!?؟:؛،»\"…۰-–—)")

DIGITS = re.compile(r"[0-9۰-۹٠-٩]")
PART = re.compile(r"^\s*(قسمت|بخش|دفتر|جلد)[\s‌]")
CHAPTER = re.compile(r"^\s*(فصل|باب|گفتار)[\s‌]")
LABEL = re.compile(r"^\s*(قسمت|بخش|دفتر|جلد|فصل|باب|گفتار)[\s‌]")
LABEL_ONLY = re.compile(r"^\s*(قسمت|بخش|دفتر|جلد|فصل|باب|گفتار)[\s‌]*\S+(\s+\S+)?\s*$")  # «فصل اول», «فصل‌سوم»
KASHIDA = re.compile(r"(?<=\S)[_ـ]+(?=\S)|[_ـ]{2,}")
REF_LINES = 0.5        # a page where this share of lines ends in a page number is a TOC or index page
ARABIC_TO_PERSIAN = str.maketrans({"ي": "ی", "ى": "ی", "ك": "ک", **{chr(0x660 + i): chr(0x6F0 + i) for i in range(10)}})


@dataclass
class Line:
    page: int
    x0: float
    y0: float
    x1: float
    y1: float
    text: str

    @property
    def h(self) -> float:
        return self.y1 - self.y0

    @property
    def cy(self) -> float:
        return (self.y0 + self.y1) / 2


@dataclass
class Block:
    kind: str                 # "title" | "heading" | "p" | "center" | "ref" (index/TOC line)
    text: str
    page: int
    level: int = 0            # 1 or 2 for headings
    lines: list[Line] = field(default_factory=list, repr=False)


def clean_text(t: str) -> str:
    t = KASHIDA.sub("", t.translate(ARABIC_TO_PERSIAN))  # the reader marks long kashidas as "_"
    return " ".join(t.split())


def _lines(ocr: dict) -> list[list[Line]]:
    return [[Line(i, *l["box"], clean_text(l["text"])) for l in p["lines"] if clean_text(l["text"])]
            for i, p in enumerate(ocr["pages"])]


def _drop_headers_footers(pages: list[list[Line]], sizes: list[tuple[int, int]]) -> list[list[Line]]:
    def at_edge(l: Line) -> bool:
        H = sizes[l.page][1]
        return l.cy < EDGE * H or l.cy > (1 - EDGE) * H

    edge = [l for p in pages for l in p if at_edge(l)]
    key = lambda l: DIGITS.sub("", l.text).replace(" ", "")
    need = max(2, REPEAT * len(pages))
    drop = set()
    for l in edge:
        k = key(l)
        if not k:  # a lone page number
            drop.add(id(l))
        elif sum(1 for o in edge if o.page != l.page and fuzz.ratio(k, key(o)) >= 85) + 1 >= need:
            drop.add(id(l))
    return [[l for l in p if id(l) not in drop] for p in pages]


def _margins(pages: list[list[Line]], body_h: float) -> list[tuple[float, float]]:
    """(left, right) text margins per page. Pages with few lines borrow the
    margins of other pages with the same parity (books mirror margins)."""
    def measure(ls):
        ls = [l for l in ls if l.h < HEADING_H * body_h]
        if not ls:
            return None
        x0 = sorted(l.x0 for l in ls); x1 = sorted(l.x1 for l in ls)
        return x0[len(x0) // 4], x1[(3 * len(x1)) // 4]

    by_parity = {par: measure([l for p in pages[par::2] for l in p]) for par in (0, 1)}
    fallback = measure([l for p in pages for l in p]) or (0, 0)
    out = []
    for i, p in enumerate(pages):
        m = measure(p) if len(p) >= 6 else None
        out.append(m or by_parity[i % 2] or fallback)
    return out


def analyze(ocr: dict) -> list[Block]:
    sizes = [(p["width"], p["height"]) for p in ocr["pages"]]
    pages = _drop_headers_footers(_lines(ocr), sizes)
    all_lines = [l for p in pages for l in p]
    if not all_lines:
        return []
    body_h = median(l.h for l in all_lines)
    pitches = [b.y0 - a.y0 for p in pages for a, b in zip(p, p[1:]) if 0 < b.y0 - a.y0 < 4 * body_h]
    pitch = median(pitches) if pitches else 2 * body_h
    margins = _margins(pages, body_h)

    def is_heading(l: Line) -> bool:
        left, right = margins[l.page]
        return l.h >= HEADING_H * body_h and (l.x1 - l.x0) < 0.85 * (right - left)

    def is_centered(l: Line) -> bool:
        left, right = margins[l.page]
        gl, gr = l.x0 - left, right - l.x1
        return gl > 2 * body_h and gr > 2 * body_h and abs(gl - gr) < 1.5 * body_h

    # Index and table-of-contents pages: most lines end in a page number. Kept
    # line by line (page numbers mean nothing in a reflowed book, but the
    # entries are still worth having), never joined into paragraphs.
    ends_in_number = lambda l: bool(DIGITS.match(l.text.rstrip(" .،,)")[-1:] or ""))
    ref_pages = {i for i, p in enumerate(pages) if len(p) >= 6 and sum(map(ends_in_number, p)) >= REF_LINES * len(p)}

    blocks: list[Block] = []
    prev: Line | None = None
    for p in pages:
        for l in p:
            if l.page in ref_pages:
                blocks.append(Block("ref", l.text, l.page, lines=[l]))
                prev = None
                continue
            left, right = margins[l.page]
            if is_heading(l):
                level = 1 if l.h >= TITLE_H * body_h else 2
                last = blocks[-1] if blocks else None
                wrapped = last and l.y0 - last.lines[-1].y1 < 0.8 * pitch
                # a heading wrapped over two lines, or a small label above a title ("فصل اول" / "...")
                if last and last.kind == "heading" and last.page == l.page and (wrapped or l.h >= 0.9 * last.lines[-1].h):
                    last.text += (" " if wrapped else ": ") + l.text
                    last.lines.append(l); last.level = min(last.level, level)
                else:
                    blocks.append(Block("heading", l.text, l.page, level, [l]))
                prev = None
                continue
            if is_centered(l) and (prev is None or prev.page != l.page or l.y0 - prev.y1 > 0.8 * pitch):
                blocks.append(Block("center", l.text, l.page, lines=[l]))
                prev = None
                continue
            new = (
                prev is None
                or right - l.x1 > INDENT * body_h
                # a short line ends a paragraph only if it also ends a sentence
                # (a long kashida can make a mid-paragraph line look short)
                or (prev.x0 - margins[prev.page][0] > SHORT * body_h and prev.text.rstrip()[-1:] in SENTENCE_END)
                or (prev.page == l.page and l.y0 - prev.y0 > GAP * pitch)
            )
            if new:
                blocks.append(Block("p", l.text, l.page, lines=[l]))
            else:
                blocks[-1].text += " " + l.text; blocks[-1].lines.append(l)
            prev = l

    _find_subheadings(blocks, body_h, pitch)
    blocks = _structure(blocks)

    # Title page: the first page has a heading and only a few lines; its
    # tallest line is the title, the rest (author, dedication) stay centered.
    first = [b for b in blocks if b.page == 0]
    if first and any(b.kind == "heading" for b in first) and sum(len(b.lines) for b in first) <= TITLE_PAGE_LINES:
        tallest = max(first, key=lambda b: max(l.h for l in b.lines))
        for b in first:
            b.kind, b.level = ("title", 1) if b is tallest else ("center", 0)
    return blocks


def _structure(blocks: list[Block]) -> list[Block]:
    """Heading levels from the words Persian books use, not from font size
    (which varies from chapter to chapter in a scan): «قسمت/بخش/دفتر ...» is a
    part, «فصل/باب/گفتار ...» a chapter, any other heading a section. A bare
    label («فصل اول») is joined with the heading that follows it."""
    out: list[Block] = []
    for b in blocks:
        last = out[-1] if out else None
        if (b.kind == "heading" and last is not None and last.kind == "heading" and last.page == b.page
                and LABEL_ONLY.match(last.text) and not LABEL.match(b.text)):
            last.text += ": " + b.text; last.lines += b.lines
            continue
        out.append(b)
    headings = [b for b in out if b.kind == "heading"]
    kinds = {id(b): "part" if PART.match(b.text) else "chapter" if CHAPTER.match(b.text) else "section" for b in headings}
    if "chapter" not in kinds.values() and "part" not in kinds.values():
        return out  # no labels: keep the size-based levels
    has_parts = "part" in kinds.values()
    for b in headings:
        b.level = {"part": 1, "chapter": 2 if has_parts else 1, "section": 3 if has_parts else 2}[kinds[id(b)]]
    return out


def _find_subheadings(blocks: list[Block], body_h: float, pitch: float) -> None:
    """Section headings set barely larger than body text: a one-line block that
    doesn't end a sentence, with extra space above and below it."""
    for i, b in enumerate(blocks):
        if b.kind not in ("p", "center") or len(b.lines) != 1 or b.text.rstrip()[-1:] in SENTENCE_END:
            continue
        l = b.lines[0]
        if b.kind == "center":  # a centered, slightly larger line that isn't a sentence
            if l.h >= SUB_H * body_h:
                b.kind, b.level = "heading", 2
            continue
        before = blocks[i - 1].lines[-1] if i else None
        after = blocks[i + 1].lines[0] if i + 1 < len(blocks) else None
        space_above = before is None or before.page != l.page or l.y0 - before.y1 > SUB_GAP * (pitch - body_h)
        space_below = after is not None and after.page == l.page and after.y0 - l.y1 > SUB_GAP * (pitch - body_h)
        if space_above and space_below and l.h >= SUB_H * body_h:
            b.kind, b.level = "heading", 3
