import Foundation

/// Footnotes: split from the foot of each page, linked from their markers in the text, and placed
/// after the page's last block (port of `_split_notes`, `_link_notes` and `_place_notes`).
extension Layout {
    private static let persianDigits = Array("۰۱۲۳۴۵۶۷۸۹".unicodeScalars)

    static func isNoteDigit(_ s: Unicode.Scalar) -> Bool {
        ("0"..."9").contains(s) || ("۰"..."۹").contains(s)
    }

    private static func number(_ digits: some Sequence<Unicode.Scalar>) -> Int {
        digits.reduce(0) { $0 * 10 + ($1.value >= 0x6F0 ? Int($1.value) - 0x6F0 : Int($1.value) - 0x30) }
    }

    /// The note's number from its id («n12-3» → «۳»), in Persian digits.
    static func noteNumber(_ id: String) -> String {
        let n = id.split(separator: "-").last!
        return String(scalars: n.unicodeScalars.map { s in
            if ("0"..."9").contains(s) { return persianDigits[Int(s.value) - 0x30] }
            if (0x660...0x669).contains(s.value) { return persianDigits[Int(s.value) - 0x660] }
            return s
        })
    }

    /// Moves each page's footnote lines out of the text: from the bottom up, lines set small or
    /// starting with a note number, as long as one of them starts with a number. Returns the pages
    /// without them, and the notes by page.
    static func splitNotes(_ pages: [[LayoutLine]]) -> ([[LayoutLine]], [Int: [Block]]) {
        var notes: [Int: [Block]] = [:]
        var out: [[LayoutLine]] = []
        for (i, original) in pages.enumerated() {
            var p = original
            let heights = p.map(\.h).sorted()
            let pageHeight = heights.isEmpty ? 0 : heights[heights.count / 2]
            // Letter pitch: line width per character, over the page's longer lines.
            let pitches = p.filter { $0.text.unicodeScalars.count > 25 }.map { ($0.x1 - $0.x0) / Double($0.text.unicodeScalars.count) }.sorted()
            let pagePitch = pitches.isEmpty ? 0 : pitches[pitches.count / 2]
            func small(_ l: LayoutLine) -> Bool {
                let n = l.text.unicodeScalars.count
                return l.h <= noteHeight * pageHeight || (n >= 12 && (l.x1 - l.x0) / Double(n) <= notePitch * pagePitch)
            }
            func startsNote(_ l: LayoutLine) -> Bool { firstMatch(noteStart, l.text) != nil }
            var zoneStart = p.count
            for k in p.indices.reversed() {
                if small(p[k]) && firstMatch(noteOne, p[k].text) != nil { p[k].text = noteOne.replacing(in: p[k].text, with: "۱. ") }
                guard small(p[k]) || startsNote(p[k]) || noteInside.firstMatch(in: p[k].text, range: NSRange(p[k].text.startIndex..., in: p[k].text)) != nil else { break }
                zoneStart = k
            }
            var zone = Array(p[zoneStart...])
            guard let first = zone.firstIndex(where: startsNote), zone.count <= p.count / 2 else {
                out.append(p)
                continue
            }
            zone = Array(zone[first...])  // leading lines that aren't notes stay in the text
            out.append(Array(p.prefix(p.count - zone.count)))
            var items: [Block] = []
            var expected = 1
            for l in zone {
                // A line can hold several notes («1. Johan …  2. Berlinische …»): split at the next
                // expected numbers, or a later one when the OCR lost one («zöllnr2,» hides «2.»).
                var cuts: [(start: String.Index, end: String.Index, number: Int)] = []
                for m in noteSplit.matches(in: l.text, range: NSRange(l.text.startIndex..., in: l.text)) {
                    let whole = Range(m.range, in: l.text)!, digits = Range(m.range(at: 1), in: l.text)!
                    let n = number(l.text[digits].unicodeScalars)
                    if (expected...(expected + 2)).contains(n) || (items.isEmpty && cuts.isEmpty && whole.lowerBound == l.text.startIndex) {
                        cuts.append((whole.lowerBound, whole.upperBound, n))
                        expected = n + 1
                    }
                }
                guard let firstCut = cuts.first else {
                    if !items.isEmpty {
                        items[items.count - 1].text += " " + removingSuperscripts(l.text)
                        items[items.count - 1].lines.append(l)
                    }
                    continue
                }
                if firstCut.start > l.text.startIndex && !items.isEmpty {
                    items[items.count - 1].text += " " + l.text[..<firstCut.start].trimmingCharacters(in: .whitespacesAndNewlines)
                }
                for (k, cut) in cuts.enumerated() {
                    let end = k + 1 < cuts.count ? cuts[k + 1].start : l.text.endIndex
                    let text = removingSuperscripts(String(l.text[cut.end..<end])).trimmingCharacters(in: .whitespacesAndNewlines)
                    items.append(Block(kind: .note, text: text, page: i, level: cut.number, lines: [l], note: "n\(i + 1)-\(cut.number)"))
                }
            }
            notes[i] = items
        }
        return (out, notes)
    }

    /// Turns note markers in the text into links: the OCR step's superscript marker, or a note
    /// number glued to the end of a word («است.۱»). Markers are matched to the page's notes in order.
    static func linkNotes(_ blocks: inout [Block], notes: [Int: [Block]]) {
        var nextNote: [Int: Int] = [:]
        for i in blocks.indices where [.p, .heading, .center].contains(blocks[i].kind) {
            var groups: [(page: Int, lines: [LayoutLine])] = []
            for l in blocks[i].lines {
                if groups.last?.page == l.page { groups[groups.count - 1].lines.append(l) } else { groups.append((l.page, [l])) }
            }
            blocks[i].text = groups.map { group in
                mark(Array(group.lines.map(\.text).joined(separator: " ").unicodeScalars), notes: notes[group.page] ?? [],
                     page: group.page, nextNote: &nextNote)
            }.joined(separator: " ")
        }
    }

    private static func mark(_ text: [Unicode.Scalar], notes: [Block], page: Int, nextNote: inout [Int: Int]) -> String {
        func reference(_ k: Int) -> [Unicode.Scalar] { ["\u{E001}"] + Array(notes[k].note.unicodeScalars) + ["\u{E002}"] }
        /// Note digits (one or two) at `i`, if the character after them is in `followers` or the text ends.
        func digits(at i: Int, followedBy followers: (Unicode.Scalar) -> Bool) -> Int? {
            for length in [2, 1] where i + length <= text.count {
                guard text[i..<(i + length)].allSatisfy(isNoteDigit) else { continue }
                if i + length == text.count || followers(text[i + length]) { return length }
            }
            return nil
        }
        var out: [Unicode.Scalar] = []
        var k = nextNote[page] ?? 0, i = 0
        while i < text.count {
            let c = text[i]
            if c == superscript {
                if k < notes.count {
                    out += reference(k)
                    // The same number also read as a digit next to the mark («است⟦*⟧.۱»): drop it.
                    let dot = i + 1 < text.count && (text[i + 1] == "." || text[i + 1] == "،") ? 1 : 0
                    if let length = digits(at: i + 1 + dot, followedBy: { $0.properties.isWhitespace }),
                       number(text[(i + 1 + dot)..<(i + 1 + dot + length)]) == notes[k].level {
                        if dot == 1 { out.append(text[i + 1]) }
                        i += dot + length
                    }
                    k += 1
                }
                i += 1
                continue
            }
            // A note number glued to the end of a word: before a space or punctuation («است.۱»), or before
            // the next word or bracket when the reader keeps a raised number on the line («نویسنده۱(»).
            // Or glued to the start of the next word, which no real number is («در خانه ۱ماند»): it
            // belongs to the word before. The page's next expected note, or a later one when an earlier
            // marker was lost.
            if k < notes.count, let length = digits(at: i, followedBy: { $0.properties.isWhitespace || followers.contains($0) || isLetter($0) }) {
                let glued = i > 0 && !text[i - 1].properties.isWhitespace && !isDigit(text[i - 1])
                let moved = !glued && i >= 2 && text[i - 1] == " " && !text[i - 2].properties.isWhitespace && !isDigit(text[i - 2])
                    && i + length < text.count && (isLetter(text[i + length]) || text[i + length] == "(")
                let n = number(text[i..<(i + length)])
                if glued || moved, let later = (k..<notes.count).first(where: { notes[$0].level == n }) {
                    if moved { out.removeLast() }
                    out += reference(later) + (moved ? [" "] : [])
                    k = later + 1
                    i += length
                    continue
                }
            }
            out.append(c)
            i += 1
        }
        nextNote[page] = k
        return String(scalars: out.filter { $0 != superscript })
    }

    /// Each page's notes go right after the last block that has a line on that page.
    static func placeNotes(_ blocks: [Block], notes: [Int: [Block]]) -> [Block] {
        var lastBlock: [Int: Int] = [:]
        for (k, b) in blocks.enumerated() { for l in b.lines { lastBlock[l.page] = k } }
        var after: [Int: [Block]] = [:]
        for page in notes.keys.sorted() { after[lastBlock[page] ?? blocks.count - 1, default: []] += notes[page]! }
        return blocks.enumerated().flatMap { k, b in [b] + (after[k] ?? []) }
    }

    private static let followers = Set("»«.،:؛)([]".unicodeScalars)

    /// The Arabic-script letters the prototype's note rules look for (U+0621–U+064A, پ چ ژ ک گ ی).
    private static func isLetter(_ s: Unicode.Scalar) -> Bool {
        (0x621...0x64A).contains(s.value) || [0x67E, 0x686, 0x698, 0x6A9, 0x6AF, 0x6CC].contains(s.value)
    }

    /// Python's `str.isdigit()`.
    private static func isDigit(_ s: Unicode.Scalar) -> Bool {
        s.properties.numericType == .decimal || s.properties.numericType == .digit
    }

    private static func removingSuperscripts(_ text: String) -> String {
        String(scalars: text.unicodeScalars.filter { $0 != superscript })
    }

    private static func firstMatch(_ regex: NSRegularExpression, _ text: String) -> NSTextCheckingResult? {
        regex.firstMatch(in: text, options: .anchored, range: NSRange(text.startIndex..., in: text))
    }
}
