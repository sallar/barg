import Foundation
import Testing
@testable import BargCore

/// Expected values come from the Python prototype (`mac/Scripts/make-test-vectors.py`).
private struct Vectors: Decodable {
    struct Flip: Decodable { let text: String; let flipped: String; let printed: String }
    struct CTCCase: Decodable { let frames: [[Double]]; let labels: [Int]; let expected: Double? }  // nil: impossible
    struct FuzzyCase: Decodable { let a: String; let b: String; let ratio: Double; let partial: Double }
    struct Word: Decodable { let word: String; let known: Bool; let zipf: Double; let candidates: [String]? }
    struct Diff: Decodable { let a: String; let b: String; let opcodes: [[OpcodeField]] }
    enum OpcodeField: Decodable, Equatable {
        case tag(String), index(Int)
        init(from decoder: Decoder) throws {
            let c = try decoder.singleValueContainer()
            if let i = try? c.decode(Int.self) { self = .index(i) } else { self = .tag(try c.decode(String.self)) }
        }
    }
    struct Merge: Decodable { let old: String; let new: String; let expected: String? }
    struct Otsu: Decodable { let pixels: [UInt8]; let threshold: Int }

    let visualOrder: [Flip]
    let ctc: [CTCCase]
    let fuzzy: [FuzzyCase]
    let lexicon: [Word]
    let opcodes: [Diff]
    let merges: [Merge]
    let otsu: [Otsu]

    static let shared: Vectors = try! JSONDecoder().decode(Vectors.self, from: fixture("vectors.json"))
}

private func fixture(_ name: String) throws -> Data {
    try Data(contentsOf: Bundle.module.url(forResource: "Fixtures/\(name)", withExtension: nil)!)
}

private func scalars(_ s: String) -> [Unicode.Scalar] { Array(s.unicodeScalars) }

@Suite("Matches the Python prototype")
struct OracleTests {
    @Test("A left-to-right reading becomes text that displays as printed, as the prototype's as_printed does")
    func asPrinted() {
        for case_ in Vectors.shared.visualOrder {
            #expect(String(scalars: PrintedOrder.asPrinted(scalars(case_.flipped))) == case_.printed, "\(case_.text)")
        }
    }

    @Test("CTC line scores match the prototype's forward algorithm")
    func ctcScores() {
        for case_ in Vectors.shared.ctc {
            let frames = ReaderFrames(frames: case_.frames.count, classes: case_.frames[0].count,
                                           values: case_.frames.flatMap { $0.map(Float.init) })
            let score = CTC.logProbability(frames, labels: case_.labels)
            if let expected = case_.expected {
                #expect(abs(score - expected) < 1e-4, "\(case_.labels)")
            } else {
                #expect(score == -.infinity)
            }
        }
    }

    @Test("Fuzzy ratios match RapidFuzz")
    func fuzzyRatios() {
        for case_ in Vectors.shared.fuzzy {
            #expect(abs(Fuzzy.ratio(scalars(case_.a), scalars(case_.b)) - case_.ratio) < 1e-9, "\(case_.a) / \(case_.b)")
            #expect(abs(Fuzzy.partialRatio(scalars(case_.a), scalars(case_.b)) - case_.partial) < 1e-9, "\(case_.a) / \(case_.b)")
        }
    }

    @Test("The word list knows and proposes the same words as wordfreq does in the prototype")
    func lexicon() {
        let lexicon = Lexicon(book: [])
        for word in Vectors.shared.lexicon {
            let w = scalars(word.word)
            #expect(lexicon.zipf(w) == word.zipf, "\(word.word)")
            #expect(lexicon.isKnown(w) == word.known, "\(word.word)")
            if let expected = word.candidates {
                #expect(SpellingCheck.candidates(for: w, lexicon: lexicon).map { String(scalars: $0) } == expected, "\(word.word)")
            }
        }
    }

    @Test("Edit opcodes match difflib's SequenceMatcher")
    func sequenceMatcher() {
        for case_ in Vectors.shared.opcodes {
            let ops = SequenceMatcher(scalars(case_.a), scalars(case_.b)).opcodes().map { op -> [Vectors.OpcodeField] in
                let tag = switch op.tag { case .equal: "equal"; case .replace: "replace"; case .delete: "delete"; case .insert: "insert" }
                return [.tag(tag), .index(op.i1), .index(op.i2), .index(op.j1), .index(op.j2)]
            }
            #expect(ops == case_.opcodes, "\(case_.a) / \(case_.b)")
        }
    }

    @Test("Note markers from a re-read are merged into the first reading as the prototype merges them")
    func markerMerge() {
        let lexicon = Lexicon(book: [])
        for case_ in Vectors.shared.merges {
            #expect(NoteMarkers.merge(old: case_.old, new: case_.new, isRealWord: { lexicon.zipf($0) > 0 }) == case_.expected, "\(case_.old)")
        }
    }

    @Test("Otsu thresholds match OpenCV")
    func otsuThreshold() {
        for case_ in Vectors.shared.otsu { #expect(Int(NoteMarkers.otsu(case_.pixels)) == case_.threshold) }
    }

    @Test("Layout of the prototype's OCR gives the prototype's blocks", arguments: ["scanned-hard", "notes", "notes2", "scanned-hard.ketab"])
    func layout(_ name: String) throws {
        struct OCRFile: Decodable { let pages: [OCRPage] }
        struct ExpectedBlock: Decodable, Equatable { let kind: String; let level: Int; let page: Int; let text: String }
        let pages = try JSONDecoder().decode(OCRFile.self, from: fixture("\(name).ocr.json")).pages
        let expected = try JSONDecoder().decode([ExpectedBlock].self, from: fixture("\(name).layout.json"))
        let blocks = Layout.analyze(pages).map { ExpectedBlock(kind: $0.kind.rawValue, level: $0.level, page: $0.page + 1, text: $0.text) }
        #expect(blocks == expected)
    }

    @Test("The EPUB has the prototype's files and contents, apart from its id and date", arguments: ["scanned-hard", "notes", "scanned-hard.ketab"])
    func epub(_ name: String) throws {
        struct OCRFile: Decodable { let pages: [OCRPage] }
        let pages = try JSONDecoder().decode(OCRFile.self, from: fixture("\(name).ocr.json")).pages
        let folder = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let ours = folder.appending(path: "ours.epub"), theirs = folder.appending(path: "theirs.epub")
        _ = try Converter.writeBook(pages: pages, to: ours, title: "unused")
        try fixture("\(name).epub").write(to: theirs)

        let (ourFiles, ourNames) = try unzip(ours), (theirFiles, theirNames) = try unzip(theirs)
        #expect(ourNames == theirNames)
        #expect(ourNames.first == "mimetype")
        let volatile = /urn:uuid:[0-9a-f-]+|<meta property="dcterms:modified">[^<]+|<title>[^<]*<\/title>|<dc:title>[^<]*<\/dc:title>/
        for name in theirNames {
            #expect(ourFiles[name]?.replacing(volatile, with: "") == theirFiles[name]?.replacing(volatile, with: ""), "\(name)")
        }
    }

    /// Entry names in archive order and their text, read with the system's `unzip`.
    private func unzip(_ url: URL) throws -> ([String: String], [String]) {
        func run(_ arguments: [String]) throws -> String {
            let process = Process(), pipe = Pipe()
            process.executableURL = URL(fileURLWithPath: "/usr/bin/unzip")
            process.arguments = arguments
            process.standardOutput = pipe
            try process.run()
            let data = pipe.fileHandleForReading.readDataToEndOfFile()
            process.waitUntilExit()
            #expect(process.terminationStatus == 0)
            return String(decoding: data, as: UTF8.self)
        }
        let names = try run(["-Z1", url.path]).split(separator: "\n").map(String.init)
        var files: [String: String] = [:]
        for name in names { files[name] = try run(["-p", url.path, name]) }
        return (files, names)
    }
}

@Suite("Line geometry")
struct GeometryTests {
    @Test("A line cut at a long kashida is joined back into one box")
    func mergeCutLine() {
        let right = Box(500, 100, 900, 130), left = Box(100, 102, 420, 131)
        #expect(ReadingOrder.mergeRows([right, left]) == [Box(100, 100, 900, 131)])
    }

    @Test("Boxes on different rows stay apart")
    func keepRows() {
        let boxes = [Box(100, 100, 900, 130), Box(100, 150, 900, 180)]
        #expect(ReadingOrder.mergeRows(boxes) == boxes)
    }

    @Test("Two columns are read right column first, rows top to bottom")
    func columnsRightToLeft() {
        let leftTop = Box(100, 100, 400, 130), leftBottom = Box(100, 150, 400, 180)
        let rightTop = Box(500, 100, 800, 130), rightBottom = Box(500, 150, 800, 180)
        #expect(ReadingOrder.order([leftTop, rightBottom, leftBottom, rightTop]) == [rightTop, rightBottom, leftTop, leftBottom])
    }

    @Test("A minimum-area rectangle around a tilted bar reports its length and thickness")
    func tiltedBar() {
        var points: [(x: Int, y: Int)] = []
        for x in 0..<100 { for t in 0..<5 { points.append((x, x / 10 + t)) } }
        let rect = MinimumAreaRectangle(points: points)
        #expect(rect.length > 95 && rect.length < 102)
        #expect(rect.thickness > 3 && rect.thickness < 6)
    }

    @Test("Detector input keeps the page's shape at a 1024-pixel long side, in multiples of 32")
    func detectorSize() {
        let size = LineDetection.inputSize(width: 1700, height: 2200)
        #expect(size.height == 1024 && size.width == 800)
    }
}
