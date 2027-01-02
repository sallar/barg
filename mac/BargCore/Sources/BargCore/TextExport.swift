import Foundation

/// The formats a converted book can be saved in besides EPUB. The raw value is the file extension.
public enum TextFormat: String, Sendable, CaseIterable {
    case plainText = "txt"
    case markdown = "md"

    /// The format a file's name asks for: plain text, unless it ends in .md or .markdown.
    public init(for url: URL) {
        self = ["md", "markdown"].contains(url.pathExtension.lowercased()) ? .markdown : .plainText
    }
}

extension ConversionResult {
    /// Saves the book as text, from the blocks it already has: nothing is read again. UTF-8.
    public func write(_ format: TextFormat, to url: URL) throws {
        try Data(TextExport.text(blocks, as: format).utf8).write(to: url, options: .atomic)
    }
}

/// Writes layout blocks as plain text or Markdown, in the EPUB's order. The prototype has no such
/// writer: the Mac and Windows apps are checked against the same expected files (`export.md`, `export.txt`).
enum TextExport {
    static func text(_ blocks: [Block], as format: TextFormat) -> String {
        let ordered = EPUBWriter.splitChapters(blocks).flatMap(\.blocks).map { blocks[$0] }
        let referenced = Set(ordered.filter { !isNote($0) }.flatMap { EPUBWriter.noteIDs(in: $0.text) })
        var out = ""
        var previous: Block?
        for b in ordered {
            if let previous { out += separator(previous, b, format) }
            out += format == .markdown ? markdown(b, isReferenced: referenced.contains(b.note)) : plain(b)
            previous = b
        }
        return out.isEmpty ? "" : out + "\n"
    }

    /// Told by its id, not its kind: layout makes every block of a title page centred, its notes too.
    private static func isNote(_ b: Block) -> Bool { !b.note.isEmpty }

    /// A blank line between blocks. Plain text has no other way to set things apart, so headings there
    /// get one more, and the lines of an index or table of contents stay together.
    private static func separator(_ previous: Block, _ next: Block, _ format: TextFormat) -> String {
        guard format == .plainText else { return "\n\n" }
        if previous.kind == .ref && next.kind == .ref { return "\n" }
        return next.kind == .heading ? "\n\n\n" : "\n\n"
    }

    // MARK: Plain text

    /// «متن[۱]» in the text, and «[۱] …» for the note, after the last block of its page.
    private static func plain(_ b: Block) -> String {
        let text = pieces(b.text).map { piece in
            switch piece {
            case .text(let text): text
            case .note(let id): "[\(Layout.noteNumber(id))]"
            }
        }.joined()
        return isNote(b) ? "[\(Layout.noteNumber(b.note))] \(text)" : text
    }

    // MARK: Markdown

    /// CommonMark with footnotes, as GitHub reads them. Headings have the EPUB's levels.
    private static func markdown(_ b: Block, isReferenced: Bool) -> String {
        let text = markdownText(b.text)
        if isNote(b) {
            // The id has the page («n12-3»), because printed numbers start again on every page. Readers leave
            // out a footnote that nothing links to, so that one is a visible paragraph.
            return isReferenced ? "[^\(b.note)]: \(text)" : "\(Layout.noteNumber(b.note)). \(text)"
        }
        return switch b.kind {
        case .title: "# \(text)"
        case .heading: "\(String(repeating: "#", count: b.level)) \(text)"
        case .p, .center, .ref, .note: text
        }
    }

    private static func markdownText(_ text: String) -> String {
        let pieces = pieces(text)
        var out = ""
        for (i, piece) in pieces.enumerated() {
            switch piece {
            case .note(let id): out += "[^\(id)]"
            case .text(let text):
                var escaped = escape(text)
                if i == 0 { escaped = escapeLineStart(escaped) }
                // «[^n1-1](…)» would be a link, «![^n1-1]» an image, and «[^n1-1]:» at the start a footnote.
                if i > 0, let first = escaped.unicodeScalars.first, first == "(" || first == ":" { escaped = "\\" + escaped }
                if i + 1 < pieces.count, escaped.unicodeScalars.last == "!" { escaped = String(escaped.unicodeScalars.dropLast()) + "\\!" }
                out += escaped
            }
        }
        return out
    }

    private static let special = Set("\\`*_[]<>&#~$^|".unicodeScalars)

    /// Where GitHub's Markdown would start a link by itself, and show the address with our backslashes in it.
    private static let webAddress = try! NSRegularExpression(pattern: ":(?=//)|(?<=[Ww]{3})\\.")

    /// Characters that can be formatting anywhere in a line, and web addresses.
    private static func escape(_ text: String) -> String {
        var out = String.UnicodeScalarView()
        for s in text.unicodeScalars {
            if special.contains(s) { out.append("\\") }
            out.append(s)
        }
        return webAddress.replacing(in: String(out), with: "\\\\$0")
    }

    private static let bullet = try! NSRegularExpression(pattern: "^[-+](?=[- ]|$)")
    private static let ordered = try! NSRegularExpression(pattern: "^([0-9]{1,9})([.)])(?= |$)")

    /// Lists and rules, which only start a line. Persian digits don't start a list.
    private static func escapeLineStart(_ text: String) -> String {
        ordered.replacing(in: bullet.replacing(in: text, with: "\\\\$0"), with: "$1\\\\$2")
    }

    // MARK: Note references

    private enum Piece {
        case text(String)
        case note(id: String)
    }

    /// The text between note references, and the references. Without stray markers, which layout removes
    /// only from the blocks it looks for references in.
    private static func pieces(_ text: String) -> [Piece] {
        let text = Layout.collapseWhitespace(String(scalars: text.unicodeScalars.filter { $0 != Layout.superscript }))
        var pieces: [Piece] = []
        var rest = text.startIndex
        for m in Layout.noteRef.matches(in: text, range: NSRange(text.startIndex..., in: text)) {
            let whole = Range(m.range, in: text)!
            if rest < whole.lowerBound { pieces.append(.text(String(text[rest..<whole.lowerBound]))) }
            pieces.append(.note(id: String(text[Range(m.range(at: 1), in: text)!])))
            rest = whole.upperBound
        }
        if rest < text.endIndex { pieces.append(.text(String(text[rest...]))) }
        return pieces
    }
}
