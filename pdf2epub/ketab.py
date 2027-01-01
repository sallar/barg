"""Ketab OCR as a reading model: its line detector and its line reader, without Bina.

Ketab OCR (https://github.com/iw4p/ketab-ocr, © 2026 iw4p) is Apache-2.0 for code and models.
The pre- and post-processing below is adapted from its `book/text_lines.py`, `book/analyze.py`
(`line_crop`) and `ocr.py`. One change: DBNet's "unclip" grows each line's minimum-area
rectangle by the same distance on every side, instead of offsetting a polygon with a clipping
library. For a rectangle the result is the same, and the apps can port it without one.

Models are downloaded from the author's Hugging Face repository at a pinned commit and checked
against SHA-256 before use (`python -m pdf2epub --reader ketab` asks for nothing more than that:
the Apache licence has no acceptance step, but the apps show it).
"""
from __future__ import annotations

import hashlib
import json
import math
import re
import sys
from pathlib import Path

import cv2
import numpy as np
import onnxruntime as ort

from .bidi import logical_from_visual, visual_label

ROOT = Path(__file__).resolve().parent.parent
MODEL_DIR = ROOT / "models" / "ketab-ocr"
REPOSITORY = "iw4p/ketab-ocr"
REVISION = "8a01638aea58d5775bf60037e722578ec5e67048"  # tag v1.9.0
FILES = {  # path in the repository -> SHA-256
    "models/v11.onnx": "6812ad819f81d79323ac140baa75259127499a076d0e6686f197bd48a3d100f0",
    "book/lines.onnx": "6e58ad7b36ebe196f8dfabc26bb5a47e2dde247d8aba0c084149a00ef67af85e",
}

# line detector (PaddleOCR PP-OCRv5 mobile, DBNet), PaddleX's defaults as Ketab uses them
LONG_SIDE = 960
THRESHOLD = 0.3       # pixel probability that counts as text
BOX_THRESHOLD = 0.6   # mean probability inside a box to keep it
UNCLIP_RATIO = 1.5    # how far to grow the shrunk text kernel back
MIN_SIZE = 3
MEAN = np.array([0.485, 0.456, 0.406], np.float32)
STD = np.array([0.229, 0.224, 0.225], np.float32)

# reader
MAX_WIDTH = 1600      # longer lines are squeezed to this width
PAD_RIGHT = 16        # blank columns after each line, as the model saw in training
BATCH_PIXELS = 0  # one line per run: Ketab reads a line slightly differently depending on what shares its batch
CROP_TOP = 0.0
DIGITS = set("۰۱۲۳۴۵۶۷۸۹0123456789")
# Symbols that aren't text for us, and what their probability counts as (None: nothing, CTC's blank).
# v11 writes U+E0F1 before a raised note number, which its author says must be taken out, and «ي»
# where the page prints two dots under a final ye, which Persian text spells «ی». Folding them in
# the reader's output keeps decoding, note numbers and the spelling check's scores in step.
FOLDS = {"\ue0f1": None, "ي": "ی"}
CROP_X, CROP_Y = 0.3, 0.0  # margins around a line box, in line heights; none above or below: the boxes already reach past the text, and more picks up strokes of the neighbouring lines


def ensure_models() -> Path:
    """Downloads the pinned model files once and checks them; returns the model folder."""
    for name, digest in FILES.items():
        path = MODEL_DIR / name
        if not path.exists() or _sha256(path) != digest:
            from huggingface_hub import hf_hub_download
            print(f"  downloading Ketab OCR {name} (Apache-2.0)…", file=sys.stderr)
            hf_hub_download(REPOSITORY, name, revision=REVISION, local_dir=MODEL_DIR)
            if _sha256(path) != digest:
                path.unlink(missing_ok=True)
                sys.exit(f"{name}: checksum mismatch, refusing to use it")
    return MODEL_DIR


def _sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def _session(path: Path) -> ort.InferenceSession:
    options = ort.SessionOptions()
    options.log_severity_level = 3
    return ort.InferenceSession(str(path), options, providers=["CPUExecutionProvider"])


class Lines:
    """Text lines on a page: axis-aligned boxes in page pixels."""

    def __init__(self, model_dir: Path):
        self.session = _session(model_dir / "book/lines.onnx")
        self.input = self.session.get_inputs()[0].name

    def detect(self, gray: np.ndarray) -> list[list[float]]:
        height, width = gray.shape
        prob = self.session.run(None, {self.input: _detector_input(gray)})[0][0, 0]
        mask = (prob > THRESHOLD).astype(np.uint8)
        n, labels, _, _ = cv2.connectedComponentsWithStats(mask, connectivity=8)
        sx, sy = width / prob.shape[1], height / prob.shape[0]
        boxes = []
        for i in range(1, n):
            ys, xs = np.nonzero(labels == i)
            if len(xs) < 4:
                continue
            (cx, cy), (w, h), angle = cv2.minAreaRect(np.stack([xs, ys], 1).astype(np.float32))
            if min(w, h) < MIN_SIZE or _mean_inside(prob, cv2.boxPoints(((cx, cy), (w, h), angle))) < BOX_THRESHOLD:
                continue
            d = w * h * UNCLIP_RATIO / (2 * (w + h))  # DBNet's unclip distance, area * ratio / perimeter
            w, h = w + 2 * d, h + 2 * d
            if min(w, h) < MIN_SIZE + 2:
                continue
            corners = cv2.boxPoints(((cx, cy), (w, h), angle))
            x0, x1 = np.clip([corners[:, 0].min() * sx, corners[:, 0].max() * sx], 0, width)
            y0, y1 = np.clip([corners[:, 1].min() * sy, corners[:, 1].max() * sy], 0, height)
            boxes.append([round(float(x0)), round(float(y0)), round(float(x1)), round(float(y1))])
        return boxes


def _detector_input(gray: np.ndarray) -> np.ndarray:
    """Long side at most LONG_SIDE, both sides multiples of 32, three channels, ImageNet normalisation."""
    h, w = gray.shape
    ratio = LONG_SIDE / max(h, w) if max(h, w) > LONG_SIDE else 1.0
    rh = max(int(round(int(h * ratio) / 32) * 32), 32)
    rw = max(int(round(int(w * ratio) / 32) * 32), 32)
    img = cv2.cvtColor(gray, cv2.COLOR_GRAY2BGR)
    if (rh, rw) != (h, w):
        img = cv2.resize(img, (rw, rh))
    img = (img.astype(np.float32) / 255.0 - MEAN) / STD
    return img.transpose(2, 0, 1)[None].astype(np.float32)


def _mean_inside(prob: np.ndarray, corners: np.ndarray) -> float:
    """Mean text probability inside a (rotated) rectangle given by its corners."""
    h, w = prob.shape
    x0, x1 = max(0, min(math.floor(corners[:, 0].min()), w - 1)), max(0, min(math.ceil(corners[:, 0].max()), w - 1))
    y0, y1 = max(0, min(math.floor(corners[:, 1].min()), h - 1)), max(0, min(math.ceil(corners[:, 1].max()), h - 1))
    mask = np.zeros((y1 - y0 + 1, x1 - x0 + 1), np.uint8)
    cv2.fillPoly(mask, (corners - [x0, y0]).reshape(1, -1, 2).astype(np.int32), 1)
    return cv2.mean(prob[y0:y1 + 1, x0:x1 + 1], mask)[0]


class Reader:
    """Reads line images. Also scores how likely a line image is to say a given text, for the
    spelling check (the same interface as Bina's reader there)."""

    def __init__(self, model_dir: Path):
        self.session = _session(model_dir / "models/v11.onnx")
        meta = self.session.get_modelmeta().custom_metadata_map
        self.alphabet = json.loads(meta["alphabet"])
        self.ids = {c: i + 1 for i, c in enumerate(self.alphabet)}
        self.line_height = int(meta.get("line_height", 48))
        self.folds = [(self.ids[c], self.ids.get(to, 0)) for c, to in FOLDS.items() if c in self.ids]

    def read(self, gray: np.ndarray, boxes) -> list[tuple[str, float]]:
        """[(logical text, confidence)] for each box, confidence = mean peak probability per letter."""
        inputs = [self._input(gray, b) for b in boxes]
        out: list[tuple[str, float]] = [("", 0.0)] * len(inputs)
        for batch in _batches(inputs):
            for i, lp in zip(batch, self._logprobs(inputs, batch)):
                visual, conf = self._decode(lp)
                out[i] = (tidy(logical_from_visual(visual.strip()).strip()), conf)
        return out

    def logprobs(self, gray: np.ndarray, box) -> np.ndarray:
        x = [self._input(gray, box)]
        return self._logprobs(x, [0])[0]

    def score(self, lp: np.ndarray, text: str) -> float:
        from .correct import _ctc_logprob
        visual = visual_label(text)
        if any(c not in self.ids for c in visual):
            return -math.inf
        return _ctc_logprob(lp, [self.ids[c] for c in visual])

    def _input(self, gray: np.ndarray, box) -> np.ndarray:
        return self._input_and_frame_x(gray, box)[0]

    def mark_numbers(self, gray: np.ndarray, box, marks, top: float = 0.15) -> list[str]:
        """The digits printed at each raised mark ("" where there are none). The line is read again
        with a margin above it, so the raised numbers are in the crop, and the reader's frame
        positions show which digits sit over each mark."""
        global CROP_TOP
        saved, CROP_TOP = CROP_TOP, top
        try:
            x, frame_x = self._input_and_frame_x(gray, box)
        finally:
            CROP_TOP = saved
        lp = self._logprobs([x], [0])[0]
        best, read, previous = lp.argmax(-1), [], 0
        for t, k in enumerate(best):
            if k != 0 and k != previous:
                read.append((frame_x(t), self.alphabet[k - 1]))
            previous = k
        h = box[3] - box[1]
        return ["".join(c for cx, c in read if c in DIGITS and mx - 0.3 * h <= cx <= mx + mw + 0.3 * h)
                for mx, _, mw, _ in marks]

    def _input_and_frame_x(self, gray: np.ndarray, box):
        """Ketab's line crop and preprocessing (margins, cut oversized blank margins, 48 px high,
        ink = 1), and a function from an output frame to its x on the page."""
        height, width = gray.shape
        h = max(4.0, box[3] - box[1])
        x0 = int(max(0, box[0] - CROP_X * h))
        crop = gray[int(max(0, box[1] - CROP_TOP * h)):int(min(height, box[3] + CROP_Y * h)),
                    x0:int(min(width, box[2] + CROP_X * h))]
        crop, left = _trim_margins(crop)
        ch, cw = crop.shape
        new_width = max(8, min(MAX_WIDTH, round(cw * self.line_height / ch)))
        resized = cv2.resize(crop, (new_width, self.line_height), interpolation=cv2.INTER_AREA)
        frame_x = lambda t: x0 + left + (4 * t + 2) * cw / new_width  # 4 input columns per output frame
        return 1.0 - resized.astype(np.float32) / 255.0, frame_x

    def read_with_marks(self, gray: np.ndarray, box, marks, placeholders: str = "⁂⁑※") -> str:
        """The line's reading with a placeholder where each mark (x, y, w, h in page pixels) sits:
        the first mark's placeholder is placeholders[0], and so on."""
        x, frame_x = self._input_and_frame_x(gray, box)
        lp = self._logprobs([x], [0])[0]
        best, visual, previous = lp.argmax(-1), [], 0
        for t, k in enumerate(best):
            if k != 0 and k != previous:
                visual.append((frame_x(t), self.alphabet[k - 1]))
            previous = k
        visual += [(mx + mw / 2, placeholders[i]) for i, (mx, _, mw, _) in enumerate(marks)]
        visual.sort(key=lambda v: v[0])
        return tidy(logical_from_visual("".join(c for _, c in visual).strip()).strip())

    def _logprobs(self, inputs, batch) -> list[np.ndarray]:
        width = -(-(max(inputs[i].shape[1] for i in batch) + PAD_RIGHT) // 4) * 4
        x = np.zeros((len(batch), 1, self.line_height, width), np.float32)
        for row, i in enumerate(batch):
            x[row, 0, :, :inputs[i].shape[1]] = inputs[i]
        widths = np.array([inputs[i].shape[1] for i in batch], np.int64)
        lp, lengths = self.session.run(None, {"image": x, "widths": widths})
        for symbol, to in self.folds:
            lp[..., to] = np.logaddexp(lp[..., to], lp[..., symbol])
            lp[..., symbol] = -np.inf
        return [lp[row, :lengths[row]] for row in range(len(batch))]

    def _decode(self, lp: np.ndarray) -> tuple[str, float]:
        """Greedy CTC (class 0 is the blank): left-to-right string and mean peak probability per letter."""
        best, probs = lp.argmax(-1), np.exp(lp.max(-1))
        chars, conf, previous = [], [], 0
        for k, p in zip(best, probs):
            if k != 0 and k != previous:
                chars.append(self.alphabet[k - 1]); conf.append(float(p))
            elif k != 0:
                conf[-1] = max(conf[-1], float(p))
            previous = k
        return "".join(chars), (float(np.mean(conf)) if conf else 0.0)


# Ketab often reads the printed «هٔ» (he with a small hamza: «رسالهٔ», «ترجمهٔ») as the Arabic
# «ة», «ةٔ» or «هة» at the end of a word. In 16 of 16 sampled cases in a test book the page
# printed «هٔ»; Arabic «ة» at the end of a word is rare in Persian text.
HE_HAMZA = re.compile(r"(?:هة|ةٔ|ة)(?=$|[\s.,،؛:!?؟»«)\]])")
HE_BEFORE_ZWNJ = re.compile(r"(?:هة|ةٔ|ة)(?=\u200c)")  # «ترجمة‌ای» is «ترجمه‌ای»: no hamza before a suffix


def persian_he(text: str) -> str:
    return HE_HAMZA.sub("هٔ", HE_BEFORE_ZWNJ.sub("ه", text))


# A footnote that opens with a Latin word comes out of the bidi step as «Euclid .۴ از…» for the
# printed «۴. Euclid از…» (23 lines in two books, against 2 with Bina)
LATIN_FIRST = re.compile(r"^\s*([A-Za-z][^\s]*(?:\s+[A-Za-z][^\s]*)*)\s+\.([0-9۰-۹]{1,2})\s+")


def tidy(text: str) -> str:
    """Ketab's reading as printed: «هٔ» for its «ة», and a note's number before a Latin first word."""
    return LATIN_FIRST.sub(r"\2. \1 ", persian_he(text))


def _trim_margins(gray: np.ndarray, vertical: float = 0.6, horizontal: float = 1.5) -> tuple[np.ndarray, int]:
    """Cut blank margins larger than `vertical` / `horizontal` times the text height; also
    returns how many columns were cut on the left."""
    if gray.size == 0:
        return np.full((8, 8), 255, np.uint8), 0
    lo, hi = int(gray.min()), int(gray.max())
    if hi - lo < 40:
        return gray, 0
    ink = gray < (lo + hi) / 2
    rows, cols = np.flatnonzero(ink.any(axis=1)), np.flatnonzero(ink.any(axis=0))
    top, bottom, left, right = rows[0], rows[-1] + 1, cols[0], cols[-1] + 1
    th = bottom - top
    pv, ph = max(2, int(round(vertical * th))), max(2, int(round(horizontal * th)))
    x0 = max(0, left - ph)
    return gray[max(0, top - pv):bottom + pv, x0:right + ph], x0


def _batches(inputs: list[np.ndarray]):
    order = sorted(range(len(inputs)), key=lambda i: inputs[i].shape[1])
    start = 0
    while start < len(order):
        end = start + 1
        while end < len(order) and (end - start + 1) * inputs[order[end]].shape[1] <= BATCH_PIXELS:
            end += 1
        yield order[start:end]
        start = end
