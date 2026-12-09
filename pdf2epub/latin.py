"""Latin-script lines (footnotes with German or English names, a title page's
original title) read again with Apple's Vision OCR.

The Bina reader is trained for Persian; it reads Latin text letter by letter
with many slips («Friedrieh zāllnor»). Vision reads Latin script very well on
any Mac, so lines that are mostly Latin letters are cropped and passed to the
small Swift helper `tools/vision_ocr` (macOS only; skipped elsewhere).
"""
from __future__ import annotations

import json
import re
import subprocess
import sys
import tempfile
from pathlib import Path

from .ocr import ROOT, render_pages

HELPER = ROOT / "tools" / "vision_ocr"
LATIN = re.compile(r"[A-Za-zÀ-ɏ]")
PERSIAN = re.compile(r"[؀-ۿ]")
MIN_LATIN = 0.6   # share of letters that must be Latin
DPI = 300         # Vision does best with a sharper crop than the Persian reader needs


def is_latin(text: str) -> bool:
    latin, persian = len(LATIN.findall(text)), len(PERSIAN.findall(text))
    return latin >= 3 and latin >= MIN_LATIN * (latin + persian)


def reread_latin(ocr: dict, pdf_path: Path) -> int:
    """Replaces mostly-Latin lines with Vision's reading; returns how many changed."""
    if sys.platform != "darwin" or not HELPER.exists():
        return 0
    todo = [(pi, li) for pi, p in enumerate(ocr["pages"]) for li, l in enumerate(p["lines"]) if is_latin(l["text"])]
    if not todo:
        return 0
    scale = DPI / ocr.get("dpi", 200)
    pages = {pi for pi, _ in todo}
    with tempfile.TemporaryDirectory() as tmp:
        paths = []
        for pi, image in render_pages(pdf_path, DPI):
            if pi not in pages:
                continue
            for qi, li in [(q, l) for q, l in todo if q == pi]:
                x0, y0, x1, y1 = (v * scale for v in ocr["pages"][pi]["lines"][li]["box"][:4])
                pad = 0.25 * (y1 - y0)
                crop = image.crop((int(x0 - pad), int(y0 - pad), int(x1 + pad), int(y1 + pad)))
                path = Path(tmp) / f"{pi}-{li}.png"
                crop.save(path)
                paths.append(((pi, li), path))
        # Vision has been seen to hang without using any CPU, and then to work when run again:
        # give up after a while and try once more, then keep the OCR's reading
        for attempt in (1, 2):
            try:
                out = subprocess.run([str(HELPER), *(str(p) for _, p in paths)], capture_output=True, text=True,
                                     check=True, timeout=60 + 2 * len(paths))
                break
            except (subprocess.TimeoutExpired, subprocess.CalledProcessError) as e:
                print(f"  Latin lines: Vision helper failed ({type(e).__name__})"
                      + ("; trying again" if attempt == 1 else "; keeping the OCR reading"), file=sys.stderr)
        else:
            return 0
        texts = [json.loads(line) for line in out.stdout.splitlines()]
    changed = 0
    for ((pi, li), _), text in zip(paths, texts):
        line = ocr["pages"][pi]["lines"][li]
        if text and is_latin(text) and text != line["text"]:
            line["text"] = text
            changed += 1
    return changed
