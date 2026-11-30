#!/usr/bin/env python3
"""Score an EPUB made by pdf2epub against a fixture's truth.json.

usage: python fixtures/score.py book.epub fixtures/out/truth.json

CER is the character error rate of the body text (headings and paragraphs, in
order). "strict" compares exactly; "relaxed" ignores spaces and zero-width
non-joiners and treats Latin and Persian digits alike, like most OCR benchmarks.
"""
import json
import re
import sys
import zipfile
from html import unescape

from rapidfuzz.distance import Levenshtein

DIGITS = str.maketrans("۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩", "01234567890123456789")


def epub_blocks(path: str) -> list[tuple[str, str]]:
    z = zipfile.ZipFile(path)
    out = []
    for name in sorted(n for n in z.namelist() if re.search(r"chapter\d+\.xhtml$", n)):
        for tag, text in re.findall(r"<(h[1-3]|p)[^>]*>(.*?)</\1>", z.read(name).decode("utf-8"), re.S):
            out.append(("heading" if tag != "p" else "p", unescape(re.sub(r"<[^>]+>", "", text)).strip()))
    return out


def cer(ref: str, hyp: str) -> float:
    return 100 * Levenshtein.distance(ref, hyp) / max(1, len(ref))


def relax(s: str) -> str:
    return re.sub(r"[\s‌]", "", s.translate(DIGITS))


def main() -> None:
    got = epub_blocks(sys.argv[1])
    truth = json.load(open(sys.argv[2], encoding="utf-8"))
    want = [("heading", truth["title"])]
    for ch in truth["chapters"]:
        want += [("heading", ch["title"])] + [("p", p) for p in ch["paragraphs"]]
    got_body = [t for k, t in got if t != "متن آزمایشی"]  # the fixture's author line

    ref, hyp = "\n".join(t for _, t in want), "\n".join(got_body)
    paras_ok = sum(1 for k, t in want if k == "p" and any(k2 == "p" and Levenshtein.normalized_similarity(t, t2) > .85 for k2, t2 in got))
    heads_ok = sum(1 for k, t in want if k == "heading" and any(k2 == "heading" and Levenshtein.normalized_similarity(t, t2) > .8 for k2, t2 in got))
    n_p, n_h = sum(k == "p" for k, _ in want), sum(k == "heading" for k, _ in want)

    print(f"CER strict  {cer(ref, hyp):5.2f}%")
    print(f"CER relaxed {cer(relax(ref), relax(hyp)):5.2f}%")
    print(f"paragraphs  {paras_ok}/{n_p} matched  (EPUB has {sum(k == 'p' for k, _ in got)})")
    print(f"headings    {heads_ok}/{n_h} matched  (EPUB has {sum(k == 'heading' for k, _ in got)})")


if __name__ == "__main__":
    main()
