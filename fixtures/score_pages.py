#!/usr/bin/env python3
"""Score the pipeline against hand-checked pages.

usage: python fixtures/score_pages.py eval/gold/*.json [--no-correct] [--ketab]

Each gold file names a PDF and a page and gives that page's text as blocks
("p" / "heading") plus its footnotes ("notes"). The whole book goes through OCR,
spelling and layout (all cached), so running headers are found as usual; then
only that page's lines are kept from each block. Reported:

- body CER: headings + paragraphs, in order (footnote text that leaks into
  the body counts as errors here)
- strict counts every character; relaxed ignores spaces, half-spaces,
  diacritics and dash variants, and treats Latin and Persian digits alike
- notes CER, when the gold page has footnotes and the pipeline found them
- paragraph and heading counts
"""
import json
import re
import sys
from pathlib import Path

from rapidfuzz.distance import Levenshtein

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from pdf2epub.layout import NOTE_REF, analyze  # noqa: E402
from pdf2epub.ocr import ocr_pdf  # noqa: E402
from pdf2epub.pipeline import clean  # noqa: E402

DIGITS = str.maketrans("۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩", "01234567890123456789")
MARKS = re.compile(r"[\s‌ً-ٰٟٔ-ٕـ]")


def relax(s: str) -> str:
    s = s.translate(DIGITS).replace("–", "-").replace("ـ", "-").replace("ة", "ه").replace("ۀ", "ه").replace("هٔ", "ه")
    return MARKS.sub("", s)


def cer(ref: str, hyp: str) -> float:
    return 100 * Levenshtein.distance(ref, hyp) / max(1, len(ref))


def run_page(pdf: Path, page: int, correct: bool, reader: str = "bina") -> list:
    """[(kind, text)] for the blocks with lines on `page`, keeping only that page's lines."""
    ocr = ocr_pdf(pdf, reader=reader)
    clean(ocr, pdf, spelling=correct)
    out = []
    for b in analyze(ocr):
        on_page = [l for l in b.lines if l.page == page - 1]
        if not on_page:
            continue
        if b.kind == "note" or len(on_page) == len(b.lines):
            text = NOTE_REF.sub("", b.text)  # the block's own text, without note links
        else:  # a paragraph running over the page break: just this page's lines
            text = " ".join(l.text for l in on_page)
        out.append((b.kind, text))
    return out


def main() -> None:
    files = [a for a in sys.argv[1:] if not a.startswith("--")]
    correct = "--no-correct" not in sys.argv
    reader = "ketab" if "--ketab" in sys.argv else "bina"
    totals = {"s": [0, 0], "r": [0, 0], "n": [0, 0]}
    for f in files:
        gold = json.loads(Path(f).read_text(encoding="utf-8"))
        blocks = run_page(Path(gold["pdf"]), gold["page"], correct, reader)
        body = [(k, t) for k, t in blocks if k in ("p", "heading", "title", "center")]
        notes = [t for k, t in blocks if k == "note"]
        ref = "\n".join(b["text"] for b in gold["blocks"])
        hyp = "\n".join(t for _, t in body)
        line = f"{Path(f).stem:12} body CER strict {cer(ref, hyp):5.2f}%  relaxed {cer(relax(ref), relax(hyp)):5.2f}%"
        totals["s"][0] += Levenshtein.distance(ref, hyp); totals["s"][1] += len(ref)
        totals["r"][0] += Levenshtein.distance(relax(ref), relax(hyp)); totals["r"][1] += len(relax(ref))
        if gold.get("notes"):
            nref, nhyp = relax("\n".join(gold["notes"])), relax("\n".join(notes))
            line += f"  notes {cer(nref, nhyp):6.2f}% ({len(notes)}/{len(gold['notes'])} found)"
            totals["n"][0] += Levenshtein.distance(nref, nhyp); totals["n"][1] += len(nref)
        gp = sum(b["kind"] == "p" for b in gold["blocks"]); gh = sum(b["kind"] == "heading" for b in gold["blocks"])
        line += f"  paragraphs {sum(k == 'p' for k, _ in body)}/{gp}  headings {sum(k == 'heading' for k, _ in body)}/{gh}"
        print(line)
    pct = lambda k: 100 * totals[k][0] / max(1, totals[k][1])
    print(f"{'ALL':12} body CER strict {pct('s'):5.2f}%  relaxed {pct('r'):5.2f}%  notes {pct('n'):6.2f}%")


if __name__ == "__main__":
    main()
