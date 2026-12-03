"""Builds windows/Barg/Assets/Barg.ico and Barg.png from the Mac app's icon (run on a Mac: uses sips).

ICO entries are PNG-compressed, which Windows reads at every size since Vista.
"""
import struct
import subprocess
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SOURCE = ROOT / "mac/Barg/Assets.xcassets/AppIcon.appiconset/icon_512x512@2x.png"
ASSETS = ROOT / "windows/Barg/Assets"
SIZES = [16, 20, 24, 32, 40, 48, 64, 256]


def resized(size: int, folder: Path) -> bytes:
    out = folder / f"{size}.png"
    subprocess.run(["sips", "-z", str(size), str(size), str(SOURCE), "--out", str(out)], check=True, capture_output=True)
    return out.read_bytes()


with tempfile.TemporaryDirectory() as tmp:
    images = [resized(s, Path(tmp)) for s in SIZES]
    (ASSETS / "Barg.png").write_bytes(resized(256, Path(tmp)))
header = struct.pack("<HHH", 0, 1, len(images))
offset = 6 + 16 * len(images)
entries, data = b"", b""
for size, png in zip(SIZES, images):
    entries += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(png), offset + len(data))
    data += png
(ASSETS / "Barg.ico").write_bytes(header + entries + data)
