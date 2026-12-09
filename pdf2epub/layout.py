"""Turn OCR lines (boxes + text, per page) into book structure.

Rules, all relative to the body text's line height so they work at any DPI:

- Running headers/footers: lines near the top/bottom edge that repeat across
  pages (ignoring digits), short numbered lines set apart there («مقدمه ۵»),
  and lone page numbers, are dropped.
- Footnotes: numbered lines at the foot of a page, set smaller or apart from
  the text, become notes; their markers in the text («است.۱», or the marker
  character the OCR step leaves where it erased a superscript) become links.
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
HEADER_REPEAT = 3      # an edge line repeated on this many pages is a running header, whatever the book's length
NOTE_H = 0.85          # footnote lines are set at most this x the page's text line height ...
NOTE_PITCH = 0.88      # ... or their letters are this x narrower than the page's (box heights vary with tall letters) ...
NOTE_START = re.compile(r"^\s*([0-9۰-۹]{1,2})\s*[.\-)–]\s*")  # ... or start with «۱.» / «1.»
NOTE_INSIDE = re.compile(r"[.)»]\s+[0-9۰-۹]{1,2}\s*\.\s")  # ... or start a note after one ends («است. ۲. نام»)
NOTE_ONE = re.compile(r"^\s*ا\s*\.\s")  # «۱.» read as «ا.» at the start of a small line
NOTE_SPLIT = re.compile(r"(?:^|(?<=\s)|(?<=[^\s0-9۰-۹]))([0-9۰-۹]{1,2})\s*[.,\-)–]\s+")
SUPERSCRIPT = "\ue000"  # left by the OCR step where it erased a superscript note marker
NOTE_REF = re.compile("\ue001([^\ue002]+)\ue002")  # a link to a note, as layout writes it into block text
PERSIAN_DIGITS = str.maketrans("0123456789٠١٢٣٤٥٦٧٨٩", "۰۱۲۳۴۵۶۷۸۹۰۱۲۳۴۵۶۷۸۹")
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
    kind: str                 # "title" | "heading" | "p" | "center" | "ref" (index/TOC line) | "note"
    text: str
    page: int
    level: int = 0            # 1-3 for headings
    lines: list[Line] = field(default_factory=list, repr=False)
    note: str = ""            # for "note": its id, which the text's NOTE_REF markers point to

    @property
    def plain_text(self) -> str:
        """The text without note links, for labels (table of contents, titles)."""
        return " ".join(NOTE_REF.sub("", self.text).split())


def clean_text(t: str) -> str:
    t = KASHIDA.sub("", t.translate(ARABIC_TO_PERSIAN))  # the reader marks long kashidas as "_"
    t = t.replace("ۀٔ", "هٔ").replace("ۀ", "هٔ")  # one form for he with hamza (Bina writes «ۀٔ» or «ۀ»)
    return " ".join(t.split())


def _lines(ocr: dict) -> list[list[Line]]:
    return [[Line(i, *l["box"], clean_text(l["text"])) for l in p["lines"] if clean_text(l["text"])]
            for i, p in enumerate(ocr["pages"])]


def _drop_headers_footers(pages: list[list[Line]], sizes: list[tuple[int, int]]) -> list[list[Line]]:
    def at_edge(l: Line) -> bool:
        H = sizes[l.page][1]
        return l.cy < EDGE * H or l.cy > (1 - EDGE) * H

    def set_apart(l: Line) -> bool:  # a clear gap between it and the nearest text line
        p = pages[l.page]
        i = p.index(l)
        near = [o for o in (p[i - 1] if i else None, p[i + 1] if i + 1 < len(p) else None) if o]
        gap = min((max(o.y0 - l.y1, l.y0 - o.y1) for o in near), default=1e9)
        return gap > 0.5 * l.h

    edge = [l for p in pages for l in p if at_edge(l)]
    key = lambda l: DIGITS.sub("", l.text).replace(" ", "")
    need = min(max(2, REPEAT * len(pages)), HEADER_REPEAT)
    drop = set()
    for l in edge:
        k = key(l)
        numbered = bool(DIGITS.search(l.text.split()[0] + l.text.split()[-1]))
        if not k:  # a lone page number
            drop.add(id(l))
        elif sum(1 for o in edge if o.page != l.page and fuzz.ratio(k, key(o)) >= 85) + 1 >= need:
            drop.add(id(l))
        elif numbered and len(l.text.split()) <= 6 and set_apart(l):  # «مقدمه ۵», «۱۲ فصل دوم»
            drop.add(id(l))
    return [[l for l in p if id(l) not in drop] for p in pages]


def _split_notes(pages: list[list[Line]]) -> tuple[list[list[Line]], dict[int, list[Block]]]:
    """Move each page's footnote lines out of the text: from the bottom up,
    lines that are set small or start with a note number, as long as one of
    them starts with a number. Returns the pages without them, and the notes."""
    notes: dict[int, list[Block]] = {}
    out = []
    for i, p in enumerate(pages):
        hs = sorted(l.h for l in p)
        ph = hs[len(hs) // 2] if hs else 0
        pitches = sorted((l.x1 - l.x0) / len(l.text) for l in p if len(l.text) > 25)
        pm = pitches[len(pitches) // 2] if pitches else 0

        def small(l: Line) -> bool:
            return l.h <= NOTE_H * ph or (len(l.text) >= 12 and (l.x1 - l.x0) / len(l.text) <= NOTE_PITCH * pm)

        zone = []
        for l in reversed(p):
            if small(l) and NOTE_ONE.match(l.text):
                l.text = NOTE_ONE.sub("۱. ", l.text)
            if small(l) or NOTE_START.match(l.text) or NOTE_INSIDE.search(l.text):
                zone.insert(0, l)
            else:
                break
        if not zone or not any(NOTE_START.match(l.text) for l in zone) or len(zone) > len(p) // 2:
            out.append(p)
            continue
        zone = zone[next(k for k, l in enumerate(zone) if NOTE_START.match(l.text)):]  # drop leading non-note lines
        out.append(p[: len(p) - len(zone)])
        items: list[Block] = []
        expected = 1
        for l in zone:
            # a line can hold several notes («1. Johan ...  2. Berlinische ...»): split at the next expected numbers
            pos, cuts = 0, []
            for m in NOTE_SPLIT.finditer(l.text):
                n = int(m.group(1).translate(str.maketrans("۰۱۲۳۴۵۶۷۸۹", "0123456789")))
                # the next note number, or a later one when the OCR lost one («zöllnr2,» hides «2.»)
                if expected <= n <= expected + 2 or (not items and not cuts and m.start() == 0):
                    cuts.append((m.start(), m.end(), n)); expected = n + 1
            if not cuts:
                if items:
                    items[-1].text += " " + l.text.replace(SUPERSCRIPT, ""); items[-1].lines.append(l)
                continue
            if cuts[0][0] > 0 and items:
                items[-1].text += " " + l.text[: cuts[0][0]].strip()
            for k, (a, b, n) in enumerate(cuts):
                end = cuts[k + 1][0] if k + 1 < len(cuts) else len(l.text)
                items.append(Block("note", l.text[b:end].replace(SUPERSCRIPT, "").strip(), i, level=n, lines=[l],
                                   note=f"n{i + 1}-{n}"))
        notes[i] = items
    return out, notes


def _link_notes(blocks: list[Block], notes: dict[int, list[Block]]) -> None:
    """Turn note markers in the text into links: the OCR step's superscript
    marker, or a note number glued to the end of a word («است.۱»). Markers are
    matched to the page's notes in order."""
    next_note: dict[int, int] = {}
    for b in blocks:
        if b.kind in ("p", "heading", "center"):
            b.text = " ".join(_mark(" ".join(l.text for l in lines), notes.get(page, []), page, next_note)
                              for page, lines in _by_page(b.lines))


def _by_page(lines: list[Line]):
    out: list[tuple[int, list[Line]]] = []
    for l in lines:
        if out and out[-1][0] == l.page:
            out[-1][1].append(l)
        else:
            out.append((l.page, [l]))
    return out


def _mark(text: str, page_notes: list[Block], page: int, next_note: dict[int, int]) -> str:
    def ref(n_index: int) -> str:
        return f"\ue001{page_notes[n_index].note}\ue002"

    out, k = [], next_note.get(page, 0)
    i = 0
    while i < len(text):
        c = text[i]
        if c == SUPERSCRIPT:
            if k < len(page_notes):
                out.append(ref(k))
                # the same number also read as a digit next to the mark («است⟦*⟧.۱»): drop it
                m = re.match(r"([.،]?)([0-9۰-۹]{1,2})(?=\s|$)", text[i + 1:])
                if m and int(m.group(2).translate(str.maketrans("۰۱۲۳۴۵۶۷۸۹", "0123456789"))) == page_notes[k].level:
                    out.append(m.group(1)); i += len(m.group())
                k += 1
            i += 1
            continue
        # a note number glued to the end of a word: before a space or punctuation («است.۱»), or
        # before the next word or bracket when the reader keeps a raised number on the line
        # («نویسنده۱(», «»۳نوشته»); only the page's next expected note number counts
        m = re.match(r"[0-9۰-۹]{1,2}(?=\s|$|[»«.،:؛)(\[\]]|[\u0621-\u064a\u067e\u0686\u0698\u06a9\u06af\u06cc])", text[i:])
        glued = m and i and not text[i - 1].isspace() and not text[i - 1].isdigit()
        # or glued to the start of the next word, which no real number is («در خانه ۱ماند»,
        # «سفر» ۲در»): it belongs to the word before
        moved = (m and not glued and i >= 2 and text[i - 1] == " " and not text[i - 2].isspace()
                 and not text[i - 2].isdigit()
                 and re.match(r"[\u0621-\u064a\u067e\u0686\u0698\u06a9\u06af\u06cc(]", text[i + len(m.group()):i + len(m.group()) + 1]))
        if (glued or moved) and k < len(page_notes):
            n = int(m.group().translate(str.maketrans("۰۱۲۳۴۵۶۷۸۹", "0123456789")))
            # the next expected note, or a later one when an earlier marker was lost
            later = next((j for j in range(k, len(page_notes)) if page_notes[j].level == n), None)
            if later is not None:
                if moved:
                    out.pop()
                out.append(ref(later) + (" " if moved else "")); k = later + 1; i += len(m.group())
                continue
        out.append(c)
        i += 1
    next_note[page] = k
    return "".join(out).replace(SUPERSCRIPT, "")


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
    pages, notes = _split_notes(_drop_headers_footers(_lines(ocr), sizes))
    all_lines = [l for p in pages for l in p]
    if not all_lines:
        return []
    body_h = median(l.h for l in all_lines)
    pitches = [b.y0 - a.y0 for p in pages for a, b in zip(p, p[1:]) if 0 < b.y0 - a.y0 < 4 * body_h]
    pitch = median(pitches) if pitches else 2 * body_h
    margins = _margins(pages, body_h)
    # the page's own text line height and line gap: scans vary from page to page
    page_h = [median(l.h for l in p) if p else body_h for p in pages]
    page_gap = []
    for p in pages:
        gaps = [b.y0 - a.y1 for a, b in zip(p, p[1:]) if 0 <= b.y0 - a.y1 < 2 * body_h]
        page_gap.append(max(median(gaps), 1.0) if gaps else pitch - body_h)

    def is_heading(l: Line) -> bool:
        left, right = margins[l.page]
        # a heading doesn't end a sentence: a short last line («نمی‌کردم.») can look tall when the
        # detector's box takes in its tall letters
        return (l.h >= HEADING_H * body_h and (l.x1 - l.x0) < 0.85 * (right - left)
                and not re.sub(r"[\s0-9۰-۹\ue000]+$", "", l.text).endswith((".", "،", "؛")))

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
    wide_before: dict[int, bool] = {}  # line id -> it starts a block after a wide gap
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
                or right - l.x1 > INDENT * page_h[l.page]
                # a short line ends a paragraph only if it also ends a sentence
                # (a long kashida can make a mid-paragraph line look short)
                or (prev.x0 - margins[prev.page][0] > SHORT * page_h[prev.page] and prev.text.rstrip()[-1:] in SENTENCE_END)
                or (prev.page == l.page and l.y0 - prev.y0 > GAP * pitch)
                # a short one-line block that began after a wide gap is probably a
                # heading set at text size: don't run the next line into it
                or (blocks[-1].kind == "p" and len(blocks[-1].lines) == 1 and wide_before.get(id(prev), False)
                    and prev.x0 - margins[prev.page][0] > SHORT * page_h[prev.page]
                    and prev.text.rstrip()[-1:] not in SENTENCE_END)
            )
            if new:
                blocks.append(Block("p", l.text, l.page, lines=[l]))
                wide_before[id(l)] = prev is not None and prev.page == l.page and l.y0 - prev.y1 > 4 * page_gap[l.page]
            else:
                blocks[-1].text += " " + l.text; blocks[-1].lines.append(l)
            prev = l

    _find_subheadings(blocks, body_h, pitch, page_gap)
    blocks = _structure(blocks)
    _link_notes(blocks, notes)
    blocks = _place_notes(blocks, notes)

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


def _place_notes(blocks: list[Block], notes: dict[int, list[Block]]) -> list[Block]:
    """Each page's notes go right after the last block that has a line on that page."""
    last_block = {}
    for k, b in enumerate(blocks):
        for l in b.lines:
            last_block[l.page] = k
    after: dict[int, list[Block]] = {}
    for page, items in notes.items():
        after.setdefault(last_block.get(page, len(blocks) - 1), []).extend(items)
    out: list[Block] = []
    for k, b in enumerate(blocks):
        out.append(b)
        out += after.get(k, [])
    return out


def _find_subheadings(blocks: list[Block], body_h: float, pitch: float, page_gap: list[float]) -> None:
    """Section headings set barely larger than body text: a one-line block that
    doesn't end a sentence, with extra space above and below it. A heading set
    bold at text size counts too when the space around it is clearly larger."""
    for i, b in enumerate(blocks):
        if b.kind not in ("p", "center") or len(b.lines) != 1 or b.text.rstrip()[-1:] in SENTENCE_END:
            continue
        if DIGITS.match(b.text.lstrip()[:1]):  # «۲۸ نوامبر»: a date or a table cell, not a heading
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
            continue
        g = page_gap[l.page]
        wide_above = before is not None and before.page == l.page and l.y0 - before.y1 > 4 * g
        wide_below = after is not None and after.page == l.page and after.y0 - l.y1 > 1.5 * g
        short = len(b.text.split()) <= 10
        if wide_above and wide_below and short:
            b.kind, b.level = "heading", 3
