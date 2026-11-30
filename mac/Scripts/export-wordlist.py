#!/usr/bin/env python3
"""Export wordfreq's Persian list for the app's spelling check.

usage: .venv/bin/python mac/Scripts/export-wordlist.py

Writes mac/BargCore/Sources/BargCore/Resources/wordfreq-fa.tsv: one "word<TAB>zipf" line
per word made only of the letters the spelling check looks at (pdf2epub/correct.py
LETTERS and the zero-width non-joiner), most frequent first. The Zipf value is
exactly what wordfreq.zipf_frequency(word, "fa") returns, so the app's lookups
match the prototype. The data is CC BY-SA 4.0 (see NOTICE.md).
"""
import re
import sys
from pathlib import Path

from wordfreq import get_frequency_dict, zipf_frequency

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from pdf2epub.correct import LETTERS, ZWNJ  # noqa: E402

WORD = re.compile(f"^[{LETTERS}{ZWNJ}]+$")
OUT = Path(__file__).resolve().parents[1] / "BargCore/Sources/BargCore/Resources/wordfreq-fa.tsv"

words = [w for w in get_frequency_dict("fa", "small") if WORD.match(w) and w.strip(ZWNJ)]
rows = sorted(((w, zipf_frequency(w, "fa")) for w in words), key=lambda r: (-r[1], r[0]))
OUT.write_text("".join(f"{w}\t{z:.2f}\n" for w, z in rows if z > 0), encoding="utf-8")
print(f"{len(rows)} words -> {OUT}")
