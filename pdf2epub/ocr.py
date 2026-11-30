"""Run Bina 0.4 Microscopy over every page of a PDF, with an on-disk cache.

The model and its pipeline (microscopy.py, bina_rtl.py) are used unmodified
from models/Bina-0.4-Microscopy. See NOTICE.md for their license.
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
CACHE_VERSION = 3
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
    return ocr


def render_pages(pdf_path: Path, dpi: int):
    doc = pdfium.PdfDocument(str(pdf_path))
    for i in range(len(doc)):
        yield i, doc[i].render(scale=dpi / 72).to_pil().convert("RGB")


def ocr_pdf(pdf_path: Path, dpi: int = 200, fast: bool = False, cache_dir: Path | None = None) -> dict:
    """Returns {"pages": [{"width", "height", "lines": [{"box", "text", "confidence"}]}]}.
    Boxes are [x0, y0, x1, y1] in pixels of the page rendered at `dpi`."""
    key = hashlib.sha256(pdf_path.read_bytes()).hexdigest()[:16] + f"-{dpi}-{'fast' if fast else 'full'}-v{CACHE_VERSION}"
    cache = (cache_dir or pdf_path.parent) / f".{pdf_path.stem}.ocr-{key}.json"
    if cache.exists():
        return json.loads(cache.read_text(encoding="utf-8"))

    ocr = _load_model(fast)
    pages, start = [], time.time()
    total = len(pdfium.PdfDocument(str(pdf_path)))
    for i, image in render_pages(pdf_path, dpi):
        result = ocr(image)
        pages.append({"width": image.width, "height": image.height, "lines": result["lines"]})
        print(f"\r  OCR page {i + 1}/{total}  ({time.time() - start:.1f}s)", end="", file=sys.stderr)
    print(file=sys.stderr)

    data = {"dpi": dpi, "pages": pages}
    cache.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
    return data
