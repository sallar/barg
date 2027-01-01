"""Read every page of a PDF with one of two reading models, with an on-disk cache.

- "bina": Bina 0.4 Microscopy. Its pipeline (microscopy.py, bina_rtl.py) is used
  unmodified from models/Bina-0.4-Microscopy (CC BY-NC 4.0; see NOTICE.md).
- "ketab": Ketab OCR's line detector and reader (Apache-2.0; see ketab.py). Nothing
  from Bina is used on this path: reading order is our own `reading_order`.
"""
from __future__ import annotations

import hashlib
import json
import sys
import time
from pathlib import Path

import pypdfium2 as pdfium

ROOT = Path(__file__).resolve().parent.parent
MODEL_DIR = ROOT / "models" / "Bina-0.4-Microscopy"
CACHE_VERSION = 9
KETAB_VERSION = 4  # reader v11 (was v9); Bina's cache stays
MERGE_GAP = 4.0  # join boxes on one row separated by less than this x line height


INK_GAP = 0.6    # follow ink to the left across gaps up to this x line height


def merge_rows(boxes: list) -> list:
    """Justified Persian text stretches words with long kashidas (ـــــ), and the
    line detector sometimes cuts a line in two there. Boxes come in reading
    order, so a cut line is two consecutive boxes on the same row, the second
    to the left of the first: join them so the reader sees the whole line."""
    out: list = []
    for b in boxes:
        if out:
            a = out[-1]
            h = min(a[3] - a[1], b[3] - b[1])
            overlap = min(a[3], b[3]) - max(a[1], b[1])
            if overlap > 0.5 * h and b[2] <= a[2] - h and a[0] - b[2] < MERGE_GAP * h:
                out[-1] = [min(a[0], b[0]), min(a[1], b[1]), a[2], max(a[3], b[3])]
                continue
        out.append(list(b))
    return out


def extend_left(gray, boxes: list) -> list:
    """The detector can also stop partway along a long kashida and miss the
    letter at its end. Lines end on the left (right-to-left text), so follow
    the ink in the middle of each line leftwards until a real gap."""
    import numpy as np
    out = []
    for x0, y0, x1, y1 in (b[:4] for b in boxes):
        h = y1 - y0
        band = gray[int(y0 + 0.3 * h):int(y1 - 0.3 * h) + 1, :max(0, int(x0))]
        if band.size:
            ink = (band < 128).any(axis=0)
            x, gap, last = len(ink) - 1, 0, x0
            while x >= 0 and gap <= INK_GAP * h:
                if ink[x]:
                    last, gap = x, 0
                else:
                    gap += 1
                x -= 1
            x0 = max(0, last - 0.15 * h) if last < x0 else x0
        out.append([x0, y0, x1, y1])
    return out


COLUMN_GAP = 0.4      # line heights: a wider empty gap separates columns
ROW_TOLERANCE = 0.55  # line heights: centres closer than this share a row


def reading_order(boxes: list) -> list:
    """Right to left: columns (split at gaps wider than COLUMN_GAP line heights), then rows top to
    bottom, then boxes in a row right to left. Our own, the same as the Mac app's ReadingOrder."""
    from statistics import median
    if len(boxes) <= 1:
        return [list(b) for b in boxes]
    h = median(b[3] - b[1] for b in boxes)
    columns: list[list[float]] = []
    for x0, x1 in sorted((b[0], b[2]) for b in boxes):
        if columns and x0 <= columns[-1][1] + COLUMN_GAP * h:
            columns[-1][1] = max(columns[-1][1], x1)
        else:
            columns.append([x0, x1])
    if len(columns) > 1:
        return [b for a, z in sorted(columns, key=lambda c: -c[0])
                for b in reading_order([b for b in boxes if b[0] >= a - 1 and b[2] <= z + 1])]
    rows: list[dict] = []
    for b in sorted(boxes, key=lambda b: (b[1] + b[3]) / 2):
        cy = (b[1] + b[3]) / 2
        if rows and cy - rows[-1]["c"] < ROW_TOLERANCE * h:
            rows[-1]["b"].append(b)
            rows[-1]["c"] = sum((q[1] + q[3]) / 2 for q in rows[-1]["b"]) / len(rows[-1]["b"])
        else:
            rows.append({"c": cy, "b": [b]})
    return [list(b) for r in rows for b in sorted(r["b"], key=lambda b: -b[2])]


class KetabPages:
    """Ketab OCR on a page image: lines, our reading order, then the reader."""

    MIN_CONFIDENCE = 0.5  # as for Bina: weaker readings are noise, not text

    def __init__(self):
        from . import ketab
        folder = ketab.ensure_models()
        self.lines, self.reader = ketab.Lines(folder), ketab.Reader(folder)

    def __call__(self, image) -> dict:
        import numpy as np
        gray = np.asarray(image.convert("L"))
        boxes = merge_rows(reading_order(self.lines.detect(gray)))
        lines = [{"box": [round(float(v), 1) for v in b], "text": t, "confidence": round(c, 4)}
                 for b, (t, c) in zip(boxes, self.reader.read(gray, boxes)) if t.strip() and c >= self.MIN_CONFIDENCE]
        return {"lines": lines}


def _load_model(fast: bool):
    if not (MODEL_DIR / "microscopy.py").exists():
        sys.exit(f"Model not found in {MODEL_DIR}. Run: hf download Reza2kn/Bina-0.4-Microscopy "
                 f"--local-dir {MODEL_DIR}")
    sys.path.insert(0, str(MODEL_DIR))
    from microscopy import Microscopy  # noqa: E402  (model's own pipeline)
    ocr = Microscopy(single=fast, reader="reader.int8.onnx" if fast else "reader.onnx")
    # Two additions around the model's own steps, without changing them:
    # line boxes are extended along trailing kashidas, and cut lines are re-joined.
    ocr.lines = lambda rgb, det, **kw: extend_left(rgb.mean(axis=2), Microscopy.lines(ocr, rgb, det, **kw))
    ocr.order = lambda boxes: merge_rows(Microscopy.order(boxes))
    # Bina's own right-to-left step can put a number range in an order that displays
    # differently from the page («۱۳۲۰-۱۲۵۰» printed, «۱۲۵۰-۱۳۲۰» shown). Re-derive the
    # reading order from the left-to-right reading, keeping the one that displays as printed.
    from bina_rtl import flip
    ocr.read = lambda gray, boxes, **kw: [(as_printed(flip(t, base_rtl=True)), c) for t, c in Microscopy.read(ocr, gray, boxes, **kw)]
    return ocr


def as_printed(visual: str) -> str:
    """Bina's left-to-right reading of a line -> logical text that displays exactly as printed.

    Bina writes a combining mark after its letter even in left-to-right order (its labels keep
    each letter's marks with it), while the conversion reverses characters one by one, which
    would move «اً» to «ًا». So each letter's marks are put before it first."""
    import unicodedata
    from .bidi import logical_from_visual
    clusters: list[str] = []
    for c in visual:
        if unicodedata.category(c) in ("Mn", "Me") and clusters:
            clusters[-1] += c
        else:
            clusters.append(c)
    return logical_from_visual("".join(cluster[::-1] for cluster in clusters))


def render_pages(pdf_path: Path, dpi: int):
    doc = pdfium.PdfDocument(str(pdf_path))
    for i in range(len(doc)):
        yield i, doc[i].render(scale=dpi / 72).to_pil().convert("RGB")


def ocr_pdf(pdf_path: Path, dpi: int = 200, fast: bool = False, cache_dir: Path | None = None,
            reader: str = "bina") -> dict:
    """Returns {"reader", "dpi", "pages": [{"width", "height", "lines": [{"box", "text", "confidence"}]}]}.
    Boxes are [x0, y0, x1, y1] in pixels of the page rendered at `dpi`."""
    variant = f"ketab{KETAB_VERSION}" if reader == "ketab" else "fast" if fast else "full"
    key = hashlib.sha256(pdf_path.read_bytes()).hexdigest()[:16] + f"-{dpi}-{variant}-v{CACHE_VERSION}"
    cache = (cache_dir or pdf_path.parent) / f".{pdf_path.stem}.ocr-{key}.json"
    if cache.exists():
        return json.loads(cache.read_text(encoding="utf-8"))

    ocr = KetabPages() if reader == "ketab" else _load_model(fast)
    pages, start = [], time.time()
    total = len(pdfium.PdfDocument(str(pdf_path)))
    for i, image in render_pages(pdf_path, dpi):
        result = ocr(image)
        pages.append({"width": image.width, "height": image.height, "lines": result["lines"]})
        print(f"\r  OCR page {i + 1}/{total}  ({time.time() - start:.1f}s)", end="", file=sys.stderr)
    print(file=sys.stderr)

    data = {"reader": reader, "dpi": dpi, "pages": pages}
    cache.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
    return data
