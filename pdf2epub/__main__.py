"""pdf2epub: convert a Persian PDF (scanned or digital) into a reflowable EPUB.

usage: python -m pdf2epub book.pdf [-o book.epub] [--title ...] [--author ...]
                                   [--dpi 200] [--fast]
                                   [--no-correct]
                                   [--no-cover] [--dump-layout]
"""
import argparse
import io
import json
import sys
import time
from pathlib import Path

from .epub import write_epub
from .layout import analyze
from .ocr import ocr_pdf, render_pages
from .pipeline import clean


def main() -> None:
    ap = argparse.ArgumentParser(prog="pdf2epub", description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("pdf", type=Path)
    ap.add_argument("-o", "--out", type=Path, help="output .epub (default: next to the PDF)")
    ap.add_argument("--title", help="book title (default: detected title page, else file name)")
    ap.add_argument("--author", default="")
    ap.add_argument("--dpi", type=int, default=200, help="render resolution for OCR (200-300)")
    ap.add_argument("--reader", choices=["bina", "ketab"], default="bina",
                    help="reading model: Bina 0.4 Microscopy (CC BY-NC 4.0) or Ketab OCR (Apache-2.0)")
    ap.add_argument("--fast", action="store_true", help="Bina only: one detector + INT8 reader, about 2x faster")
    ap.add_argument("--no-correct", action="store_true",
                    help="skip the offline spelling check (word list + the OCR model's own scores)")
    ap.add_argument("--no-cover", action="store_true", help="don't use the first page as the cover image")
    ap.add_argument("--dump-layout", action="store_true", help="also write the detected blocks as JSON")
    a = ap.parse_args()

    start = time.time()
    ocr = ocr_pdf(a.pdf, dpi=a.dpi, fast=a.fast, reader=a.reader)
    stats = clean(ocr, a.pdf, spelling=not a.no_correct)
    changes = stats["corrections"]
    print(f"cleanup: {stats['junk']} stamp/handwriting lines dropped, {stats['markers']} note markers found, "
          f"{stats['latin']} Latin lines re-read, {len(changes)} words corrected", file=sys.stderr)
    if a.dump_layout and changes:
        (a.out or a.pdf.with_suffix(".epub")).with_suffix(".corrections.json").write_text(json.dumps(
            [{"page": c["page"] + 1, "old": c["old"], "new": c["new"]} for c in changes],
            ensure_ascii=False, indent=1), encoding="utf-8")
    blocks = analyze(ocr)
    title = a.title or next((b.plain_text for b in blocks if b.kind == "title"), a.pdf.stem)

    cover = None
    if not a.no_cover:
        _, image = next(render_pages(a.pdf, dpi=110))
        buf = io.BytesIO(); image.save(buf, "PNG", optimize=True); cover = buf.getvalue()

    out = a.out or a.pdf.with_suffix(".epub")
    write_epub(blocks, out, title=title, author=a.author, cover_png=cover)
    if a.dump_layout:
        out.with_suffix(".layout.json").write_text(json.dumps(
            [{"kind": b.kind, "level": b.level, "page": b.page + 1, "text": b.text} for b in blocks],
            ensure_ascii=False, indent=1), encoding="utf-8")

    counts = {k: sum(b.kind == k for b in blocks) for k in ("title", "heading", "p", "center")}
    print(f"{len(ocr['pages'])} pages -> {out}  ({counts['heading']} headings, {counts['p']} paragraphs, "
          f"{time.time() - start:.1f}s)", file=sys.stderr)


if __name__ == "__main__":
    main()
