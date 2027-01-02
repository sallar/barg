import Foundation
import Testing
@testable import BargCore

/// The Windows app's tests read the same files, so both apps write the same text.
@Suite("Plain text and Markdown")
struct TextExportTests {
    private func fixture(_ name: String) throws -> Data {
        try Data(contentsOf: Bundle.module.url(forResource: "Fixtures/\(name)", withExtension: nil)!)
    }

    /// Made-up blocks with every kind, repeated note numbers, a note without a marker, and text that looks like Markdown.
    private func exportBlocks() throws -> [Block] {
        struct Entry: Decodable { let kind: String; let level: Int; let page: Int; let text: String }
        return try JSONDecoder().decode([Entry].self, from: fixture("export.layout.json")).map {
            Block(kind: Block.Kind(rawValue: $0.kind)!, text: $0.text, page: $0.page - 1, level: $0.level, lines: [],
                  note: $0.kind == "note" ? "n\($0.page)-\($0.level)" : "")
        }
    }

    private func bookBlocks(_ name: String) throws -> [Block] {
        struct OCRFile: Decodable { let pages: [OCRPage] }
        return Layout.analyze(try JSONDecoder().decode(OCRFile.self, from: fixture("\(name).ocr.json")).pages)
    }

    @Test("A book is written as expected, and the same as on Windows", arguments: TextFormat.allCases, ["export", "notes", "scanned-hard"])
    func expected(_ format: TextFormat, _ name: String) throws {
        let blocks = try name == "export" ? exportBlocks() : bookBlocks(name)
        let text = TextExport.text(blocks, as: format)
        // Compared as bytes: Swift strings are equal when only their normalization differs.
        #expect(try Data(text.utf8) == fixture("\(name).\(format.rawValue)"), "\(text)")
    }

    @Test("Every note is kept, and no private marker is", arguments: TextFormat.allCases, ["export", "notes", "notes2", "scanned-hard", "scanned-hard.ketab"])
    func notesAndMarkers(_ format: TextFormat, _ name: String) throws {
        let blocks = try name == "export" ? exportBlocks() : bookBlocks(name)
        let text = TextExport.text(blocks, as: format)
        #expect(!text.unicodeScalars.contains { (0xE000...0xF8FF).contains($0.value) })
        let lines = text.split(separator: "\n")
        let notes = blocks.filter { $0.kind == .note }
        #expect(Set(notes.map(\.note)).count == notes.count)
        for note in notes {
            let number = Layout.noteNumber(note.note)
            let starts = format == .plainText ? ["[\(number)] "] : ["[^\(note.note)]: ", "\(number). "]
            #expect(lines.contains { line in starts.contains { line.hasPrefix($0) } }, "\(note.note)")
        }
    }

    @Test("A book without text is an empty file")
    func empty() {
        for format in TextFormat.allCases { #expect(TextExport.text([], as: format) == "") }
    }
}
