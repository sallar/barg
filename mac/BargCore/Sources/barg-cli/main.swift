import BargCore
import Foundation

// Command-line front end for checking the Swift pipeline against the Python prototype.
let usage = """
    usage: barg-cli install-model --accept-license [--reader ketab]
                                                     install a reading model (Bina: CC BY-NC 4.0, Ketab: Apache 2.0)
           barg-cli convert book.pdf [-o out.epub] [--no-correct] [--dump] [--reader ketab]
           barg-cli ocr page.png [...] [--reader ketab]  OCR JSON per image, as microscopy.py writes it
           barg-cli layout book.ocr.json -o out.epub   layout and EPUB from the prototype's OCR JSON
           barg-cli clean book.ocr.json book.pdf -o out.json [--reader ketab]
                                                     junk, markers, Latin, spelling on the prototype's OCR JSON
    """

/// The reading model named by `--reader` (Bina by default).
let readingModel: ReadingModel = CommandLine.arguments.firstIndex(of: "--reader")
    .flatMap { ReadingModel(rawValue: CommandLine.arguments[$0 + 1]) } ?? .bina

func fail(_ message: String) -> Never {
    FileHandle.standardError.write(Data((message + "\n").utf8))
    exit(1)
}

func installedModels() async throws -> InstalledModels {
    guard case .ready(let models) = try await ModelStore(model: readingModel).status() else {
        fail("The model isn’t installed. Run: barg-cli install-model --accept-license --reader \(readingModel.rawValue)")
    }
    return models
}

func makeConverter() async throws -> Converter {
    try Converter(models: try await installedModels())
}

func writeJSON(_ value: some Encodable, to url: URL) throws {
    let encoder = JSONEncoder()
    encoder.outputFormatting = [.prettyPrinted, .withoutEscapingSlashes]
    try encoder.encode(value).write(to: url)
}

var arguments = Array(CommandLine.arguments.dropFirst())
if let i = arguments.firstIndex(of: "--reader"), i + 1 < arguments.count {
    arguments.removeSubrange(i...(i + 1))  // read into `readingModel`; the commands count the rest
}
switch arguments.first {
case "install-model":
    let store = ModelStore(model: readingModel), model = store.descriptor
    guard arguments.contains("--accept-license") else {
        fail("\(model.name) by \(model.author) is licensed \(model.licenseName) (\(model.licenseURL)).\n"
             + "Pass --accept-license to accept it and install \(model.downloadSize / 1_000_000) MB (\(model.pageURL)).")
    }
    _ = try await store.install { fraction in
        FileHandle.standardError.write(Data("\r  downloading \(Int(fraction * 100))%".utf8))
    }
    print("\ninstalled in \(store.root.path)")

case "convert":
    arguments.removeFirst()
    guard let input = arguments.first(where: { $0.hasSuffix(".pdf") }) else { fail(usage) }
    let pdf = URL(fileURLWithPath: input)
    var options = ConversionOptions()
    options.checkSpelling = !arguments.contains("--no-correct")
    let output = arguments.firstIndex(of: "-o").map { URL(fileURLWithPath: arguments[$0 + 1]) }
        ?? pdf.deletingPathExtension().appendingPathExtension("epub")
    let converter = try await makeConverter()
    let start = Date()
    let result = try await converter.convert(pdf: pdf, to: output, options: options) { stage in
        let line = switch stage {
        case .recognizing(let page, let count): "OCR page \(page)/\(count)"
        case .readingLatin(let line, let count): "Latin line \(line)/\(count)"
        case .checkingSpelling(let page, let count): "checking spelling, page \(page)/\(count)"
        case .writingBook: "layout and EPUB"
        }
        FileHandle.standardError.write(Data("\r  \(line)\u{1B}[K".utf8))
    }
    let total = Date().timeIntervalSince(start)
    if arguments.contains("--dump") {
        let base = output.deletingPathExtension()
        struct OCRFile: Encodable { let dpi: Double; let pages: [OCRPage] }
        try writeJSON(OCRFile(dpi: options.dpi, pages: result.pages), to: base.appendingPathExtension("ocr.json"))
        try writeJSON(result.blocks, to: base.appendingPathExtension("layout.json"))
        try writeJSON(result.corrections, to: base.appendingPathExtension("corrections.json"))
    }
    let n = result.pages.count
    let c = result.cleanup
    print(String(format: "\n%d pages -> %@  (%d headings, %d paragraphs, %d notes, %d linked)\n"
                 + "  cleanup: %d junk lines, %d note markers, %d Latin lines, %d words corrected\n"
                 + "  OCR %.1f s (%.3f s/page), cleanup %.1f s, total %.1f s",
                 n, output.path, result.headingCount, result.paragraphCount, result.noteCount, result.linkedNoteCount,
                 c.junkLines, c.noteMarkers, c.latinLines, c.corrections.count,
                 result.recognitionSeconds, result.recognitionSeconds / Double(n), result.cleanupSeconds, total))

case "ocr":
    let converter = try await makeConverter()
    for path in arguments.dropFirst() where path.hasSuffix(".png") {
        let start = Date()
        let page = try await converter.recognize(try PageImage(contentsOf: URL(fileURLWithPath: path)))
        let url = URL(fileURLWithPath: path).deletingPathExtension().appendingPathExtension("swift.json")
        try writeJSON(page, to: url)
        print(String(format: "%@: %d lines, %.2f s -> %@", path, page.lines.count, Date().timeIntervalSince(start), url.path))
    }

case "clean":
    guard arguments.count == 5, arguments[3] == "-o" else { fail(usage) }
    struct OCRFile: Codable { let dpi: Double?; var pages: [OCRPage] }
    var file = try JSONDecoder().decode(OCRFile.self, from: Data(contentsOf: URL(fileURLWithPath: arguments[1])))
    let converter = try await makeConverter()
    let pdf = try PDFSource(url: URL(fileURLWithPath: arguments[2]))
    let start = Date()
    try converter.readMarkers(&file.pages, pdf: pdf, dpi: 200)
    let cleanup = try await converter.clean(&file.pages, pdf: pdf, dpi: 200, checkSpelling: true)
    try writeJSON(file, to: URL(fileURLWithPath: arguments[4]))
    print(String(format: "%d junk lines, %d note markers, %d Latin lines, %d corrections, %.1f s", cleanup.junkLines,
                 cleanup.noteMarkers, cleanup.latinLines, cleanup.corrections.count, Date().timeIntervalSince(start)))

case "layout":
    guard arguments.count == 4, arguments[2] == "-o" else { fail(usage) }
    struct OCRFile: Decodable { let pages: [OCRPage] }
    let pages = try JSONDecoder().decode(OCRFile.self, from: Data(contentsOf: URL(fileURLWithPath: arguments[1]))).pages
    let output = URL(fileURLWithPath: arguments[3])
    let (blocks, _) = try Converter.writeBook(pages: pages, to: output, title: output.deletingPathExtension().lastPathComponent)
    try writeJSON(blocks, to: output.deletingPathExtension().appendingPathExtension("layout.json"))
    print("\(blocks.count) blocks -> \(output.path)")

default:
    fail(usage)
}
