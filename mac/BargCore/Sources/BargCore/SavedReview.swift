import CryptoKit
import Foundation
import Synchronization

// "Fix with AI" reviews are kept on this computer, so closing the app or a crash doesn't cost another run.
//
// One file per book with a JSON object on each line, in the same format as on Windows. Lines are only ever
// added: a crash can spoil the last one at most, and a line that can't be read is skipped. The first two hold
// the book and its text as it was read; then each checked page, each decision. The user's key is never there.

/// One line of the file, except for the book's text.
private struct Entry: Codable {
    var book: SavedBook?
    var run: Run?
    var page: Int?
    var changes: [Change]?
    /// What the run has cost so far, in US dollars; missing when the model's prices aren't known.
    var cost: Double?
    /// Every change the user wants in the book now, by its number in the review.
    var applied: [Int]?
    /// The EPUB has everything up to here.
    var isInBook: Bool?
    /// Where the files are, when that isn't where the first line says.
    var pdf: String?
    var epub: String?

    struct Run: Codable {
        let model: String
        /// From the text as it was read, without the changes of earlier runs.
        let startsOver: Bool
    }

    struct Change: Codable {
        let line, start, end: Int
        let old, new: String
        let imageDelta: Double?
        let isSupported: Bool
    }
}

private struct BookText: Codable {
    let pages: [OCRPage]
    let corrections: [Correction]
}

/// What a saved review is about.
public struct SavedBook: Codable, Sendable, Equatable {
    static let currentVersion = 1
    var version = currentVersion
    let title: String
    let pdf, epub: String
    /// Finds the book again when its PDF was moved or renamed.
    let pdfSize: Int
    let pdfHash: String
    let reader: String
    let pagesToSend: Int
    public let seconds: Double

    public init(_ result: ConversionResult, pdf: URL, reader: ReadingModel, seconds: Double) throws {
        title = result.title
        (self.pdf, epub) = (pdf.path, result.output.path)
        pdfSize = try Self.size(of: pdf)
        pdfHash = try Self.hash(of: pdf)
        self.reader = reader.rawValue
        pagesToSend = AIModels.pagesToSend(result.pages)
        self.seconds = seconds
    }

    static func size(of pdf: URL) throws -> Int { try pdf.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0 }

    static func hash(of pdf: URL) throws -> String {
        let file = try FileHandle(forReadingFrom: pdf)
        defer { try? file.close() }
        var hash = SHA256()
        while let part = try file.read(upToCount: 1 << 22), !part.isEmpty { hash.update(data: part) }
        return hash.finalize().map { String(format: "%02x", $0) }.joined()
    }
}

/// Writes one book's review as it happens.
public final class ReviewFile: Sendable, Identifiable {
    let url: URL
    public var id: SavedReview.ID { url }
    private struct State {
        var unwritten: Data  // starts with the book and its text; what couldn't be written goes with the next line
        var run: Data?       // until its first page is checked: a run that gets nowhere leaves no trace
        var failure: (any Error)?
        var hasFailed = false
    }
    private let state: Mutex<State>

    fileprivate init(url: URL, start: Data = Data()) {
        self.url = url
        state = Mutex(State(unwritten: start))
    }

    /// Why the review couldn't be saved, told once.
    public func takeFailure() -> (any Error)? {
        state.withLock { state in
            defer { state.failure = nil }
            return state.failure
        }
    }

    func begin(model: String, startsOver: Bool) {
        state.withLock { $0.run = Self.line(Entry(run: .init(model: model, startsOver: startsOver))) }
    }

    func add(_ changes: [AIChange], page: Int, cost: Double?) {
        state.withLock { state in
            state.unwritten += state.run ?? Data()
            state.run = nil
        }
        write(Entry(page: page, changes: changes.map {
            .init(line: $0.line, start: $0.range.lowerBound, end: $0.range.upperBound, old: $0.old, new: $0.new, imageDelta: $0.imageDelta, isSupported: $0.isSupported)
        }, cost: cost))
    }

    /// Pages that failed can cost something too.
    func end(cost: Double?) {
        let checkedNothing = state.withLock { state in
            defer { state.run = nil }
            return state.run != nil
        }
        if !checkedNothing, cost != nil { write(Entry(cost: cost)) }
    }

    public func decide(_ review: AIReview) {
        write(Entry(applied: review.changes.filter(\.isApplied).map(\.id)))
    }

    public func savedBook() {
        write(Entry(isInBook: true))
    }

    fileprivate func move(pdf: URL, epub: URL) {
        write(Entry(pdf: pdf.path, epub: epub.path))
    }

    private func write(_ entry: Entry) {
        state.withLock { state in
            state.unwritten += Self.line(entry)
            do {
                if !FileManager.default.fileExists(atPath: url.path) {
                    try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
                    try Data().write(to: url)
                }
                let file = try FileHandle(forWritingTo: url)
                defer { try? file.close() }
                let end = try file.seekToEnd()
                do {
                    try file.write(contentsOf: state.unwritten)
                    try file.synchronize()
                } catch {
                    try? file.truncate(atOffset: end)
                    throw error
                }
                state.unwritten = Data()
            } catch where !state.hasFailed {
                (state.failure, state.hasFailed) = (error, true)
            } catch {}
        }
    }

    /// Starts on a new line, so a line that was cut off spoils only itself.
    fileprivate static func line(_ value: some Encodable) -> Data {
        Data("\n".utf8) + (try! JSONEncoder().encode(value))
    }
}

/// A review as it was when Barg last had it open. A run that was cut short is like one the user stopped.
public struct SavedReview: Sendable, Identifiable {
    public let id: URL
    public let book: SavedBook
    public let review: AIReview
    public let unchecked: [Int]
    /// The model that checked the book last.
    public let model: String
    public let cost: Double?
    /// Whether the EPUB has every page and decision.
    public let isInBook: Bool
    let pdf, epub: URL
    let corrections: [Correction]

    public var reader: ReadingModel { ReadingModel(rawValue: book.reader)! }

    init?(contentsOf url: URL) {
        guard let lines = try? Data(contentsOf: url, options: .mappedIfSafe).split(separator: UInt8(ascii: "\n")), lines.count > 2,
              let book = (try? JSONDecoder().decode(Entry.self, from: lines[0]))?.book, book.version == SavedBook.currentVersion,
              ReadingModel(rawValue: book.reader) != nil,
              let text = try? JSONDecoder().decode(BookText.self, from: lines[1]) else { return nil }
        var review = AIReview(original: text.pages), checked: Set<Int> = [], found: [Int: [AIChange]] = [:]
        var model = "", costs: [Double?] = [], isInBook = true, pdf = book.pdf, epub = book.epub
        // A run adds its changes in page order when it ends, whatever order the pages were done in.
        func endRun() {
            for page in found.keys.sorted() { review.add(found[page]!) }
            found = [:]
        }
        for line in lines.dropFirst(2) {
            guard let entry = try? JSONDecoder().decode(Entry.self, from: line) else { continue }
            if let run = entry.run {
                endRun()
                if run.startsOver { (review, checked, costs) = (AIReview(original: text.pages), [], []) }
                model = run.model
                costs.append(nil)
            }
            if let cost = entry.cost, !costs.isEmpty { costs[costs.count - 1] = cost }
            if let page = entry.page, text.pages.indices.contains(page) {
                let changes = (entry.changes ?? []).compactMap { $0.change(on: text.pages[page], page) }
                guard changes.count == entry.changes?.count else { return nil }  // not this book's
                isInBook = false
                checked.insert(page)
                found[page] = changes
            }
            if let applied = entry.applied {
                endRun()
                isInBook = false
                review.setApplied(only: Set(applied))
            }
            if entry.isInBook == true { isInBook = true }
            (pdf, epub) = (entry.pdf ?? pdf, entry.epub ?? epub)
        }
        endRun()
        guard !checked.isEmpty else { return nil }
        (id, self.book, self.review, self.model) = (url, book, review, model)
        self.isInBook = isInBook
        unchecked = text.pages.indices.filter { !checked.contains($0) && AIModels.pagesToSend([text.pages[$0]]) > 0 }
        cost = costs.contains(nil) ? nil : costs.reduce(0) { $0 + $1! }
        (self.pdf, self.epub) = (URL(filePath: pdf), URL(filePath: epub))
        corrections = text.corrections
    }

    /// What a list of reviews shows, without the book's text.
    public struct Summary: Sendable, Identifiable, Equatable {
        public let id: URL
        public let book: SavedBook
        public let fixes, suggestions, unchecked: Int
        public var title: String { book.title }
        public var pageCount: Int { book.pagesToSend }
    }

    var summary: Summary {
        let fixes = review.changes.count { $0.isSupported }
        return Summary(id: id, book: book, fixes: fixes, suggestions: review.changes.count - fixes, unchecked: unchecked.count)
    }
}

private extension Entry.Change {
    func change(on page: OCRPage, _ index: Int) -> AIChange? {
        guard page.lines.indices.contains(line), 0 <= start, start < end, end <= page.lines[line].text.unicodeScalars.count else { return nil }
        return AIChange(page: index, line: line, range: start..<end, old: old, new: new, imageDelta: imageDelta, isSupported: isSupported)
    }
}

/// The folder with the saved reviews. They stay until the user removes them: a run was paid for.
public struct ReviewStore: Sendable {
    public enum Failure: LocalizedError {
        case unreadable
        case pdfMissing(String)

        public var errorDescription: String? {
            switch self {
            case .unreadable: "The saved review can’t be read."
            case .pdfMissing(let name): "Barg can’t find “\(name)”. If you moved or renamed the PDF, open it with Barg to continue its review."
            }
        }
    }

    public static let defaultFolder = ModelStore.defaultRoot.deletingLastPathComponent().appending(path: "Reviews")
    private let folder: URL

    public init(folder: URL = defaultFolder) {
        self.folder = folder
    }

    /// A file for a book that was just converted. It's on disk once the first page is checked.
    @concurrent
    public func start(_ result: ConversionResult, pdf: URL, reader: ReadingModel, seconds: Double) async throws -> ReviewFile {
        let book = try SavedBook(result, pdf: pdf, reader: reader, seconds: seconds)
        return ReviewFile(url: folder.appending(path: "\(UUID().uuidString).jsonl"),
                          start: ReviewFile.line(Entry(book: book)) + ReviewFile.line(BookText(pages: result.pages, corrections: result.corrections)))
    }

    /// The last one worked on first.
    @concurrent
    public func list() async -> [SavedReview.Summary] {
        let files = (try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: [.contentModificationDateKey])) ?? []
        func changed(_ url: URL) -> Date { (try? url.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate ?? .distantPast }
        return files.filter { $0.pathExtension == "jsonl" }.sorted { changed($0) > changed($1) }.compactMap { SavedReview(contentsOf: $0)?.summary }
    }

    /// The review of this very PDF, wherever it is now and whatever it's called.
    @concurrent
    public func find(_ pdf: URL, in reviews: [SavedReview.Summary]) async -> SavedReview.Summary? {
        guard let size = try? SavedBook.size(of: pdf) else { return nil }
        let candidates = reviews.filter { $0.book.pdfSize == size }
        guard !candidates.isEmpty, let hash = try? SavedBook.hash(of: pdf) else { return nil }
        return candidates.first { $0.book.pdfHash == hash }
    }

    /// The review with its book, ready to go on. `pdf` is where the PDF is now, if that's known.
    /// An EPUB that's gone will be written again beside the PDF.
    @concurrent
    public func open(_ id: URL, pdf: URL? = nil, newEPUB: @Sendable (URL) -> URL) async throws -> (saved: SavedReview, result: ConversionResult, pdf: URL, file: ReviewFile, isInBook: Bool) {
        guard let saved = SavedReview(contentsOf: id) else { throw Failure.unreadable }
        let source = pdf ?? saved.pdf
        guard FileManager.default.fileExists(atPath: source.path) else { throw Failure.pdfMissing(source.lastPathComponent) }
        guard try SavedBook.hash(of: source) == saved.book.pdfHash else { throw PDFError.changed(source) }
        let hasEPUB = FileManager.default.fileExists(atPath: saved.epub.path), epub = hasEPUB ? saved.epub : newEPUB(source)
        let file = ReviewFile(url: id)
        if source != saved.pdf || epub != saved.epub { file.move(pdf: source, epub: epub) }
        let pages = saved.review.pages, blocks = Layout.analyze(pages)
        var cleanup = Cleanup()
        cleanup.corrections = saved.corrections
        let result = ConversionResult(output: epub, title: blocks.first { $0.kind == .title }?.plainText ?? saved.book.title, pages: pages, blocks: blocks,
                                      cleanup: cleanup, recognitionSeconds: 0, cleanupSeconds: 0)
        return (saved, result, source, file, hasEPUB && saved.isInBook)
    }

    public func remove(_ id: URL) throws {
        try FileManager.default.removeItem(at: id)
    }
}
