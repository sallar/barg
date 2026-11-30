"""The text steps between OCR and layout, shared by the CLI and the scorers."""
from __future__ import annotations

from pathlib import Path

from .correct import correct, drop_junk
from .latin import reread_latin
from .marks import mark_notes


def clean(ocr: dict, pdf_path: Path, spelling: bool = True) -> dict:
    """Runs every step on `ocr` in place; returns counts for reporting."""
    stats = {"junk": drop_junk(ocr), "markers": mark_notes(ocr, pdf_path), "latin": reread_latin(ocr, pdf_path)}
    stats["corrections"] = correct(ocr, pdf_path) if spelling else []
    return stats
