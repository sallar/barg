"""Write a right-to-left Persian EPUB 3 from layout blocks."""
from __future__ import annotations

import io
import uuid
import zipfile
from datetime import datetime, timezone
from html import escape
from pathlib import Path

from .layout import Block

CSS = """\
@namespace epub "http://www.idpf.org/2007/ops";
html { direction: rtl; }
body { font-family: "Vazirmatn", "Noto Naskh Arabic", "Geeza Pro", "Tahoma", serif;
       line-height: 1.9; margin: 0 4%; text-align: justify; }
p { margin: 0; text-indent: 1.5em; }
h1, h2, h3 { text-align: center; line-height: 1.5; margin: 2em 0 1.2em; }
h3 { font-size: 1.1em; text-align: start; margin: 1.6em 0 0.6em; }
h1 { font-size: 1.6em; }
h2 { font-size: 1.3em; }
h1 + p, h2 + p, h3 + p, p.center + p { text-indent: 0; }
p.center { text-align: center; text-indent: 0; margin: 0.6em 0; }
p.ref { text-align: start; text-indent: 0; font-size: 0.9em; line-height: 1.6; }
.title-page { text-align: center; margin-top: 30%; }
.title-page h1 { font-size: 2em; }
img.cover { display: block; max-width: 100%; max-height: 100%; margin: 0 auto; }
"""


def _xhtml(title: str, body: str, lang: str = "fa") -> str:
    return f"""<?xml version="1.0" encoding="utf-8"?>
<!DOCTYPE html>
<html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" lang="{lang}" xml:lang="{lang}" dir="rtl">
<head><meta charset="utf-8"/><title>{escape(title)}</title><link rel="stylesheet" type="text/css" href="style.css"/></head>
<body dir="rtl">
{body}
</body>
</html>
"""


def _render(blocks: list[Block], anchors: dict[int, str]) -> str:
    out = []
    for b in blocks:
        t = escape(b.text)
        if b.kind == "title":
            out.append(f"<h1>{t}</h1>")
        elif b.kind == "heading":
            out.append(f'<h{b.level} id="{anchors[id(b)]}">{t}</h{b.level}>')
        elif b.kind in ("center", "ref"):
            out.append(f'<p class="{b.kind}">{t}</p>')
        else:
            out.append(f"<p>{t}</p>")
    return "\n".join(out)


def split_chapters(blocks: list[Block]) -> list[tuple[str, list[Block]]]:
    """[(toc label, blocks)]: a title page, then one file per top-level heading."""
    chapters: list[tuple[str, list[Block]]] = []
    title = [b for b in blocks if b.kind == "title"]
    rest = [b for b in blocks if b.kind != "title"]
    if title:
        front = [b for b in rest if b.page == title[0].page]
        rest = [b for b in rest if b.page != title[0].page]
        chapters.append((title[0].text, title + front))
    levels = {b.level for b in rest if b.kind == "heading"}
    # one file per chapter; with parts above chapters, parts and chapters both start a file
    split = 2 if {1, 2} <= levels else min(levels, default=0)
    prev = None
    for b in rest:
        starts_index = b.kind == "ref" and (prev is None or prev.kind != "ref")
        if (b.kind == "heading" and b.level <= split) or starts_index or prev is None:
            chapters.append((b.text if b.kind == "heading" else "", []))
        chapters[-1][1].append(b)
        prev = b
    return chapters


def _nav(entries: list[tuple[int, str, str]]) -> str:
    """Nested <ol> from (level, href, label), levels normalized to start at 1."""
    if not entries:
        return "<ol></ol>"
    base = min(e[0] for e in entries)
    out, depth = [], 0
    for level, href, label in entries:
        level = min(level - base + 1, depth + 1)  # never skip a level: every <li> needs a link
        if level > depth:
            out.append("<ol><li>")
        else:
            out.append("</li>" + "</ol></li>" * (depth - level) + "<li>")
        depth = level
        out.append(f'<a href="{href}">{escape(label)}</a>')
    out.append("</li></ol>" * depth)
    return "".join(out)


def write_epub(blocks: list[Block], out: Path, title: str, author: str = "", cover_png: bytes | None = None,
               lang: str = "fa") -> None:
    chapters = split_chapters(blocks)
    book_id = f"urn:uuid:{uuid.uuid4()}"
    modified = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")

    files: dict[str, str | bytes] = {"style.css": CSS}
    manifest = ['<item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>',
                '<item id="css" href="style.css" media-type="text/css"/>']
    spine: list[str] = []
    toc: list[tuple[int, str, str]] = []
    anchors = {id(b): f"h{n}" for n, b in enumerate(b for b in blocks if b.kind == "heading")}
    top = min((b.level for b in blocks if b.kind == "heading"), default=1)  # title sits beside chapters, not above
    if cover_png:
        files["cover.png"] = cover_png
        files["cover.xhtml"] = _xhtml(title, f'<img class="cover" src="cover.png" alt="{escape(title)}"/>', lang)
        manifest += ['<item id="cover-image" href="cover.png" media-type="image/png" properties="cover-image"/>',
                     '<item id="cover" href="cover.xhtml" media-type="application/xhtml+xml"/>']
        spine.append('<itemref idref="cover"/>')
    for i, (label, bs) in enumerate(chapters, 1):
        name = f"chapter{i:03d}.xhtml"
        body = _render(bs, anchors)
        if bs and bs[0].kind == "title":
            body = f'<section class="title-page" epub:type="titlepage">\n{body}\n</section>'
        files[name] = _xhtml(label or title, body, lang)
        manifest.append(f'<item id="c{i}" href="{name}" media-type="application/xhtml+xml"/>')
        spine.append(f'<itemref idref="c{i}"/>')
        if bs and bs[0].kind == "title":
            toc.append((top, name, label))
        toc += [(b.level, f"{name}#{anchors[id(b)]}", b.text) for b in bs if b.kind == "heading"]

    files["nav.xhtml"] = _xhtml(title, f'<nav epub:type="toc" id="toc"><h1>فهرست</h1>\n{_nav(toc)}\n</nav>', lang)
    creator = f"<dc:creator>{escape(author)}</dc:creator>" if author else ""
    opf = f"""<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="bookid" xml:lang="{lang}" dir="rtl">
<metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
<dc:identifier id="bookid">{book_id}</dc:identifier>
<dc:title>{escape(title)}</dc:title>{creator}
<dc:language>{lang}</dc:language>
<meta property="dcterms:modified">{modified}</meta>
<meta name="primary-writing-mode" content="horizontal-rl"/>
</metadata>
<manifest>
{chr(10).join(manifest)}
</manifest>
<spine page-progression-direction="rtl">
{chr(10).join(spine)}
</spine>
</package>
"""
    container = """<?xml version="1.0" encoding="utf-8"?>
<container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
<rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles>
</container>
"""
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        z.writestr(zipfile.ZipInfo("mimetype"), "application/epub+zip", compress_type=zipfile.ZIP_STORED)
        z.writestr("META-INF/container.xml", container, compress_type=zipfile.ZIP_DEFLATED)
        z.writestr("OEBPS/content.opf", opf, compress_type=zipfile.ZIP_DEFLATED)
        for name, data in files.items():
            z.writestr(f"OEBPS/{name}", data, compress_type=zipfile.ZIP_DEFLATED)
    out.write_bytes(buf.getvalue())
