import Foundation

/// What a page's text looks like to an AI model, and where its answer fits in the line again.
/// Matching follows the test of the feature (docs/DEVELOPMENT.md), so its results still apply.
enum AIText {
    /// One numbered line per line of the page; empty when there's nothing to read.
    static func prompt(_ page: OCRPage) -> String {
        guard page.lines.contains(where: { $0.text.contains { !$0.isWhitespace } }) else { return "" }
        return page.lines.enumerated().map { "\($0 + 1): \(visible($1.text))" }.joined(separator: "\n")
    }

    /// The line without the private character that stands where a raised note number was. Models would
    /// trip over it, and the line readers can't score it.
    static func visible(_ text: String) -> String {
        String(scalars: text.unicodeScalars.filter { $0 != Layout.superscript })
    }

    /// Digits and letters that look the same are the same when looking for a word.
    private static func folded(_ s: Unicode.Scalar) -> Unicode.Scalar {
        switch s {
        case "0"..."9": Unicode.Scalar(s.value - 0x30 + 0x6F0)!
        case "٠"..."٩": Unicode.Scalar(s.value - 0x660 + 0x6F0)!
        case "ي": "ی"
        case "ك": "ک"
        default: s
        }
    }

    /// The text to look in, with each character's place in `text`: runs of spaces are one space, note
    /// marks are left out.
    private static func searchable(_ text: [Unicode.Scalar]) -> (scalars: [Unicode.Scalar], places: [Int]) {
        var scalars: [Unicode.Scalar] = [], places: [Int] = []
        for (i, s) in text.enumerated() where s != Layout.superscript {
            let isSpace = s.properties.isWhitespace
            if isSpace && (scalars.isEmpty || scalars.last == " ") { continue }
            scalars.append(isSpace ? " " : folded(s))
            places.append(i)
        }
        if scalars.last == " " { scalars.removeLast(); places.removeLast() }
        return (scalars, places)
    }

    private static func isInsideWord(_ s: Unicode.Scalar) -> Bool {
        switch s.properties.generalCategory {
        case .uppercaseLetter, .lowercaseLetter, .titlecaseLetter, .modifierLetter, .otherLetter,
             .decimalNumber, .letterNumber, .otherNumber: true
        default: s == "_" || s == SpellingCheck.zwnj || (0x64B...0x655).contains(s.value) || s.value == 0x670
        }
    }

    /// Not control, private or invisible formatting characters (but the joiners are Persian spelling).
    private static func belongsInBook(_ s: Unicode.Scalar) -> Bool {
        switch s.properties.generalCategory {
        case .control, .privateUse, .unassigned, .surrogate: false
        case .format: s == SpellingCheck.zwnj || s.value == 0x200D
        default: true
        }
    }

    /// Where a proposed change goes in `line` (offsets of Unicode scalars), and its new text. nil when it
    /// changes nothing, holds characters that don't belong in a book, or names anything but whole words
    /// that are in the line exactly once.
    static func place(_ proposal: AIProposal, in line: String) -> (range: Range<Int>, new: String)? {
        let old = searchable(Array(proposal.old.unicodeScalars)).scalars
        let new = Layout.collapseWhitespace(proposal.new)
        guard !old.isEmpty, !new.isEmpty, searchable(Array(new.unicodeScalars)).scalars != old,
              new.unicodeScalars.allSatisfy(belongsInBook) else { return nil }
        let (text, places) = searchable(Array(line.unicodeScalars))
        var found: Int?
        for start in 0..<max(0, text.count - old.count + 1) where Array(text[start..<(start + old.count)]) == old {
            let end = start + old.count
            if start > 0 && isInsideWord(text[start - 1]) || end < text.count && isInsideWord(text[end]) { continue }
            guard found == nil else { return nil }
            found = start
        }
        guard let found else { return nil }
        return (places[found]..<(places[found + old.count - 1] + 1), new)
    }

    /// `line` with `new` in place of `range`. Note marks inside the range stay, after the new text.
    static func replacing(_ range: Range<Int>, in line: [Unicode.Scalar], with new: String) -> [Unicode.Scalar] {
        line[..<range.lowerBound] + Array(new.unicodeScalars) + line[range].filter { $0 == Layout.superscript } + line[range.upperBound...]
    }
}

/// A change as the AI model wrote it: nothing about it can be trusted yet.
struct AIProposal: Equatable {
    let line: Int  // 1-based, as in the prompt
    let old: String
    let new: String

    /// The changes in a model's answer. Entries that aren't a line number and two texts are left out;
    /// nil when the answer isn't a list of changes at all.
    static func list(from answer: String) -> [AIProposal]? {
        guard let object = try? JSONSerialization.jsonObject(with: Data(answer.utf8)) as? [String: Any],
              let changes = object["changes"] as? [Any] else { return nil }
        return changes.compactMap { change in
            guard let change = change as? [String: Any], let line = change["line"] as? Int,
                  let old = change["old"] as? String, let new = change["new"] as? String else { return nil }
            return AIProposal(line: line, old: old, new: new)
        }
    }
}

/// A change to one line of the book that the AI proposed and the page image was asked about.
public struct AIChange: Sendable, Identifiable, Equatable {
    public internal(set) var id = 0
    public let page: Int  // 0-based
    let line: Int
    let range: Range<Int>  // Unicode scalars of the line as it was before any change
    public let old: String
    public let new: String
    /// How much less likely the line image finds the new text (log-probability, nats); nil when the
    /// reading model can't tell.
    let imageDelta: Double?
    /// The page image supports it. The others are only suggestions.
    public let isSupported: Bool
    /// In the book now.
    public internal(set) var isApplied = false
}

extension AIChange {
    /// Checks a page's proposals against the page: each on its own, against the line as it was read.
    static func checked(_ proposals: [AIProposal], page: OCRPage, index: Int, image: PageImage, reader: any LineScoring,
                        margin: Double) throws -> [AIChange] {
        var lines: [Int: (frames: ReaderFrames, score: Double)] = [:]
        var changes: [AIChange] = []
        for proposal in proposals {
            let li = proposal.line - 1
            guard page.lines.indices.contains(li), let (range, new) = AIText.place(proposal, in: page.lines[li].text),
                  !changes.contains(where: { $0.line == li && $0.range == range && $0.new == new }) else { continue }
            let text = Array(page.lines[li].text.unicodeScalars)
            func score(_ text: [Unicode.Scalar], _ frames: ReaderFrames) -> Double {
                reader.score(frames, text: text.filter { $0 != Layout.superscript })
            }
            let line = try lines[li] ?? {
                let frames = try reader.frames(image, box: page.lines[li].box)
                return (frames, score(text, frames))
            }()
            lines[li] = line
            let delta = score(AIText.replacing(range, in: text, with: new), line.frames) - line.score
            let imageDelta = delta.isFinite ? delta : nil  // one of the texts has a character the reader doesn't know
            changes.append(AIChange(page: index, line: li, range: range, old: AIText.visible(String(scalars: text[range])), new: new,
                                    imageDelta: imageDelta, isSupported: imageDelta.map { $0 >= -margin } ?? false))
        }
        return changes
    }
}

/// A book's text as it was read, the changes the AI proposed, and which of them are in the book.
/// The text with changes is always worked out from the original, so each can be undone on its own.
public struct AIReview: Sendable {
    public let original: [OCRPage]
    public private(set) var changes: [AIChange] = []

    public init(original: [OCRPage]) {
        self.original = original
    }

    public var applied: Int { changes.count { $0.isApplied } }

    /// Adds checked changes in page order. Those the page supports go into the book, the others wait.
    mutating func add(_ new: [AIChange]) {
        for var change in new {
            change.id = changes.count
            change.isApplied = change.isSupported && !changes.contains { $0.isApplied && $0.overlaps(change) }
            changes.append(change)
        }
    }

    public mutating func setApplied(_ isApplied: Bool, _ id: AIChange.ID) {
        if isApplied {
            // Two answers for the same words: the one just chosen replaces the other.
            for i in changes.indices where changes[i].overlaps(changes[id]) { changes[i].isApplied = false }
        }
        changes[id].isApplied = isApplied
    }

    /// Exactly these are in the book, as it was saved.
    mutating func setApplied(only ids: Set<AIChange.ID>) {
        for i in changes.indices { changes[i].isApplied = ids.contains(i) }
    }

    public mutating func undoAll() {
        for i in changes.indices { changes[i].isApplied = false }
    }

    /// Back to how the run left the book: the changes the page supports, and no suggestions.
    public mutating func applySupported() {
        undoAll()
        for i in changes.indices where changes[i].isSupported {
            changes[i].isApplied = !changes.contains { $0.isApplied && $0.overlaps(changes[i]) }
        }
    }

    /// The pages with the applied changes.
    public var pages: [OCRPage] {
        var pages = original
        for (place, changes) in Dictionary(grouping: changes.filter(\.isApplied), by: { [$0.page, $0.line] }) {
            let (page, line) = (place[0], place[1])
            pages[page].lines[line].text = Self.text(original[page].lines[line].text, with: changes)
        }
        return pages
    }

    /// The line around a change, with the other changes that are in the book.
    public func context(of change: AIChange) -> (before: String, after: String) {
        let text = original[change.page].lines[change.line].text, range = change.range
        let others = changes.filter { $0.isApplied && $0.page == change.page && $0.line == change.line && !$0.overlaps(change) }
        let scalars = Array(text.unicodeScalars)
        return (AIText.visible(Self.text(String(scalars: scalars[..<range.lowerBound]), with: others.filter { $0.range.upperBound <= range.lowerBound })),
                AIText.visible(Self.text(String(scalars: scalars[range.upperBound...]), with: others.filter { $0.range.lowerBound >= range.upperBound }, from: range.upperBound)))
    }

    /// `text`, which starts at scalar `start` of its line, with `changes`. Last first, so the earlier ranges stay right.
    private static func text(_ text: String, with changes: [AIChange], from start: Int = 0) -> String {
        String(scalars: changes.sorted { $0.range.lowerBound > $1.range.lowerBound }.reduce(Array(text.unicodeScalars)) {
            AIText.replacing(($1.range.lowerBound - start)..<($1.range.upperBound - start), in: $0, with: $1.new)
        })
    }
}

private extension AIChange {
    func overlaps(_ other: AIChange) -> Bool {
        page == other.page && line == other.line && range.overlaps(other.range)
    }
}
