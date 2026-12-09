import Foundation

/// A piece of book structure (port of `pdf2epub/layout.py`).
public struct Block: Sendable, Encodable {
    public enum Kind: String, Sendable, Encodable {
        case title, heading, p, center
        case ref   // an index or table-of-contents line
        case note  // a footnote; `level` is its number
    }

    public var kind: Kind
    public var text: String
    public let page: Int
    public var level: Int = 0  // 1–3 for headings
    var lines: [LayoutLine]
    var note = ""  // a note's id, which the text's note references point to

    /// The text without note references, for labels (table of contents, titles, the app's contents list).
    public var plainText: String {
        // On code points: a space followed by a half-space or a vowel mark is one Swift Character,
        // and splitting on Character whitespace would drop the mark.
        Layout.collapseWhitespace(Layout.noteRef.stringByReplacingMatches(in: text, range: NSRange(text.startIndex..., in: text), withTemplate: ""))
    }

    /// The prototype's `--dump-layout` shape, with 1-based page numbers.
    public func encode(to encoder: Encoder) throws {
        enum Key: String, CodingKey { case kind, level, page, text }
        var c = encoder.container(keyedBy: Key.self)
        try c.encode(kind, forKey: .kind); try c.encode(level, forKey: .level)
        try c.encode(page + 1, forKey: .page); try c.encode(text, forKey: .text)
    }
}

struct LayoutLine: Sendable {
    let id: Int  // position in the book, for rules that remember a line
    let page: Int
    let x0, y0, x1, y1: Double
    var text: String  // a footnote line read «ا.» is rewritten «۱.»

    var h: Double { y1 - y0 }
    var cy: Double { (y0 + y1) / 2 }
}

/// Turns OCR lines (boxes and text, per page) into book structure. Every rule is relative to the
/// body text's line height, so it works at any resolution:
///
/// - Running headers and footers: lines near the top or bottom edge that repeat across pages
///   (ignoring digits), short numbered lines set apart there («مقدمه ۵»), and lone page numbers,
///   are dropped.
/// - Footnotes: numbered lines at the foot of a page, set smaller or apart from the text, become
///   notes; their markers in the text («است.۱», or the marker the OCR step leaves where it erased
///   a superscript) become links.
/// - Headings: lines clearly taller than body text, not full width.
/// - Title page: a first page with no body text; its tallest line is the title.
/// - Paragraphs (right to left): a new paragraph starts when a line is indented from the right
///   margin, when the previous line stopped well short of the left margin, or after a
///   larger-than-usual vertical gap. A paragraph that runs over a page break is joined back.
enum Layout {
    static let edge = 0.08           // top/bottom fraction of the page where headers and footers live
    static let repeatShare = 0.3     // share of pages a header must appear on
    static let headingHeight = 1.25  // heading if line height ≥ this × body line height
    static let titleHeight = 2.0     // top-level heading (h1) at or above this
    static let indent = 0.8          // first-line indent, in body line heights
    static let short = 1.5           // previous line ends this far before the left margin → paragraph end
    static let gap = 1.7             // vertical gap, in median line pitches, that breaks a block
    static let subheadingHeight = 1.05  // subheading: one line at least this × body height ...
    static let subheadingGap = 2.0      // ... with this × the normal space between lines above and below
    static let titlePageLines = 12   // a first page with a heading and at most this many lines is a title page
    static let referenceShare = 0.5  // a page where this share of lines ends in a page number is a TOC or index
    static let sentenceEnd = Set(".!?؟:؛،»\"…۰-–—)".unicodeScalars)
    static let headerRepeat = 3.0    // an edge line repeated on this many pages is a running header, whatever the book's length
    static let noteHeight = 0.85     // footnote lines are set at most this × the page's text line height ...
    static let notePitch = 0.88      // ... or their letters are this × narrower than the page's (box heights vary with tall letters) ...
    /// Left by the OCR step where it erased a superscript note marker.
    static let superscript: Unicode.Scalar = "\u{E000}"
    /// A link to a note, as layout writes it into block text: U+E001, the note's id, U+E002.
    static let noteRef = try! NSRegularExpression(pattern: "\u{E001}([^\u{E002}]+)\u{E002}")

    private static let digits = try! NSRegularExpression(pattern: "[0-9۰-۹٠-٩]")
    static let noteStart = try! NSRegularExpression(pattern: "^\\s*([0-9۰-۹]{1,2})\\s*[.\\-)–]\\s*")  // ... or start with «۱.» / «1.»
    static let noteInside = try! NSRegularExpression(pattern: "[.)»]\\s+[0-9۰-۹]{1,2}\\s*\\.\\s")  // ... or start a note after one ends («است. ۲. نام»)
    static let noteOne = try! NSRegularExpression(pattern: "^\\s*ا\\s*\\.\\s")  // «۱.» read as «ا.» at the start of a small line
    static let noteSplit = try! NSRegularExpression(pattern: "(?:^|(?<=\\s)|(?<=[^\\s0-9۰-۹]))([0-9۰-۹]{1,2})\\s*[.,\\-)–]\\s+")
    private static let part = try! NSRegularExpression(pattern: "^\\s*(قسمت|بخش|دفتر|جلد)[\\s\u{200C}]")
    private static let chapter = try! NSRegularExpression(pattern: "^\\s*(فصل|باب|گفتار)[\\s\u{200C}]")
    private static let label = try! NSRegularExpression(pattern: "^\\s*(قسمت|بخش|دفتر|جلد|فصل|باب|گفتار)[\\s\u{200C}]")
    // «فصل اول», «فصل‌سوم»
    private static let labelOnly = try! NSRegularExpression(pattern: "^\\s*(قسمت|بخش|دفتر|جلد|فصل|باب|گفتار)[\\s\u{200C}]*\\S+(\\s+\\S+)?\\s*$")
    private static let kashida = try! NSRegularExpression(pattern: "(?<=\\S)[_ـ]+(?=\\S)|[_ـ]{2,}")  // the reader marks long kashidas as "_"
    private static let arabicToPersian: [Unicode.Scalar: Unicode.Scalar] = {
        var map: [Unicode.Scalar: Unicode.Scalar] = ["ي": "ی", "ى": "ی", "ك": "ک"]
        for i in 0..<10 { map[Unicode.Scalar(0x660 + i)!] = Unicode.Scalar(0x6F0 + i)! }
        return map
    }()

    static func cleanText(_ text: String) -> String {
        let translated = String(scalars: text.unicodeScalars.map { arabicToPersian[$0] ?? $0 })
        // One form for he with hamza (Bina writes «ۀٔ» or «ۀ»). On code points: «ۀ» is precomposed, and
        // Foundation's canonical matching would also find «ە» + hamza.
        var scalars = Array(replacing(kashida, in: translated, with: "").unicodeScalars)
        for (old, new) in [(["\u{06C0}", "\u{0654}"], ["\u{0647}", "\u{0654}"]), (["\u{06C0}"], ["\u{0647}", "\u{0654}"])] as [([Unicode.Scalar], [Unicode.Scalar])] {
            var out: [Unicode.Scalar] = [], i = 0
            while i < scalars.count {
                if i + old.count <= scalars.count && Array(scalars[i..<(i + old.count)]) == old { out += new; i += old.count } else { out.append(scalars[i]); i += 1 }
            }
            scalars = out
        }
        return collapseWhitespace(String(scalars: scalars))
    }

    static func analyze(_ pages: [OCRPage]) -> [Block] {
        let sizes = pages.map { (width: Double($0.width), height: Double($0.height)) }
        var nextID = 0
        let read = pages.enumerated().map { i, page in
            page.lines.compactMap { line -> LayoutLine? in
                let text = cleanText(line.text)
                guard !text.isEmpty else { return nil }
                nextID += 1
                return LayoutLine(id: nextID, page: i, x0: line.box.x0, y0: line.box.y0, x1: line.box.x1, y1: line.box.y1, text: text)
            }
        }
        let (lines, notes) = splitNotes(dropHeadersAndFooters(read, sizes: sizes))
        let allLines = lines.flatMap { $0 }
        guard !allLines.isEmpty else { return [] }
        let bodyHeight = median(allLines.map(\.h))
        let pitches = lines.flatMap { page in zip(page, page.dropFirst()).map { $1.y0 - $0.y0 } }.filter { $0 > 0 && $0 < 4 * bodyHeight }
        let pitch = pitches.isEmpty ? 2 * bodyHeight : median(pitches)
        let margins = Self.margins(lines, bodyHeight: bodyHeight)
        // The page's own text line height and line gap: scans vary from page to page.
        let pageHeight = lines.map { $0.isEmpty ? bodyHeight : median($0.map(\.h)) }
        let pageGap = lines.map { page -> Double in
            let gaps = zip(page, page.dropFirst()).map { $1.y0 - $0.y1 }.filter { $0 >= 0 && $0 < 2 * bodyHeight }
            return gaps.isEmpty ? pitch - bodyHeight : max(median(gaps), 1)
        }

        func isHeading(_ l: LayoutLine) -> Bool {
            let (left, right) = margins[l.page]
            // A heading doesn't end a sentence: a short last line («نمی‌کردم.») can look tall when the
            // detector's box takes in its tall letters.
            var text = Array(l.text.unicodeScalars)
            while let last = text.last, last.properties.isWhitespace || isNoteDigit(last) || last == superscript { text.removeLast() }
            return l.h >= headingHeight * bodyHeight && (l.x1 - l.x0) < 0.85 * (right - left)
                && !(text.last.map { ".،؛".unicodeScalars.contains($0) } ?? false)
        }
        func isCentered(_ l: LayoutLine) -> Bool {
            let (left, right) = margins[l.page]
            let (gl, gr) = (l.x0 - left, right - l.x1)
            return gl > 2 * bodyHeight && gr > 2 * bodyHeight && abs(gl - gr) < 1.5 * bodyHeight
        }
        // Index and table-of-contents pages: most lines end in a page number. Kept line by line
        // (page numbers mean nothing in a reflowed book, but the entries are worth having).
        func endsInNumber(_ l: LayoutLine) -> Bool {
            guard let last = trimmingTrailing(l.text, in: Set(" .،,)".unicodeScalars)).unicodeScalars.last else { return false }
            return matches(digits, String(last))
        }
        let referencePages = Set(lines.indices.filter { i in
            lines[i].count >= 6 && Double(lines[i].filter(endsInNumber).count) >= referenceShare * Double(lines[i].count)
        })

        var blocks: [Block] = []
        var previous: LayoutLine?
        var wideBefore: Set<Int> = []  // lines that start a block after a wide gap
        for l in allLines {
            if referencePages.contains(l.page) {
                blocks.append(Block(kind: .ref, text: l.text, page: l.page, lines: [l]))
                previous = nil
                continue
            }
            let right = margins[l.page].right
            if isHeading(l) {
                let level = l.h >= titleHeight * bodyHeight ? 1 : 2
                if let last = blocks.last, last.kind == .heading, last.page == l.page {
                    let wrapped = l.y0 - last.lines.last!.y1 < 0.8 * pitch
                    // A heading wrapped over two lines, or a small label above a title ("فصل اول" / "...").
                    if wrapped || l.h >= 0.9 * last.lines.last!.h {
                        blocks[blocks.count - 1].text += (wrapped ? " " : ": ") + l.text
                        blocks[blocks.count - 1].lines.append(l)
                        blocks[blocks.count - 1].level = min(last.level, level)
                        previous = nil
                        continue
                    }
                }
                blocks.append(Block(kind: .heading, text: l.text, page: l.page, level: level, lines: [l]))
                previous = nil
                continue
            }
            if isCentered(l) && (previous == nil || previous!.page != l.page || l.y0 - previous!.y1 > 0.8 * pitch) {
                blocks.append(Block(kind: .center, text: l.text, page: l.page, lines: [l]))
                previous = nil
                continue
            }
            let startsParagraph: Bool
            if let prev = previous {
                let prevIsShort = prev.x0 - margins[prev.page].left > short * pageHeight[prev.page]
                startsParagraph = right - l.x1 > indent * pageHeight[l.page]
                    // A short line ends a paragraph only if it also ends a sentence
                    // (a long kashida can make a mid-paragraph line look short).
                    || (prevIsShort && endsSentence(prev.text))
                    || (prev.page == l.page && l.y0 - prev.y0 > gap * pitch)
                    // A short one-line block that began after a wide gap is probably a heading set
                    // at text size: don't run the next line into it.
                    || (blocks[blocks.count - 1].kind == .p && blocks[blocks.count - 1].lines.count == 1
                        && wideBefore.contains(prev.id) && prevIsShort && !endsSentence(prev.text))
            } else {
                startsParagraph = true
            }
            if startsParagraph {
                blocks.append(Block(kind: .p, text: l.text, page: l.page, lines: [l]))
                if let prev = previous, prev.page == l.page, l.y0 - prev.y1 > 4 * pageGap[l.page] { wideBefore.insert(l.id) }
            } else {
                blocks[blocks.count - 1].text += " " + l.text
                blocks[blocks.count - 1].lines.append(l)
            }
            previous = l
        }

        findSubheadings(&blocks, bodyHeight: bodyHeight, pitch: pitch, pageGap: pageGap)
        blocks = structure(blocks)
        linkNotes(&blocks, notes: notes)
        blocks = placeNotes(blocks, notes: notes)

        // Title page: the first page has a heading and only a few lines; its tallest line is the
        // title, the rest (author, dedication) stay centred.
        let first = blocks.indices.filter { blocks[$0].page == 0 }
        if !first.isEmpty && first.contains(where: { blocks[$0].kind == .heading })
            && first.reduce(0, { $0 + blocks[$1].lines.count }) <= titlePageLines {
            var tallest = first[0]
            for i in first where blocks[i].lines.map(\.h).max()! > blocks[tallest].lines.map(\.h).max()! { tallest = i }
            for i in first {
                (blocks[i].kind, blocks[i].level) = i == tallest ? (.title, 1) : (.center, 0)
            }
        }
        return blocks
    }

    private static func dropHeadersAndFooters(_ pages: [[LayoutLine]], sizes: [(width: Double, height: Double)]) -> [[LayoutLine]] {
        func atEdge(_ l: LayoutLine) -> Bool {
            let height = sizes[l.page].height
            return l.cy < edge * height || l.cy > (1 - edge) * height
        }
        func key(_ l: LayoutLine) -> [Unicode.Scalar] {
            replacing(digits, in: l.text, with: "").unicodeScalars.filter { $0 != " " }
        }
        let edgeLines = pages.enumerated().flatMap { p, page in
            page.enumerated().filter { atEdge($0.element) }.map { (page: p, index: $0.offset, key: key($0.element)) }
        }
        // A clear gap between the line and the nearest text line.
        func setApart(page: Int, index: Int) -> Bool {
            let p = pages[page], l = p[index]
            let near = [index > 0 ? p[index - 1] : nil, index + 1 < p.count ? p[index + 1] : nil].compactMap { $0 }
            let gap = near.map { max($0.y0 - l.y1, l.y0 - $0.y1) }.min() ?? 1e9
            return gap > 0.5 * l.h
        }
        let need = min(max(2, repeatShare * Double(pages.count)), headerRepeat)
        var keep = pages.map { [Bool](repeating: true, count: $0.count) }
        for line in edgeLines {
            let words = Self.words(pages[line.page][line.index].text)
            let numbered = contains(digits, String(words.first! + words.last!))
            let repeats = edgeLines.filter { $0.page != line.page && Fuzzy.ratio(line.key, $0.key) >= 85 }.count
            if line.key.isEmpty                                    // a lone page number
                || Double(repeats + 1) >= need
                || (numbered && words.count <= 6 && setApart(page: line.page, index: line.index)) {  // «مقدمه ۵», «۱۲ فصل دوم»
                keep[line.page][line.index] = false
            }
        }
        return pages.enumerated().map { p, page in page.indices.filter { keep[p][$0] }.map { page[$0] } }
    }

    /// (left, right) text margins per page. Pages with few lines borrow the margins of other pages
    /// with the same parity (books mirror margins).
    private static func margins(_ pages: [[LayoutLine]], bodyHeight: Double) -> [(left: Double, right: Double)] {
        func measure(_ lines: [LayoutLine]) -> (left: Double, right: Double)? {
            let body = lines.filter { $0.h < headingHeight * bodyHeight }
            guard !body.isEmpty else { return nil }
            let x0 = body.map(\.x0).sorted(), x1 = body.map(\.x1).sorted()
            return (x0[x0.count / 4], x1[(3 * x1.count) / 4])
        }
        let byParity = [0, 1].map { parity in
            measure(pages.enumerated().filter { $0.offset % 2 == parity }.flatMap(\.element))
        }
        let fallback = measure(pages.flatMap { $0 }) ?? (0, 0)
        return pages.enumerated().map { i, page in
            (page.count >= 6 ? measure(page) : nil) ?? byParity[i % 2] ?? fallback
        }
    }

    /// Heading levels from the words Persian books use, not from font size (which varies from
    /// chapter to chapter in a scan): «قسمت/بخش/دفتر …» is a part, «فصل/باب/گفتار …» a chapter,
    /// any other heading a section. A bare label («فصل اول») is joined with the heading after it.
    private static func structure(_ blocks: [Block]) -> [Block] {
        var out: [Block] = []
        for b in blocks {
            if b.kind == .heading, let last = out.last, last.kind == .heading, last.page == b.page,
               matches(labelOnly, last.text), !matches(label, b.text) {
                out[out.count - 1].text += ": " + b.text
                out[out.count - 1].lines += b.lines
                continue
            }
            out.append(b)
        }
        enum Rank { case part, chapter, section }
        func rank(_ b: Block) -> Rank { matches(part, b.text) ? .part : matches(chapter, b.text) ? .chapter : .section }
        let ranks = out.filter { $0.kind == .heading }.map(rank)
        guard ranks.contains(.chapter) || ranks.contains(.part) else { return out }  // no labels: keep the size-based levels
        let hasParts = ranks.contains(.part)
        for i in out.indices where out[i].kind == .heading {
            switch rank(out[i]) {
            case .part: out[i].level = 1
            case .chapter: out[i].level = hasParts ? 2 : 1
            case .section: out[i].level = hasParts ? 3 : 2
            }
        }
        return out
    }

    /// Section headings set barely larger than body text: a one-line block that doesn't end a
    /// sentence, with extra space above and below it.
    private static func findSubheadings(_ blocks: inout [Block], bodyHeight: Double, pitch: Double, pageGap: [Double]) {
        for i in blocks.indices {
            let b = blocks[i]
            guard b.kind == .p || b.kind == .center, b.lines.count == 1, !endsSentence(b.text) else { continue }
            // «۲۸ نوامبر»: a date or a table cell, not a heading.
            if let first = b.text.unicodeScalars.first(where: { !$0.properties.isWhitespace }), matches(digits, String(first)) { continue }
            let l = b.lines[0]
            if b.kind == .center {  // a centred, slightly larger line that isn't a sentence
                if l.h >= subheadingHeight * bodyHeight { (blocks[i].kind, blocks[i].level) = (.heading, 2) }
                continue
            }
            let before = i > 0 ? blocks[i - 1].lines.last : nil
            let after = i + 1 < blocks.count ? blocks[i + 1].lines.first : nil
            let space = subheadingGap * (pitch - bodyHeight)
            let spaceAbove = before == nil || before!.page != l.page || l.y0 - before!.y1 > space
            let spaceBelow = after != nil && after!.page == l.page && after!.y0 - l.y1 > space
            if spaceAbove && spaceBelow && l.h >= subheadingHeight * bodyHeight {
                (blocks[i].kind, blocks[i].level) = (.heading, 3)
                continue
            }
            // A heading set bold at text size, with clearly more space around it.
            let g = pageGap[l.page]
            let wideAbove = before != nil && before!.page == l.page && l.y0 - before!.y1 > 4 * g
            let wideBelow = after != nil && after!.page == l.page && after!.y0 - l.y1 > 1.5 * g
            if wideAbove && wideBelow && words(b.text).count <= 10 {
                (blocks[i].kind, blocks[i].level) = (.heading, 3)
            }
        }
    }

    private static func endsSentence(_ text: String) -> Bool {
        guard let last = trimmingTrailing(text, in: nil).unicodeScalars.last else { return false }
        return sentenceEnd.contains(last)
    }

    // MARK: - Text helpers matching Python's str methods

    /// `str.rstrip()` (whitespace) or `str.rstrip(chars)`.
    private static func trimmingTrailing(_ text: String, in set: Set<Unicode.Scalar>?) -> String {
        var scalars = Array(text.unicodeScalars)
        while let last = scalars.last, set?.contains(last) ?? last.properties.isWhitespace { scalars.removeLast() }
        return String(scalars: scalars)
    }

    /// `text.split()`, on code points (a space followed by a half-space or a mark is one Swift Character).
    static func words(_ text: String) -> [String] {
        var words: [[Unicode.Scalar]] = [[]]
        for s in text.unicodeScalars {
            if s.properties.isWhitespace { if !words[words.count - 1].isEmpty { words.append([]) } } else { words[words.count - 1].append(s) }
        }
        return words.filter { !$0.isEmpty }.map { String(scalars: $0) }
    }

    /// `text.strip()`: without leading and trailing white space, on code points.
    static func stripped(_ text: String) -> String {
        let s = Array(text.unicodeScalars)
        guard let first = s.firstIndex(where: { !$0.properties.isWhitespace }) else { return "" }
        let last = s.lastIndex(where: { !$0.properties.isWhitespace })!
        return String(scalars: s[first...last])
    }

    /// `" ".join(text.split())`.
    static func collapseWhitespace(_ text: String) -> String {
        words(text).joined(separator: " ")
    }

    private static func contains(_ regex: NSRegularExpression, _ text: String) -> Bool {
        regex.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)) != nil
    }

    private static func matches(_ regex: NSRegularExpression, _ text: String) -> Bool {
        regex.firstMatch(in: text, options: .anchored, range: NSRange(text.startIndex..., in: text)) != nil
    }

    private static func replacing(_ regex: NSRegularExpression, in text: String, with template: String) -> String {
        regex.stringByReplacingMatches(in: text, range: NSRange(text.startIndex..., in: text), withTemplate: template)
    }
}
