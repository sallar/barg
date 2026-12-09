import Foundation

/// One word the spelling check changed.
public struct Correction: Codable, Sendable {
    public let page: Int
    public let line: Int
    public let old: String
    public let new: String
    /// How much less likely the line image found the new spelling (CTC log-probability, nats).
    public let imageDelta: Double
}

/// Free, offline spelling correction that asks the OCR model, not a language model
/// (port of `pdf2epub/correct.py`).
///
/// Each word that isn't a known Persian word is compared with the known words one edit away.
/// Every candidate goes back to the line reader: how likely is the line image to say this? A
/// candidate wins only if the image supports it almost as well as the original reading, so the
/// dictionary proposes and the page decides.
enum SpellingCheck {
    static let zwnj: Unicode.Scalar = "\u{200C}"
    static let letters = Set("ابپتثجچحخدذرزژسشصضطظعغفقکگلمنوهیآأئؤةءيك".unicodeScalars).union([zwnj])
    static let alphabet = Array("ابپتثجچحخدذرزژسشصضطظعغفقکگلمنوهیآئ".unicodeScalars) + [zwnj]
    static let minimumZipf = 2.5        // a candidate must be at least this common (Zipf scale)
    static let minimumZipfShort = 4.0   // ... and short candidates (3 letters or fewer) much more common
    static let minimumLength = 3        // shorter readings have too many neighbours to correct safely
    static let margin = 4.0             // how much less likely (nats) the image may find a candidate
    static let bookMinimumCount = 3     // a word the book uses this often, read confidently, is known
    static let bookConfidence = 0.95

    /// Corrects `pages` in place, re-rendering only pages that have suspect words, a few pages at once.
    static func run(pages: inout [OCRPage], pdf: PDFSource, dpi: Double, reader: any LineScoring, pagesInFlight: Int,
                    progress: (Int) -> Void) async throws -> [Correction] {
        let lexicon = lexicon(for: bookWords(pages))

        var corrections = [[Correction]](repeating: [], count: pages.count)
        let snapshot = pages
        try await withThrowingTaskGroup(of: (Int, OCRPage, [Correction]).self) { group in
            var next = 0, done = 0
            func submit() {
                let index = next
                next += 1
                let page = snapshot[index]
                let suspects = page.lines.enumerated().map { li, line -> (Int, [Range<Int>]) in
                    let text = Array(line.text.unicodeScalars)
                    return (li, words(in: text).filter { $0.count >= minimumLength && !insideMarks(text, $0) && !lexicon.isKnown(Array(text[$0])) })
                }.filter { !$0.1.isEmpty }
                // Rendering stays on this task; only pages with suspects are rendered at all.
                let image = suspects.isEmpty ? nil : pdf.render(page: index, dpi: dpi)
                group.addTask {
                    guard let image else { return (index, page, []) }
                    var page = page
                    let found = try correct(&page, index: index, suspects: suspects, image: image, reader: reader, lexicon: lexicon)
                    return (index, page, found)
                }
            }
            while next < min(pagesInFlight, pages.count) { submit() }
            while let (index, page, found) = try await group.next() {
                pages[index] = page
                corrections[index] = found
                done += 1
                progress(done)
                if next < snapshot.count { try Task.checkCancellation(); submit() }
            }
        }
        return corrections.flatMap { $0 }
    }

    private static func correct(_ page: inout OCRPage, index: Int, suspects: [(Int, [Range<Int>])], image: PageImage,
                                reader: any LineScoring, lexicon: Lexicon) throws -> [Correction] {
        var corrections: [Correction] = []
        for (li, ranges) in suspects {
            try Task.checkCancellation()
            let frames = try reader.frames(image, box: page.lines[li].box)
            var text = Array(page.lines[li].text.unicodeScalars)
            var base = reader.score(frames, text: text)
            // Right to left in the string keeps the earlier ranges valid.
            for range in ranges.reversed() {
                let word = Array(text[range])
                var best: [Unicode.Scalar]?, bestScore = -Double.infinity
                for candidate in candidates(for: word, lexicon: lexicon) {
                    var changed = text
                    changed.replaceSubrange(range, with: candidate)
                    let delta = reader.score(frames, text: changed) - base
                    let score = delta + lexicon.zipf(candidate)
                    if delta >= -margin && score > bestScore { (best, bestScore) = (candidate, score) }
                }
                guard let best else { continue }
                text.replaceSubrange(range, with: best)
                base = reader.score(frames, text: text)
                corrections.append(Correction(page: index, line: li, old: String(scalars: word), new: String(scalars: best),
                                              imageDelta: ((bestScore - lexicon.zipf(best)) * 100).rounded() / 100))
            }
            page.lines[li].text = String(scalars: text)
        }
        return corrections
    }

    /// Vowel marks, shadda, hamza above and below: part of a word.
    static let marks: Set<Unicode.Scalar> = Set((0x64B...0x652).map { Unicode.Scalar($0)! } + ["\u{0654}", "\u{0655}", "\u{0670}"])

    /// A fragment of a word with a vowel mark inside it («بن» of «بنّایی»): not a word on its own, so
    /// not a spelling suspect. A mark at the end of a word («مثلاً») doesn't count.
    static func insideMarks(_ text: [Unicode.Scalar], _ word: Range<Int>) -> Bool {
        var end = word.upperBound
        while end < text.count && marks.contains(text[end]) { end += 1 }
        if end > word.upperBound && end < text.count && letters.contains(text[end]) { return true }
        return word.lowerBound > 0 && marks.contains(text[word.lowerBound - 1])
    }

    static let junkConfidence = 0.85  // stamps, seals, handwriting: read with low confidence ...
    static let junkKnownShare = 0.5   // ... and mostly not words

    /// The words of confidently read lines, counted: the book's own vocabulary.
    static func bookWords(_ pages: [OCRPage], withoutMarks: Bool = false) -> [String: Int] {
        var counts: [String: Int] = [:]
        for page in pages {
            for line in page.lines where line.confidence >= bookConfidence {
                let text = Array(line.text.unicodeScalars)
                for range in words(in: text) {
                    counts[String(scalars: text[range].filter { !withoutMarks || !marks.contains($0) }), default: 0] += 1
                }
            }
        }
        return counts
    }

    static func lexicon(for counts: [String: Int]) -> Lexicon {
        Lexicon(book: Set(counts.filter { $0.value >= bookMinimumCount }.keys))
    }

    /// Removes lines that are stamps, library seals or handwriting rather than printed text: low
    /// OCR confidence and mostly unknown words. Returns how many.
    static func dropJunk(_ pages: inout [OCRPage]) -> Int {
        let lexicon = lexicon(for: bookWords(pages, withoutMarks: true))
        var dropped = 0
        for p in pages.indices {
            pages[p].lines.removeAll { line in
                let text = Array(line.text.unicodeScalars)
                let words = words(in: text).filter { $0.count > 1 }
                let known = words.isEmpty ? 0 : Double(words.filter { lexicon.isKnown(Array(text[$0])) }.count) / Double(words.count)
                let junk = line.confidence < junkConfidence && known < junkKnownShare
                if junk { dropped += 1 }
                return junk
            }
        }
        return dropped
    }

    /// Merges each line's marker re-read into its text. Returns how many markers were placed.
    static func placeMarkers(_ pages: inout [OCRPage]) -> Int {
        let counts = bookWords(pages)
        let lexicon = lexicon(for: counts)
        func isRealWord(_ w: [Unicode.Scalar]) -> Bool { lexicon.zipf(w) > 0 || counts[String(scalars: w), default: 0] >= bookMinimumCount }
        var markers = 0
        for p in pages.indices {
            for l in pages[p].lines.indices {
                guard let reading = pages[p].lines[l].markedReading,
                      let text = NoteMarkers.merge(old: pages[p].lines[l].text, new: reading, isRealWord: isRealWord),
                      text != pages[p].lines[l].text else { continue }
                pages[p].lines[l].text = text
                markers += text.unicodeScalars.filter { $0 == Layout.superscript }.count
            }
        }
        return markers
    }

    /// Known words one edit away, in a fixed order so ties resolve the same way every run.
    static func candidates(for word: [Unicode.Scalar], lexicon: Lexicon) -> [[Unicode.Scalar]] {
        var edits = Set<[Unicode.Scalar]>()
        for i in 0...word.count {
            let (a, b) = (word[..<i], word[i...])
            if let first = b.first {
                edits.insert(Array(a + b.dropFirst()))                          // delete (a kashida read as an extra س)
                for c in alphabet where c != first { edits.insert(Array(a + [c] + b.dropFirst())) }  // substitute (dots, ئ read as ن)
            }
            for c in alphabet { edits.insert(Array(a + [c] + b)) }               // insert (a letter lost in a kashida)
        }
        return edits.filter { c in
            guard c.count >= minimumLength, c.first != zwnj, c.last != zwnj else { return false }
            return lexicon.zipf(c) >= (c.filter { $0 != zwnj }.count <= 3 ? minimumZipfShort : minimumZipf)
        }.sorted { String(scalars: $0) < String(scalars: $1) }
    }

    /// Ranges of maximal runs of Persian letters and zero-width non-joiners.
    static func words(in text: [Unicode.Scalar]) -> [Range<Int>] {
        var ranges: [Range<Int>] = []
        var start: Int?
        for (i, s) in text.enumerated() {
            if letters.contains(s) { start = start ?? i } else if let s0 = start { ranges.append(s0..<i); start = nil }
        }
        if let s0 = start { ranges.append(s0..<text.count) }
        return ranges
    }
}

/// wordfreq's Persian word list (CC BY-SA 4.0), plus the words the book itself uses often.
struct Lexicon: Sendable {
    static let joined: Set<String> = ["و", "را", "به", "ب", "که", "از", "در", "با", "تا", "هم", "این", "آن"]  // older books join these to the next word
    static let prefixes = ["نمی", "می", "بی", "ن", "ب"].map { Array($0.unicodeScalars) }
    static let suffixes = ["هایشان", "هایمان", "هایتان", "هایی", "های", "ها", "یشان", "یمان", "ترین", "تر", "شان", "مان", "تان",
                           "ای", "ی", "ات", "ان", "ین", "ند", "ید", "یم", "م", "ت", "ش", "ه", "را"].map { Array($0.unicodeScalars) }

    /// Loaded once, on first use; the file ships inside the package.
    static let wordList: [String: Double] = {
        let url = Bundle.module.url(forResource: "wordfreq-fa", withExtension: "tsv")!
        var words: [String: Double] = [:]
        for row in try! String(contentsOf: url, encoding: .utf8).split(separator: "\n") {
            let fields = row.split(separator: "\t")
            words[String(fields[0])] = Double(fields[1])!
        }
        return words
    }()

    let words = Lexicon.wordList
    let book: Set<String>

    func zipf(_ marked: [Unicode.Scalar]) -> Double {
        let word = marked.filter { !SpellingCheck.marks.contains($0) }  // word lists are written without vowel marks
        return max(words[String(scalars: word)] ?? 0, words[String(scalars: word.filter { $0 != SpellingCheck.zwnj })] ?? 0)
    }

    private func isCommon(_ word: [Unicode.Scalar], _ zipf: Double) -> Bool {
        self.zipf(word) >= zipf || book.contains(String(scalars: word))
    }

    func isKnown(_ marked: [Unicode.Scalar]) -> Bool {
        let word = marked.filter { !SpellingCheck.marks.contains($0) }
        if book.contains(String(scalars: word)) || zipf(word) > 0 { return true }
        let bare = word.filter { $0 != SpellingCheck.zwnj }
        // Two words printed without a space, as older typesetting often does: «وانتقام», «راکشت», «ازسه».
        for i in 1..<max(1, bare.count) {
            let (a, b) = (Array(bare[..<i]), Array(bare[i...]))
            if (Self.joined.contains(String(scalars: a)) || zipf(a) >= 3.5) && b.count >= 2 && isCommon(b, 3) { return true }
        }
        // A known stem with common prefixes and suffixes.
        for prefix in [[]] + Self.prefixes where bare.starts(with: prefix) {
            let stem = Array(bare[prefix.count...])
            for suffix in [[]] + Self.suffixes where stem.ends(with: suffix) && stem.count - suffix.count >= 2 {
                if !(prefix.isEmpty && suffix.isEmpty) && isCommon(Array(stem[..<(stem.count - suffix.count)]), 3) { return true }
            }
        }
        return false
    }
}

extension Array where Element: Equatable {
    func ends(with suffix: [Element]) -> Bool { count >= suffix.count && Array(self[(count - suffix.count)...]) == suffix }
}

extension String {
    init(scalars: some Sequence<Unicode.Scalar>) {
        var view = String.UnicodeScalarView()
        view.append(contentsOf: scalars)
        self.init(view)
    }
}
