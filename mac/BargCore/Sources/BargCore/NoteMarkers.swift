import Foundation

/// Footnote markers (port of `pdf2epub/marks.py`): find superscript note numbers on the page,
/// erase them, read the line again, and leave `Layout.superscript` where each one was.
///
/// The line reader has no notion of superscripts: a small raised «۲» comes out as a stray letter
/// glued to a word (أ, آ, و). On the page a superscript is easy to tell apart: a mark wholly above
/// the line's main body, taller than a dot or a hamza, with blank space below it.
enum NoteMarkers {
    static let above = 0.15       // a superscript's bottom is at least this × line height above the baseline
    static let maxAspect = 0.85   // digits are taller than wide (the separate top stroke of ک/گ is not)
    static let minHeight = 0.30   // taller than this × line height (dots, hamza, tanwin and diacritics are smaller)
    static let clear = 0.15       // blank space under a superscript, in line heights
    static let maxMarks = 3       // more than this on one line is pen marks or noise, not note numbers
    static let maxWidth = 0.60    // narrower than this × line height
    static let maxDebris = 2
    static let placeholder: Unicode.Scalar = "⁂"  // neutral, so it survives right-to-left reordering
    /// What a misread superscript turns into.
    static let debris = Set("أآاءو؟?'،,ٔ()۰۱۲۳۴۵۶۷۸۹0123456789".unicodeScalars)

    struct Mark { let x, y, width, height: Int }

    /// The line read again with its superscripts painted out, `Layout.superscript` where each was;
    /// nil when the line has none (or too many to be note numbers).
    static func markedReading(page: PageImage, box: Box, reader: LineReader) throws -> String? {
        let marks = superscripts(page: page, box: box)
        guard !marks.isEmpty, marks.count <= maxMarks else { return nil }
        return try reread(page: page, box: box, marks: marks, reader: reader)
    }

    /// Superscript marks on one line, in page pixels.
    static func superscripts(page: PageImage, box: Box) -> [Mark] {
        let x0 = Int(box.x0.rounded(.toNearestOrEven)), y0 = Int(box.y0.rounded(.toNearestOrEven))
        let x1 = Int(box.x1.rounded(.toNearestOrEven)), y1 = Int(box.y1.rounded(.toNearestOrEven))
        let h = y1 - y0, H = Double(h)
        let top = max(0, y0 - Int(0.3 * H))
        let left = max(0, x0), right = min(page.width, x1), bottom = min(page.height, y1)
        let width = right - left, height = bottom - top
        guard width > 0, height > 0, h >= 8 else { return [] }
        var crop = [UInt8](repeating: 0, count: width * height)
        for y in 0..<height { for x in 0..<width { crop[y * width + x] = page.gray[(top + y) * page.width + left + x] } }
        let threshold = otsu(crop)
        let ink = crop.map { $0 <= threshold }  // OpenCV THRESH_BINARY_INV: ink is at or below the threshold

        // Persian text is densest along its baseline.
        var baseline = y0 - top, best = -1
        for y in max(0, y0 - top)..<height {
            let count = (0..<width).reduce(0) { $0 + (ink[y * width + $1] ? 1 : 0) }
            if count > best { (best, baseline) = (count, y) }
        }
        var marks: [Mark] = []
        for points in LineDetection.components(of: ink, width: width, height: height) {
            let xs = points.map(\.x), ys = points.map(\.y)
            let x = xs.min()!, y = ys.min()!, w = xs.max()! - x + 1, hh = ys.max()! - y + 1
            if Double(hh) < minHeight * H || Double(w) > maxWidth * H || Double(w) > maxAspect * Double(hh) || points.count < 6
                || Double(y + hh) > Double(baseline) - above * H { continue }
            // Ink right below: a letter's dots or the top of a letter.
            let belowTop = y + hh, belowBottom = min(height, y + hh + max(1, Int(clear * H)))
            let belowLeft = max(0, x - 1), belowRight = min(width, x + w + 1)
            var inkBelow = false
            if belowTop < belowBottom {
                for by in belowTop..<belowBottom { for bx in belowLeft..<belowRight where ink[by * width + bx] { inkBelow = true } }
            }
            if inkBelow { continue }
            marks.append(Mark(x: left + x, y: top + y, width: w, height: hh))
        }
        return marks
    }

    /// OpenCV's Otsu threshold for 8-bit images, step for step.
    static func otsu(_ pixels: [UInt8]) -> UInt8 {
        var histogram = [Double](repeating: 0, count: 256)
        for p in pixels { histogram[Int(p)] += 1 }
        let scale = 1 / Double(pixels.count)
        var mu = 0.0
        for i in 0..<256 { mu += Double(i) * histogram[i] }
        mu *= scale
        var mu1 = 0.0, q1 = 0.0, maxSigma = 0.0, maxValue = 0
        let epsilon = Double(Float.ulpOfOne)
        for i in 0..<256 {
            let p = histogram[i] * scale
            mu1 *= q1
            q1 += p
            let q2 = 1 - q1
            if min(q1, q2) < epsilon || max(q1, q2) > 1 - epsilon { continue }
            mu1 = (mu1 + Double(i) * p) / q1
            let mu2 = (mu - q1 * mu1) / q2
            let sigma = q1 * q2 * (mu1 - mu2) * (mu1 - mu2)
            if sigma > maxSigma { (maxSigma, maxValue) = (sigma, i) }
        }
        return UInt8(maxValue)
    }

    private static func reread(page: PageImage, box: Box, marks: [Mark], reader: LineReader) throws -> String? {
        var gray = page.gray
        for m in marks {
            for y in m.y..<min(page.height, m.y + m.height + 1) {
                for x in m.x..<min(page.width, m.x + m.width + 1) { gray[y * page.width + x] = 255 }
            }
        }
        let frames = try reader.frames(LineCrop(page: PageImage(width: page.width, height: page.height, rgb: page.rgb, gray: gray), box: box))
        // One reader frame per 4 pixels of the 64-pixel-high crop.
        let h = box.height
        let cropLeft = (box.x0 - 0.3 * h).rounded(.down)
        let cropHeight = (box.y1 + 0.2 * h).rounded(.up) - (box.y0 - 0.2 * h).rounded(.down)
        var visual: [(x: Double, symbol: Unicode.Scalar)] = []
        var previous = 0
        for t in 0..<frames.frames {
            var best = 0, bestValue = frames[t, 0]
            for k in 1..<frames.classes where frames[t, k] > bestValue { (best, bestValue) = (k, frames[t, k]) }
            if best != 0 && best != previous {
                visual.append((cropLeft + Double(4 * t + 2) * cropHeight / 64, reader.vocabulary.symbols[best - 1]))
            }
            previous = best
        }
        for m in marks { visual.append((Double(m.x) + Double(m.width) / 2, placeholder)) }
        visual = visual.enumerated().sorted { $0.element.x != $1.element.x ? $0.element.x < $1.element.x : $0.offset < $1.offset }.map(\.element)
        guard visual.contains(where: { $0.symbol != placeholder }) else { return nil }
        let text = PrintedOrder.asPrinted(visual.map(\.symbol))
        // A note number follows a word: a mark with letters right after it was part of the word.
        let allowedAfter = Set(".,،؛:!?؟»«()[]-–0123456789۰۱۲۳۴۵۶۷۸۹".unicodeScalars).union([placeholder])
        for (i, s) in text.enumerated() where s == placeholder && i + 1 < text.count {
            let next = text[i + 1]
            if !next.properties.isWhitespace && !allowedAfter.contains(next) { return nil }
        }
        return Layout.collapseWhitespace(String(scalars: text.map { $0 == placeholder ? Layout.superscript : $0 }))
    }

    /// Puts the marks from the re-read `new` into the first reading `old`. The re-read only says
    /// where each mark is and which characters of `old` it caused: those must be superscript
    /// debris (a digit, «أ», «و», …), at most two, and not part of a real word («آ» of «آنچه» means
    /// the "mark" was a madda, so the line is left alone). Everything else in `old` is kept.
    static func merge(old oldText: String, new newText: String, isRealWord: ([Unicode.Scalar]) -> Bool) -> String? {
        let old = Array(oldText.unicodeScalars), new = Array(newText.unicodeScalars)
        let plain = new.filter { $0 != Layout.superscript }
        var marks: [Int] = [], k = 0
        for c in new { if c == Layout.superscript { marks.append(k) } else { k += 1 } }
        let ops = SequenceMatcher(old, plain).opcodes()
        func toOld(_ j: Int) -> Int {
            for op in ops where op.j1 <= j && j <= op.j2 { return op.i1 + min(j - op.j1, op.i2 - op.i1) }
            return old.count
        }
        let words = SpellingCheck.words(in: old)
        var positions: [Int] = [], cut = Set<Int>()
        for j in marks {
            let i = toOld(j)
            let debrisIndices = ops.filter { ($0.tag == .delete || $0.tag == .replace) && $0.i1 - 2 <= i && i <= $0.i2 + 2 }
                .flatMap { Array($0.i1..<$0.i2) }
            if debrisIndices.count > maxDebris || debrisIndices.contains(where: { !debris.contains(old[$0]) }) { return nil }
            for x in debrisIndices {
                if let word = words.first(where: { $0.contains(x) }), isRealWord(Array(old[word])) { return nil }
            }
            cut.formUnion(debrisIndices)
            positions.append(([i] + debrisIndices.map { $0 + 1 }).max()!)
        }
        var chars: [Unicode.Scalar] = []
        for (x, c) in old.enumerated() {
            chars += Array(repeating: Layout.superscript, count: positions.filter { $0 == x }.count)
            if !cut.contains(x) { chars.append(c) }
        }
        chars += Array(repeating: Layout.superscript, count: positions.filter { $0 == old.count }.count)
        var text = Layout.collapseWhitespace(String(scalars: chars))
        // A note marker belongs to the word before it: «عرفی» ⟦*⟧مقاله» → «عرفی»⟦*⟧ مقاله».
        text = markerBeforeWord.stringByReplacingMatches(in: text, range: NSRange(text.startIndex..., in: text), withTemplate: "$1 ")
        return markerGluedToWord.stringByReplacingMatches(in: text, range: NSRange(text.startIndex..., in: text), withTemplate: "$1 ")
    }

    /// Writes Ketab's raised note numbers into the lines (port of `marks._find_ketab` after its
    /// image work, which `KetabPages.markReading` does during OCR). Pages with no numbered note in
    /// their lower half get none: an index page's «تهران ۱۴۶» is not a note. Returns how many.
    static func placeKetabMarkers(_ pages: inout [OCRPage]) -> Int {
        var placed = 0
        for p in pages.indices {
            let lines = pages[p].lines
            guard lines[(lines.count / 2)...].contains(where: { line in
                Layout.noteStart.firstMatch(in: line.text, options: .anchored, range: NSRange(line.text.startIndex..., in: line.text)) != nil
            }) else { continue }
            for l in lines.indices {
                guard let marks = lines[l].ketabMarks,
                      let text = placeNumbers(marks.reading, line: lines[l].text, numbers: marks.numbers) else { continue }
                pages[p].lines[l].text = text
                placed += marks.numbers.count
            }
        }
        return placed
    }

    /// Where the first, second and third mark of a line sit in a Ketab re-read line.
    static let holders: [Unicode.Scalar] = ["⁂", "⁑", "※"]

    /// The line with each mark's number written in (port of `marks.place_numbers`): `text` is the
    /// line re-read with `holders[i]` where mark i sits, `numbers` the digits read over each mark.
    /// nil when the re-read differs from the line, a mark sits inside a word, or nothing changes.
    static func placeNumbers(_ reread: String, line: String, numbers rawNumbers: [String]) -> String? {
        let holders = Array(Self.holders.prefix(rawNumbers.count))
        let allHolders = String(scalars: Self.holders)
        let withoutHolders = reread.unicodeScalars.filter { !Self.holders.contains($0) && !$0.properties.isWhitespace }
        guard String(scalars: withoutHolders) == line.replacingOccurrences(of: " ", with: ""),
              holders.allSatisfy({ h in reread.unicodeScalars.filter { $0 == h }.count == 1 }) else { return nil }
        let numbers = rawNumbers.map { n in
            String(scalars: n.unicodeScalars.map { ("0"..."9").contains($0) ? Unicode.Scalar($0.value - 0x30 + 0x6F0)! : $0 })
        }
        var text = reread
        for (h, num) in zip(holders, numbers) {
            // Ketab often reads a raised number itself, next to the mark («باران۱⁂», «سفر دوم» ⁂۴و): drop
            // its copy, the mark shows where the number belongs.
            let n = NSRegularExpression.escapedPattern(for: num), hh = String(h)
            text = try! NSRegularExpression(pattern: "(?<![0-9۰-۹])\(n)\\s?\(hh)").replacing(in: text, with: hh)
            text = try! NSRegularExpression(pattern: "\(hh)(\\s?)\(n)(?![0-9۰-۹])").replacing(in: text, with: hh + "$1")
        }
        // A mark in the gap between two words belongs to the word before it.
        text = try! NSRegularExpression(pattern: " ([\(allHolders)])(?=\\S)").replacing(in: text, with: "$1 ")
        let wordGlue = Set(" .,،؛:!?؟»«()[]-–".unicodeScalars).union(Self.holders)
        for (h, num) in zip(holders, numbers) {
            let scalars = Array(text.unicodeScalars)
            let at = scalars.firstIndex(of: h)!
            // A note number follows a word: a mark between letters or digits is part of the word.
            if at + 1 < scalars.count, !scalars[at + 1].properties.isWhitespace, !wordGlue.contains(scalars[at + 1]) { return nil }
            if at > 0, Layout.isNoteDigit(scalars[at - 1]) { return nil }
            text = text.replacingOccurrences(of: " " + String(h), with: String(h)).replacingOccurrences(of: String(h), with: num)
        }
        return Layout.words(text) == Layout.words(line) ? nil : Layout.collapseWhitespace(text)
    }

    private static let markerBeforeWord = try! NSRegularExpression(pattern: " (\u{E000}+)(?=\\S)")
    private static let markerGluedToWord = try! NSRegularExpression(pattern: "(\u{E000}+)(?=[^\\s\u{E000}.,،؛:!?؟»)])")
}

/// Python's `difflib.SequenceMatcher` with `autojunk=False` and no junk: matching blocks by
/// longest common runs, and the edit opcodes between two sequences.
struct SequenceMatcher {
    enum Tag { case equal, replace, delete, insert }
    struct Opcode { let tag: Tag; let i1, i2, j1, j2: Int }

    private let a: [Unicode.Scalar], b: [Unicode.Scalar]
    private let positions: [Unicode.Scalar: [Int]]

    init(_ a: [Unicode.Scalar], _ b: [Unicode.Scalar]) {
        self.a = a
        self.b = b
        var positions: [Unicode.Scalar: [Int]] = [:]
        for (j, s) in b.enumerated() { positions[s, default: []].append(j) }
        self.positions = positions
    }

    private func longestMatch(_ alo: Int, _ ahi: Int, _ blo: Int, _ bhi: Int) -> (i: Int, j: Int, size: Int) {
        var (besti, bestj, bestSize) = (alo, blo, 0)
        var lengths: [Int: Int] = [:]
        for i in alo..<ahi {
            var next: [Int: Int] = [:]
            for j in positions[a[i]] ?? [] {
                if j < blo { continue }
                if j >= bhi { break }
                let k = (lengths[j - 1] ?? 0) + 1
                next[j] = k
                if k > bestSize { (besti, bestj, bestSize) = (i - k + 1, j - k + 1, k) }
            }
            lengths = next
        }
        while besti > alo && bestj > blo && a[besti - 1] == b[bestj - 1] { besti -= 1; bestj -= 1; bestSize += 1 }
        while besti + bestSize < ahi && bestj + bestSize < bhi && a[besti + bestSize] == b[bestj + bestSize] { bestSize += 1 }
        return (besti, bestj, bestSize)
    }

    private func matchingBlocks() -> [(i: Int, j: Int, size: Int)] {
        var queue = [(0, a.count, 0, b.count)]
        var blocks: [(i: Int, j: Int, size: Int)] = []
        while let (alo, ahi, blo, bhi) = queue.popLast() {
            let m = longestMatch(alo, ahi, blo, bhi)
            guard m.size > 0 else { continue }
            blocks.append(m)
            if alo < m.i && blo < m.j { queue.append((alo, m.i, blo, m.j)) }
            if m.i + m.size < ahi && m.j + m.size < bhi { queue.append((m.i + m.size, ahi, m.j + m.size, bhi)) }
        }
        blocks.sort { ($0.i, $0.j, $0.size) < ($1.i, $1.j, $1.size) }
        var merged: [(i: Int, j: Int, size: Int)] = []
        var (i1, j1, k1) = (0, 0, 0)
        for (i2, j2, k2) in blocks {
            if i1 + k1 == i2 && j1 + k1 == j2 {
                k1 += k2
            } else {
                if k1 > 0 { merged.append((i1, j1, k1)) }
                (i1, j1, k1) = (i2, j2, k2)
            }
        }
        if k1 > 0 { merged.append((i1, j1, k1)) }
        merged.append((a.count, b.count, 0))
        return merged
    }

    func opcodes() -> [Opcode] {
        var (i, j) = (0, 0)
        var out: [Opcode] = []
        for (ai, bj, size) in matchingBlocks() {
            let tag: Tag? = i < ai && j < bj ? .replace : i < ai ? .delete : j < bj ? .insert : nil
            if let tag { out.append(Opcode(tag: tag, i1: i, i2: ai, j1: j, j2: bj)) }
            (i, j) = (ai + size, bj + size)
            if size > 0 { out.append(Opcode(tag: .equal, i1: ai, i2: i, j1: bj, j2: j)) }
        }
        return out
    }
}
