import Foundation

/// Where a conversion is. Pages are 1-based.
public enum ConversionStage: Sendable, Equatable {
    case recognizing(page: Int, of: Int)
    case readingLatin(line: Int, of: Int)  // Latin-script lines, read again with Vision
    case checkingSpelling(page: Int, of: Int)
    case writingBook  // layout and EPUB
}

public struct ConversionOptions: Sendable {
    public var checkSpelling = true
    public var dpi = 200.0
    public var coverDPI = 110.0
    public var author = ""

    public init() {}
}

/// What the text steps between OCR and layout changed.
public struct Cleanup: Sendable {
    public var junkLines = 0      // stamps, seals and handwriting dropped
    public var noteMarkers = 0    // superscript note markers found
    public var latinLines = 0     // lines re-read with Vision
    public var corrections: [Correction] = []
}

public struct ConversionResult: Sendable {
    public let output: URL
    public let title: String
    public let pages: [OCRPage]
    public let blocks: [Block]
    public let cleanup: Cleanup
    public let recognitionSeconds: Double
    public let cleanupSeconds: Double

    public var corrections: [Correction] { cleanup.corrections }
    public var headingCount: Int { blocks.filter { $0.kind == .heading }.count }
    public var paragraphCount: Int { blocks.filter { $0.kind == .p }.count }
    public var noteCount: Int { blocks.filter { $0.kind == .note }.count }
    /// Notes that a marker in the text links to.
    public var linkedNoteCount: Int {
        let linked = Set(blocks.filter { $0.kind != .note }.flatMap { b in
            Layout.noteRef.matches(in: b.text, range: NSRange(b.text.startIndex..., in: b.text)).map { (b.text as NSString).substring(with: $0.range(at: 1)) }
        })
        return blocks.filter { $0.kind == .note && linked.contains($0.note) }.count
    }
}

/// PDF → OCR → junk filter → note markers → Latin lines → spelling check → layout → EPUB.
public struct Converter: Sendable {
    /// Pages processed at once. On an M4 Max, 1 → 8 pages took OCR from 0.18 to 0.031 s per page;
    /// more gained nothing.
    static let pagesInFlight = min(8, max(2, ProcessInfo.processInfo.activeProcessorCount / 2))
    /// The reading model: Bina's detectors, router and reader, or Ketab OCR's detector and reader.
    private enum Reader: Sendable {
        case bina(PageRecognizer)
        case ketab(KetabPages)
    }

    private let reader: Reader

    /// The installed reading model: Bina 0.4 Microscopy, or Ketab OCR on Core ML (CPU).
    public init(models: InstalledModels) throws {
        switch models.model {
        case .bina: reader = .bina(try PageRecognizer(models: models))
        case .ketab: reader = .ketab(KetabPages(runtime: try KetabCoreML(detector: models.ketabDetector, reader: models.ketabReader(width:),
                                                                                     alphabet: models.ketabAlphabet)))
        }
    }

    /// Ketab OCR, on the given runtime.
    public init(ketab runtime: any KetabRuntime) {
        reader = .ketab(KetabPages(runtime: runtime))
    }

    private var scorer: any LineScoring {
        switch reader {
        case .bina(let recognizer): recognizer.reader
        case .ketab(let pages): pages
        }
    }

    /// Runs off the caller's actor; checks for cancellation between pages.
    @concurrent
    public func convert(pdf: URL, to output: URL, options: ConversionOptions = ConversionOptions(),
                        progress: @escaping @Sendable (ConversionStage) -> Void) async throws -> ConversionResult {
        let source = try PDFSource(url: pdf)
        let count = source.pageCount

        var start = Date()
        // A few pages in flight at once keeps both the GPU (detectors) and the CPU (reader) busy.
        // Rendering stays on this task: CGPDFDocument renders one page at a time.
        var recognized = [OCRPage?](repeating: nil, count: count)
        try await withThrowingTaskGroup(of: (Int, OCRPage).self) { group in
            var next = 0, done = 0
            func submit() {
                let index = next, image = source.render(page: index, dpi: options.dpi)
                group.addTask { [self] in (index, try await recognize(image)) }
                next += 1
            }
            while next < min(Self.pagesInFlight, count) { submit() }
            while let (index, page) = try await group.next() {
                recognized[index] = page
                done += 1
                progress(.recognizing(page: done, of: count))
                if next < count { try Task.checkCancellation(); submit() }
            }
        }
        var pages = recognized.map { $0! }
        let recognitionSeconds = Date().timeIntervalSince(start)

        start = Date()
        let cleanup = try await clean(&pages, pdf: source, dpi: options.dpi, checkSpelling: options.checkSpelling, progress: progress)
        let cleanupSeconds = Date().timeIntervalSince(start)

        try Task.checkCancellation()
        progress(.writingBook)
        let (blocks, title) = try Self.writeBook(pages: pages, to: output,
                                                 title: pdf.deletingPathExtension().lastPathComponent,
                                                 author: options.author, coverPNG: source.png(page: 0, dpi: options.coverDPI))
        return ConversionResult(output: output, title: title, pages: pages, blocks: blocks, cleanup: cleanup,
                                recognitionSeconds: recognitionSeconds, cleanupSeconds: cleanupSeconds)
    }

    /// The text steps between OCR and layout, in the prototype's order (`pdf2epub/pipeline.py`).
    public func clean(_ pages: inout [OCRPage], pdf: PDFSource, dpi: Double, checkSpelling: Bool,
                      progress: @escaping @Sendable (ConversionStage) -> Void = { _ in }) async throws -> Cleanup {
        var cleanup = Cleanup()
        cleanup.junkLines = SpellingCheck.dropJunk(&pages)
        switch reader {
        case .bina: cleanup.noteMarkers = SpellingCheck.placeMarkers(&pages)
        case .ketab: cleanup.noteMarkers = NoteMarkers.placeKetabMarkers(&pages)
        }
        cleanup.latinLines = try await LatinLines.reread(pages: &pages, pdf: pdf, ocrDPI: dpi, pagesInFlight: Self.pagesInFlight) {
            progress(.readingLatin(line: $0, of: $1))
        }
        if checkSpelling {
            let count = pages.count
            progress(.checkingSpelling(page: 0, of: count))
            cleanup.corrections = try await SpellingCheck.run(pages: &pages, pdf: pdf, dpi: dpi, reader: scorer,
                                                              pagesInFlight: Self.pagesInFlight) {
                progress(.checkingSpelling(page: $0, of: count))
            }
        }
        return cleanup
    }

    /// Marker re-reads for OCR that came from elsewhere (the prototype's JSON), from `pdf`'s pages.
    /// `convert` makes them during OCR instead.
    public func readMarkers(_ pages: inout [OCRPage], pdf: PDFSource, dpi: Double) throws {
        for p in pages.indices {
            let image = pdf.render(page: p, dpi: dpi)
            for l in pages[p].lines.indices {
                let box = pages[p].lines[l].box
                switch reader {
                case .bina(let recognizer):
                    pages[p].lines[l].markedReading = try NoteMarkers.markedReading(page: image, box: box, reader: recognizer.reader)
                case .ketab(let ketab):
                    pages[p].lines[l].ketabMarks = try ketab.markReading(image, box: box)
                }
            }
        }
    }

    /// Layout and EPUB from OCR pages. The book's title is its detected title page, else `title`.
    public static func writeBook(pages: [OCRPage], to output: URL, title: String, author: String = "",
                                 coverPNG: Data? = nil) throws -> (blocks: [Block], title: String) {
        let blocks = Layout.analyze(pages)
        let title = blocks.first { $0.kind == .title }?.plainText ?? title
        try EPUBWriter.write(blocks, to: output, title: title, author: author, coverPNG: coverPNG)
        return (blocks, title)
    }

    /// OCR of one page image, for comparing with the Python pipeline on identical pixels.
    public func recognize(_ page: PageImage) async throws -> OCRPage {
        switch reader {
        case .bina(let recognizer): try await recognizer.recognize(page)
        case .ketab(let ketab): try ketab.recognize(page)
        }
    }
}
