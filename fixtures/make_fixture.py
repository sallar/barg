#!/usr/bin/env python3
"""Build a Persian test book whose text is known, so OCR accuracy can be measured.

Reads fixtures/book.txt ("# " = book title, "## " = chapter, blank-line separated
paragraphs, "+" = zero-width non-joiner) and writes to fixtures/out/:

  book.html      the typeset source
  digital.pdf    printed by headless Chrome (has a text layer)
  scanned.pdf    the same pages as noisy grayscale images only, like a scan
  *-hard.*       a harder variant: classic naskh typeface (Amiri), smaller type,
                 a slightly rotated, blurrier, JPEG-compressed 150 dpi scan
  truth.json     title, chapters and paragraphs as plain text
"""
import html
import io
import json
import subprocess
import sys
from pathlib import Path

import numpy as np
import pypdfium2 as pdfium
from PIL import Image, ImageFilter

HERE = Path(__file__).resolve().parent
OUT = HERE / "out"
CHROME = "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
ZWNJ = "‌"


def parse(text: str) -> dict:
    book = {"title": "", "chapters": []}
    for block in text.replace("+", ZWNJ).split("\n\n"):
        block = " ".join(block.split())
        if not block:
            continue
        if block.startswith("## "):
            book["chapters"].append({"title": block[3:], "paragraphs": []})
        elif block.startswith("# "):
            book["title"] = block[2:]
        else:
            book["chapters"][-1]["paragraphs"].append(block)
    return book


def to_html(book: dict, body_font: str = "Noto Naskh Arabic", size: str = "12.5pt/1.9") -> str:
    title = html.escape(book["title"])
    body = [f'<section class="title-page"><h1>{title}</h1><p class="author">متن آزمایشی</p></section>']
    for ch in book["chapters"]:
        body.append(f'<section class="chapter"><h2>{html.escape(ch["title"])}</h2>')
        body += [f"<p>{html.escape(p)}</p>" for p in ch["paragraphs"]]
        body.append("</section>")
    return f"""<!doctype html>
<html lang="fa" dir="rtl"><head><meta charset="utf-8">
<link rel="stylesheet" href="https://fonts.googleapis.com/css2?family=Noto+Naskh+Arabic:wght@400;700&family=Amiri:wght@400;700&family=Vazirmatn:wght@700&display=block">
<style>
@page {{ size: A5; margin: 22mm 18mm 20mm;
  @top-center {{ content: "{title}"; font: 9pt "Noto Naskh Arabic", "Geeza Pro"; color: #444; }}
  @bottom-center {{ content: counter(page, persian); font: 10pt "Noto Naskh Arabic", "Geeza Pro"; }} }}
@page :first {{ @top-center {{ content: none; }} @bottom-center {{ content: none; }} }}
body {{ font: {size} "{body_font}", "Geeza Pro", serif; margin: 0; }}
.title-page {{ height: 150mm; display: flex; flex-direction: column; justify-content: center; text-align: center; }}
h1 {{ font: 700 26pt "Vazirmatn", sans-serif; margin: 0 0 8mm; }}
.author {{ font-size: 13pt; text-indent: 0; }}
.chapter {{ break-before: page; }}
h2 {{ font: 700 17pt "Vazirmatn", sans-serif; text-align: center; margin: 18mm 0 10mm; }}
p {{ margin: 0; text-align: justify; text-indent: 1.6em; }}
h2 + p {{ text-indent: 0; }}
</style></head><body>
{chr(10).join(body)}
</body></html>
"""


def print_pdf(html_path: Path, pdf_path: Path) -> None:
    subprocess.run([CHROME, "--headless", "--disable-gpu", "--no-pdf-header-footer",
                    "--virtual-time-budget=15000", f"--print-to-pdf={pdf_path}", html_path.as_uri()],
                   check=True, capture_output=True)


def scan(pdf_path: Path, out_path: Path, dpi: int = 200, seed: int = 7, hard: bool = False) -> None:
    """Grayscale, blur, paper tint and noise: a plausible flatbed scan. `hard`
    adds a small rotation, uneven lighting, more noise and JPEG compression."""
    rng = np.random.default_rng(seed)
    pages = []
    for i, page in enumerate(pdfium.PdfDocument(str(pdf_path))):
        im = page.render(scale=dpi / 72).to_pil().convert("L").filter(ImageFilter.GaussianBlur(1.0 if hard else 0.6))
        if hard:
            im = im.rotate(0.6 if i % 2 else -0.4, resample=Image.BICUBIC, fillcolor=255)
        a = np.asarray(im, np.float32) * 0.92 + 12  # grey-ish paper, ink not quite black
        if hard:  # darker towards the spine
            a *= np.linspace(0.82, 1.0, a.shape[1])[None, :: (1 if i % 2 else -1)]
        a += rng.normal(0, 14 if hard else 7, a.shape)
        im = Image.fromarray(np.clip(a, 0, 255).astype(np.uint8))
        if hard:
            buf = io.BytesIO(); im.save(buf, "JPEG", quality=55); im = Image.open(buf).convert("L")
        pages.append(im)
    pages[0].save(out_path, save_all=True, append_images=pages[1:], resolution=dpi)


def main() -> None:
    OUT.mkdir(exist_ok=True)
    book = parse((HERE / "book.txt").read_text(encoding="utf-8"))
    (OUT / "truth.json").write_text(json.dumps(book, ensure_ascii=False, indent=1), encoding="utf-8")
    (OUT / "book.html").write_text(to_html(book), encoding="utf-8")
    print_pdf(OUT / "book.html", OUT / "digital.pdf")
    scan(OUT / "digital.pdf", OUT / "scanned.pdf")
    (OUT / "book-hard.html").write_text(to_html(book, "Amiri", "11pt/1.75"), encoding="utf-8")
    print_pdf(OUT / "book-hard.html", OUT / "digital-hard.pdf")
    scan(OUT / "digital-hard.pdf", OUT / "scanned-hard.pdf", dpi=150, hard=True)
    n = len(pdfium.PdfDocument(str(OUT / "digital.pdf")))
    print(f"{n} pages -> {OUT}/digital.pdf, scanned.pdf, truth.json", file=sys.stderr)


if __name__ == "__main__":
    main()
