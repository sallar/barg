import Foundation

/// Writes a right-to-left Persian EPUB 3 from layout blocks (port of `pdf2epub/epub.py`):
/// one file per chapter, a nested table of contents, and optionally the first page as the cover.
enum EPUBWriter {
    static let css = """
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
        a.noteref { text-decoration: none; font-size: 0.75em; vertical-align: super; line-height: 0; }
        aside.note, p.note { font-size: 0.85em; line-height: 1.6; text-indent: 0; margin: 0.3em 0; }
        aside.note p { text-indent: 0; margin: 0; }
        .title-page { text-align: center; margin-top: 30%; }
        .title-page h1 { font-size: 2em; }
        img.cover { display: block; max-width: 100%; max-height: 100%; margin: 0 auto; }

        """

    static func write(_ blocks: [Block], to url: URL, title: String, author: String = "", coverPNG: Data? = nil,
                      language: String = "fa") throws {
        let chapters = splitChapters(blocks)
        let headings = blocks.indices.filter { blocks[$0].kind == .heading }
        let anchors = Dictionary(uniqueKeysWithValues: headings.enumerated().map { ($1, "h\($0)") })
        let top = headings.map { blocks[$0].level }.min() ?? 1  // the title sits beside chapters, not above

        var files: [(String, Data)] = [("style.css", Data(css.utf8))]
        var manifest = [#"<item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>"#,
                        #"<item id="css" href="style.css" media-type="text/css"/>"#]
        var spine: [String] = []
        var toc: [(level: Int, href: String, label: String)] = []
        if let coverPNG {
            files.append(("cover.png", coverPNG))
            files.append(("cover.xhtml", Data(xhtml(title, #"<img class="cover" src="cover.png" alt="\#(escape(title))"/>"#, language).utf8)))
            manifest += [#"<item id="cover-image" href="cover.png" media-type="image/png" properties="cover-image"/>"#,
                         #"<item id="cover" href="cover.xhtml" media-type="application/xhtml+xml"/>"#]
            spine.append(#"<itemref idref="cover"/>"#)
        }
        let names = chapters.indices.map { String(format: "chapter%03d.xhtml", $0 + 1) }
        var noteFiles: [String: String] = [:]
        for (name, chapter) in zip(names, chapters) {
            for i in chapter.blocks where blocks[i].kind == .note { noteFiles[blocks[i].note] = name }
        }
        let referenced = Set(blocks.filter { $0.kind != .note }.flatMap { noteIDs(in: $0.text) })
        for (n, chapter) in chapters.enumerated() {
            let i = n + 1
            let name = names[n]
            let isTitlePage = chapter.blocks.first.map { blocks[$0].kind == .title } ?? false
            var body = render(chapter.blocks.map { blocks[$0] }, anchors: chapter.blocks.map { anchors[$0] },
                              noteFiles: noteFiles, referenced: referenced, file: name)
            if isTitlePage { body = "<section class=\"title-page\" epub:type=\"titlepage\">\n\(body)\n</section>" }
            files.append((name, Data(xhtml(chapter.label.isEmpty ? title : chapter.label, body, language).utf8)))
            manifest.append(#"<item id="c\#(i)" href="\#(name)" media-type="application/xhtml+xml"/>"#)
            spine.append(#"<itemref idref="c\#(i)"/>"#)
            if isTitlePage { toc.append((top, name, chapter.label)) }
            toc += chapter.blocks.filter { blocks[$0].kind == .heading }.map { (blocks[$0].level, "\(name)#\(anchors[$0]!)", blocks[$0].plainText) }
        }
        files.append(("nav.xhtml", Data(xhtml(title, "<nav epub:type=\"toc\" id=\"toc\"><h1>فهرست</h1>\n\(nav(toc))\n</nav>", language).utf8)))

        let modified = ISO8601DateFormatter().string(from: Date())
        let creator = author.isEmpty ? "" : "<dc:creator>\(escape(author))</dc:creator>"
        let opf = """
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="bookid" xml:lang="\(language)" dir="rtl">
            <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
            <dc:identifier id="bookid">urn:uuid:\(UUID().uuidString.lowercased())</dc:identifier>
            <dc:title>\(escape(title))</dc:title>\(creator)
            <dc:language>\(language)</dc:language>
            <meta property="dcterms:modified">\(modified)</meta>
            <meta name="primary-writing-mode" content="horizontal-rl"/>
            </metadata>
            <manifest>
            \(manifest.joined(separator: "\n"))
            </manifest>
            <spine page-progression-direction="rtl">
            \(spine.joined(separator: "\n"))
            </spine>
            </package>

            """
        let container = """
            <?xml version="1.0" encoding="utf-8"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
            <rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles>
            </container>

            """
        var zip = ZipArchive()
        zip.add("mimetype", Data("application/epub+zip".utf8), compress: false)  // first and stored, as EPUB requires
        zip.add("META-INF/container.xml", Data(container.utf8))
        zip.add("OEBPS/content.opf", Data(opf.utf8))
        for (name, data) in files { zip.add("OEBPS/\(name)", data) }
        try zip.finished().write(to: url, options: .atomic)
    }

    /// (table-of-contents label, block indices): a title page, then one file per top-level heading.
    static func splitChapters(_ blocks: [Block]) -> [(label: String, blocks: [Int])] {
        var chapters: [(label: String, blocks: [Int])] = []
        var rest = blocks.indices.filter { blocks[$0].kind != .title }
        if let title = blocks.indices.first(where: { blocks[$0].kind == .title }) {
            let page = blocks[title].page
            chapters.append((blocks[title].plainText, [title] + rest.filter { blocks[$0].page == page }))
            rest = rest.filter { blocks[$0].page != page }
        }
        let levels = Set(rest.filter { blocks[$0].kind == .heading }.map { blocks[$0].level })
        // One file per chapter; with parts above chapters, parts and chapters both start a file.
        let split = levels.isSuperset(of: [1, 2]) ? 2 : levels.min() ?? 0
        var previous: Block?
        for i in rest {
            let b = blocks[i]
            let startsIndex = b.kind == .ref && previous?.kind != .ref
            if (b.kind == .heading && b.level <= split) || startsIndex || previous == nil {
                chapters.append((b.kind == .heading ? b.plainText : "", []))
            }
            chapters[chapters.count - 1].blocks.append(i)
            previous = b
        }
        return chapters
    }

    private static func render(_ blocks: [Block], anchors: [String?], noteFiles: [String: String], referenced: Set<String>,
                               file: String) -> String {
        // Note references in the text become links to the note, in this file or another.
        func text(_ b: Block) -> String {
            let escaped = escape(b.text)
            var out = "", rest = escaped[...]
            for m in Layout.noteRef.matches(in: escaped, range: NSRange(escaped.startIndex..., in: escaped)) {
                let whole = Range(m.range, in: escaped)!, id = String(escaped[Range(m.range(at: 1), in: escaped)!])
                let href = noteFiles[id] == file ? "#\(id)" : "\(noteFiles[id] ?? "")#\(id)"
                out += escaped[rest.startIndex..<whole.lowerBound]
                out += #"<a class="noteref" epub:type="noteref" href="\#(href)" id="ref-\#(id)">\#(Layout.noteNumber(id))</a>"#
                rest = escaped[whole.upperBound...]
            }
            return out + rest
        }
        return zip(blocks, anchors).map { b, anchor in
            let t = text(b)
            switch b.kind {
            case .title: return "<h1>\(t)</h1>"
            case .heading: return "<h\(b.level) id=\"\(anchor!)\">\(t)</h\(b.level)>"
            case .center, .ref: return "<p class=\"\(b.kind.rawValue)\">\(t)</p>"
            case .p: return "<p>\(t)</p>"
            case .note:
                let label = "\(Layout.noteNumber(b.note)). \(t)"
                return referenced.contains(b.note)
                    // Shown as a pop-up by readers that support EPUB footnotes.
                    ? #"<aside class="note" epub:type="footnote" id="\#(b.note)"><p dir="auto">\#(label)</p></aside>"#
                    // No marker was found in the text: keep the note visible where it was.
                    : #"<p class="note" dir="auto" id="\#(b.note)">\#(label)</p>"#
            }
        }.joined(separator: "\n")
    }

    private static func noteIDs(in text: String) -> [String] {
        Layout.noteRef.matches(in: text, range: NSRange(text.startIndex..., in: text)).map { String(text[Range($0.range(at: 1), in: text)!]) }
    }

    /// Nested `<ol>` from (level, href, label), levels normalized to start at 1.
    private static func nav(_ entries: [(level: Int, href: String, label: String)]) -> String {
        guard let base = entries.map(\.level).min() else { return "<ol></ol>" }
        var out = "", depth = 0
        for entry in entries {
            let level = min(entry.level - base + 1, depth + 1)  // never skip a level: every <li> needs a link
            if level > depth {
                out += "<ol><li>"
            } else {
                out += "</li>" + String(repeating: "</ol></li>", count: depth - level) + "<li>"
            }
            depth = level
            out += "<a href=\"\(entry.href)\">\(escape(entry.label))</a>"
        }
        return out + String(repeating: "</li></ol>", count: depth)
    }

    private static func xhtml(_ title: String, _ body: String, _ language: String) -> String {
        """
        <?xml version="1.0" encoding="utf-8"?>
        <!DOCTYPE html>
        <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" lang="\(language)" xml:lang="\(language)" dir="rtl">
        <head><meta charset="utf-8"/><title>\(escape(title))</title><link rel="stylesheet" type="text/css" href="style.css"/></head>
        <body dir="rtl">
        \(body)
        </body>
        </html>

        """
    }

    /// Python's `html.escape`.
    static func escape(_ text: String) -> String {
        var out = ""
        for c in text.unicodeScalars {
            switch c {
            case "&": out += "&amp;"
            case "<": out += "&lt;"
            case ">": out += "&gt;"
            case "\"": out += "&quot;"
            case "'": out += "&#x27;"
            default: out.unicodeScalars.append(c)
            }
        }
        return out
    }
}
