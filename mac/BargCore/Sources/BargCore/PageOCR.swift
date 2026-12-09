import CoreML
import Foundation

/// One read line. Same shape as the prototype's OCR JSON.
public struct OCRLine: Codable, Sendable {
    public var box: Box
    public var text: String
    public var confidence: Double
    /// The line read again with its superscript note markers erased (`NoteMarkers`), made while the
    /// page image is at hand; merged into `text` after the junk filter. Not part of the JSON.
    var markedReading: String?
    /// Ketab's raised note numbers on this line, likewise (`KetabPages.markReading`).
    var ketabMarks: KetabMarks?

    enum CodingKeys: String, CodingKey { case box, text, confidence }
}

/// One page of OCR. `width` × `height` are the rendered page's pixels.
public struct OCRPage: Codable, Sendable {
    public let width: Int
    public let height: Int
    public var lines: [OCRLine]
}

/// Bina 0.4 Microscopy on Core ML: both detectors, each with its own reader, and the reading
/// with more confident text wins (the model card's router).
public final class PageRecognizer: Sendable {
    static let minimumConfidence = 0.5   // lines read less confidently are dropped
    static let confidentLine = 0.8       // lines that count towards a branch's score

    private struct Branch: @unchecked Sendable {  // MLModel predictions are thread-safe; one branch runs one page at a time.
        let detector: Detector
        let model: MLModel
        let reader: LineReader
    }

    private let branches: [Branch]
    let reader: LineReader  // for the spelling check's line scores

    public init(models: InstalledModels) throws {
        let vocabulary = try Vocabulary(contentsOf: models.vocabulary)
        let detectorConfiguration = MLModelConfiguration()
        detectorConfiguration.computeUnits = .cpuAndGPU
        let readerConfiguration = MLModelConfiguration()
        readerConfiguration.computeUnits = .cpuOnly
        branches = try Detector.allCases.map { detector in
            Branch(detector: detector,
                   model: try MLModel(contentsOf: models.detector(detector), configuration: detectorConfiguration),
                   reader: LineReader(model: try MLModel(contentsOf: models.reader, configuration: readerConfiguration),
                                      vocabulary: vocabulary))
        }
        reader = branches[0].reader
    }

    public func recognize(_ page: PageImage) async throws -> OCRPage {
        let readings = try await withThrowingTaskGroup(of: (Int, [OCRLine]).self) { group in
            for (i, branch) in branches.enumerated() {
                group.addTask { (i, try Self.read(page, branch: branch)) }
            }
            var readings = [[OCRLine]](repeating: [], count: branches.count)
            for try await (i, lines) in group { readings[i] = lines }
            return readings
        }
        func score(_ lines: [OCRLine]) -> Double {
            lines.filter { $0.confidence >= Self.confidentLine }
                .reduce(0) { $0 + Double($1.text.unicodeScalars.count) * $1.confidence }
        }
        var best = readings[0]
        for lines in readings.dropFirst() where score(lines) > score(best) { best = lines }
        for i in best.indices {
            try Task.checkCancellation()
            best[i].markedReading = try NoteMarkers.markedReading(page: page, box: best[i].box, reader: reader)
        }
        return OCRPage(width: page.width, height: page.height, lines: best)
    }

    private static func read(_ page: PageImage, branch: Branch) throws -> [OCRLine] {
        let detected = try detect(page, branch: branch)
        let boxes = ReadingOrder.mergeRows(ReadingOrder.order(ReadingOrder.extendLeft(detected, page: page)))
        var lines: [OCRLine] = []
        for box in boxes {
            try Task.checkCancellation()
            let (text, confidence) = try branch.reader.read(LineCrop(page: page, box: box))
            guard confidence >= minimumConfidence, text.contains(where: { !$0.isWhitespace }) else { continue }
            func round1(_ v: Double) -> Double { (v * 10).rounded(.toNearestOrEven) / 10 }
            lines.append(OCRLine(box: Box(round1(box.x0), round1(box.y0), round1(box.x1), round1(box.y1)), text: text,
                                 confidence: (confidence * 10_000).rounded(.toNearestOrEven) / 10_000))
        }
        return removeNoise(lines)
    }

    private static func detect(_ page: PageImage, branch: Branch) throws -> [Box] {
        let (w, h) = LineDetection.inputSize(width: page.width, height: page.height)
        let small = Resample.resize(page.rgb, width: page.width, height: page.height, channels: 3, toWidth: w, toHeight: h)
        let x = try MLMultiArray(shape: [1, 3, NSNumber(value: h), NSNumber(value: w)], dataType: .float16)
        x.withUnsafeMutableBufferPointer(ofType: Float16.self) { buffer, strides in
            for c in 0..<3 {
                for y in 0..<h {
                    for i in 0..<w {
                        buffer[c * strides[1] + y * strides[2] + i * strides[3]] = Float16(Float(small[3 * (y * w + i) + c]) / 127.5 - 1)
                    }
                }
            }
        }
        let input = try MLDictionaryFeatureProvider(dictionary: ["x": x])
        let output = try branch.model.prediction(from: input).featureValue(for: "prob")!.multiArrayValue!
        let mh = output.shape[2].intValue, mw = output.shape[3].intValue
        var probability = [Float](repeating: 0, count: mw * mh)
        output.withUnsafeBufferPointer(ofType: Float16.self) { buffer in
            let ys = output.strides[2].intValue, xs = output.strides[3].intValue
            for y in 0..<mh { for i in 0..<mw { probability[y * mw + i] = Float(buffer[y * ys + i * xs]) } }
        }
        return LineDetection.boxes(probability: probability, mapWidth: mw, mapHeight: mh, detector: branch.detector,
                                   pageWidth: page.width, pageHeight: page.height)
    }

    /// Drops tiny noise boxes and duplicate reads of the same text (the model card's clean-up):
    /// a line overlapping a longer one by more than half and reading nearly the same goes.
    static func removeNoise(_ lines: [OCRLine]) -> [OCRLine] {
        guard !lines.isEmpty else { return lines }
        let typical = median(lines.map(\.box.height))
        let kept = lines.filter { $0.box.height >= 0.4 * typical }
        let texts = kept.map { Array($0.text.unicodeScalars) }
        let compact = texts.map { $0.filter { $0 != " " } }

        func overlapOfSmaller(_ a: Box, _ b: Box) -> Double {
            let iw = min(a.x1, b.x1) - max(a.x0, b.x0), ih = min(a.y1, b.y1) - max(a.y0, b.y0)
            guard iw > 0 && ih > 0 else { return 0 }
            return iw * ih / max(1e-6, min(a.width * a.height, b.width * b.height))
        }
        var dropped = Set<Int>()
        for i in kept.indices {
            for j in kept.indices {
                if i == j || dropped.contains(j) || texts[i].count > texts[j].count || (texts[i].count == texts[j].count && i > j) {
                    continue
                }
                if overlapOfSmaller(kept[i].box, kept[j].box) > 0.5 && Fuzzy.partialRatio(compact[i], compact[j]) >= 80 {
                    dropped.insert(i)
                    break
                }
            }
        }
        return kept.indices.filter { !dropped.contains($0) }.map { kept[$0] }
    }
}
