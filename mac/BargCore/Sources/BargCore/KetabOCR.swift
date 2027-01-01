// Adapted from Ketab OCR (https://github.com/iw4p/ketab-ocr, © 2026 iw4p, Apache License 2.0; full
// text in licenses/Apache-2.0.txt): book/text_lines.py, book/analyze.py (line_crop) and ocr.py, by way
// of pdf2epub/ketab.py. Modified: ported to Swift; DBNet's unclip grows the minimum-area rectangle by
// the same distance on every side instead of offsetting a polygon. See NOTICE.md.

import Foundation

/// The two networks of Ketab OCR, on whichever runtime runs them. Everything around them (input
/// preparation, line boxes, decoding, reading order) is in `KetabPages`, so runtimes differ only here.
public protocol KetabRuntime: Sendable {
    /// The reader's symbols; class k is symbol k − 1, class 0 is the CTC blank.
    var alphabet: [Unicode.Scalar] { get }
    /// Line image height the reader expects.
    var lineHeight: Int { get }
    /// Text probability per pixel for a page, given as (1, 3, height, width) floats; same size out.
    func lineProbability(_ input: [Float], width: Int, height: Int) throws -> [Float]
    /// Log-probabilities for one line, given as (1, 1, lineHeight, width) floats whose first
    /// `inkWidth` columns are the line. Returns the valid frames only.
    func readLine(_ input: [Float], width: Int, inkWidth: Int) throws -> ReaderFrames
}

/// Per-frame log-probabilities over a reader's classes (blank = 0).
public struct ReaderFrames: Sendable {
    public let frames: Int
    public let classes: Int
    public private(set) var values: [Float]

    public init(frames: Int, classes: Int, values: [Float]) {
        (self.frames, self.classes, self.values) = (frames, classes, values)
    }

    subscript(t: Int, k: Int) -> Float { values[t * classes + k] }

    /// Counts class `from` as class `to`: its probability is added there, and it is never read itself.
    mutating func fold(_ from: Int, into to: Int) {
        for t in 0..<frames {
            let a = self[t, from], b = self[t, to]
            let high = max(a, b)
            if high > -.infinity { values[t * classes + to] = high + log1p(exp(min(a, b) - high)) }
            values[t * classes + from] = -.infinity
        }
    }

    func best(_ t: Int) -> (k: Int, logProbability: Float) {
        var best = 0, value = self[t, 0]
        for k in 1..<classes where self[t, k] > value { (best, value) = (k, self[t, k]) }
        return (best, value)
    }
}

/// Ketab OCR on a page: DBNet line boxes, our reading order, then one reader run per line.
struct KetabPages: LineScoring {
    // Line detector (PaddleOCR PP-OCRv5 mobile, DBNet), PaddleX's defaults as Ketab uses them.
    static let longSide = 960
    static let threshold: Float = 0.3     // pixel probability that counts as text
    static let boxThreshold = 0.6         // mean probability inside a box to keep it
    static let unclipRatio = 1.5          // how far to grow the shrunk text kernel back
    static let minimumSize = 3.0
    static let mean: [Float] = [0.485, 0.456, 0.406], deviation: [Float] = [0.229, 0.224, 0.225]
    // Reader.
    static let maxWidth = 1600            // longer lines are squeezed to this width
    static let padRight = 16              // blank columns after each line, as the model saw in training
    static let cropX = 0.3                // margins around a line box, in line heights; none above or below
    static let markTop = 0.15             // room above a line when reading its raised note numbers
    static let minimumConfidence = 0.5
    /// Symbols that aren't text for us, and what their probability counts as (nil: nothing, CTC's blank).
    /// v11 writes U+E0F1 before a raised note number, which its author says must be taken out, and «ي»
    /// where the page prints two dots under a final ye, which Persian text spells «ی». Folding them in
    /// the reader's output keeps decoding, note numbers and the spelling check's scores in step.
    static let folds: [(symbol: Unicode.Scalar, to: Unicode.Scalar?)] = [("\u{E0F1}", nil), ("\u{064A}", "\u{06CC}")]
    static let digits = Set("۰۱۲۳۴۵۶۷۸۹0123456789".unicodeScalars)

    let runtime: any KetabRuntime
    let ids: [Unicode.Scalar: Int]

    init(runtime: any KetabRuntime) {
        self.runtime = runtime
        ids = Dictionary(runtime.alphabet.enumerated().map { ($1, $0 + 1) }, uniquingKeysWith: { a, _ in a })
    }

    func recognize(_ page: PageImage) throws -> OCRPage {
        let boxes = ReadingOrder.mergeRows(ReadingOrder.order(try lines(page)))
        var lines: [OCRLine] = []
        for box in boxes {
            try Task.checkCancellation()
            let (text, confidence) = try read(page, box: box)
            guard text.contains(where: { !$0.isWhitespace }), confidence >= Self.minimumConfidence else { continue }
            func round1(_ v: Double) -> Double { (v * 10).rounded(.toNearestOrEven) / 10 }
            var line = OCRLine(box: Box(round1(box.x0), round1(box.y0), round1(box.x1), round1(box.y1)), text: text,
                               confidence: (confidence * 10_000).rounded(.toNearestOrEven) / 10_000)
            line.ketabMarks = try markReading(page, box: line.box)
            lines.append(line)
        }
        return OCRPage(width: page.width, height: page.height, lines: lines)
    }

    // MARK: - Lines

    /// Detector input: long side at most 960, both sides multiples of 32, three channels, ImageNet
    /// normalisation.
    static func detectorInput(_ page: PageImage) -> (input: [Float], width: Int, height: Int) {
        let (h, w) = (page.height, page.width)
        let ratio = max(h, w) > longSide ? Double(longSide) / Double(max(h, w)) : 1
        func snap(_ v: Int) -> Int { max(Int((Double(Int(Double(v) * ratio)) / 32).rounded(.toNearestOrEven)) * 32, 32) }
        let (rh, rw) = (snap(h), snap(w))
        let gray = (rh, rw) == (h, w) ? page.gray
            : Resample.resize(page.gray, width: w, height: h, channels: 1, toWidth: rw, toHeight: rh, filter: .bilinear)
        var input = [Float](repeating: 0, count: 3 * rw * rh)
        for c in 0..<3 {
            for i in 0..<(rw * rh) { input[c * rw * rh + i] = (Float(gray[i]) / 255 - mean[c]) / deviation[c] }
        }
        return (input, rw, rh)
    }

    func lines(_ page: PageImage) throws -> [Box] {
        let (input, mw, mh) = Self.detectorInput(page)
        let probability = try runtime.lineProbability(input, width: mw, height: mh)
        let sx = Double(page.width) / Double(mw), sy = Double(page.height) / Double(mh)
        var boxes: [Box] = []
        for points in LineDetection.components(of: probability.map { $0 > Self.threshold }, width: mw, height: mh)
        where points.count >= 4 {
            let rect = MinimumAreaRectangle(points: points)
            let (w, h) = (rect.alongAxis, rect.acrossAxis)
            guard min(w, h) >= Self.minimumSize,
                  Self.meanInside(probability, width: mw, height: mh, corners: rect.corners()) >= Self.boxThreshold else { continue }
            let d = w * h * Self.unclipRatio / (2 * (w + h))  // DBNet's unclip distance, area × ratio / perimeter
            guard min(w, h) + 2 * d >= Self.minimumSize + 2 else { continue }
            let corners = rect.corners(growingBy: d)
            func clip(_ v: Double, _ limit: Int) -> Double { min(max(v, 0), Double(limit)) }
            let x0 = clip(corners.map(\.x).min()! * sx, page.width), x1 = clip(corners.map(\.x).max()! * sx, page.width)
            let y0 = clip(corners.map(\.y).min()! * sy, page.height), y1 = clip(corners.map(\.y).max()! * sy, page.height)
            boxes.append(Box(x0.rounded(.toNearestOrEven), y0.rounded(.toNearestOrEven),
                             x1.rounded(.toNearestOrEven), y1.rounded(.toNearestOrEven)))
        }
        return boxes
    }

    /// Mean text probability inside a (rotated) rectangle given by its corners, the pixels OpenCV's
    /// `fillPoly` would fill (corners truncated to whole pixels).
    static func meanInside(_ probability: [Float], width: Int, height: Int, corners: [(x: Double, y: Double)]) -> Double {
        let x0 = max(0, min(Int(corners.map(\.x).min()!.rounded(.down)), width - 1))
        let x1 = max(0, min(Int(corners.map(\.x).max()!.rounded(.up)), width - 1))
        let y0 = max(0, min(Int(corners.map(\.y).min()!.rounded(.down)), height - 1))
        let y1 = max(0, min(Int(corners.map(\.y).max()!.rounded(.up)), height - 1))
        let polygon = corners.map { (x: Double(Int($0.x - Double(x0))), y: Double(Int($0.y - Double(y0)))) }
        // Inside the convex polygon or within half a pixel of an edge, whichever way round its corners
        // go: OpenCV also fills the pixels its line drawing puts on the edges (2.6% of pixels differ
        // on random rectangles, against 15% for a strict inside test).
        func inside(_ px: Double, _ py: Double) -> Bool {
            var sign = 0.0
            for i in polygon.indices {
                let a = polygon[i], b = polygon[(i + 1) % polygon.count]
                let length = max(1, ((b.x - a.x) * (b.x - a.x) + (b.y - a.y) * (b.y - a.y)).squareRoot())
                let distance = ((b.x - a.x) * (py - a.y) - (b.y - a.y) * (px - a.x)) / length
                if abs(distance) > 0.5 {
                    if sign == 0 { sign = distance } else if (distance > 0) != (sign > 0) { return false }
                }
            }
            return true
        }
        var sum = 0.0, count = 0
        for y in y0...y1 {
            for x in x0...x1 where inside(Double(x - x0), Double(y - y0)) {
                sum += Double(probability[y * width + x])
                count += 1
            }
        }
        return count == 0 ? 0 : sum / Double(count)
    }

    // MARK: - Reader

    struct LineInput {
        let pixels: [Float]       // lineHeight × width, ink = 1
        let width: Int
        let frameX: (Int) -> Double  // an output frame's x on the page
    }

    /// Ketab's line crop and preprocessing: margins, cut oversized blank margins, 48 px high, ink = 1.
    func lineInput(_ page: PageImage, box: Box, top: Double = 0) -> LineInput {
        let h = max(4, box.height), lineHeight = runtime.lineHeight
        let x0 = Int(max(0, box.x0 - Self.cropX * h))
        let rowStart = Int(max(0, box.y0 - top * h)), rowEnd = Int(min(Double(page.height), box.y1))
        let colEnd = Int(min(Double(page.width), box.x1 + Self.cropX * h))
        let (crop, cw, ch, left) = Self.trimMargins(page.gray, pageWidth: page.width, rows: rowStart..<max(rowStart, rowEnd), columns: x0..<max(x0, colEnd))
        let newWidth = max(8, min(Self.maxWidth, Int((Double(cw) * Double(lineHeight) / Double(ch)).rounded(.toNearestOrEven))))
        let resized = Resample.resize(crop, width: cw, height: ch, channels: 1, toWidth: newWidth, toHeight: lineHeight, filter: .opencvArea)
        let pixels = resized.map { 1 - Float($0) / 255 }
        return LineInput(pixels: pixels, width: newWidth) { t in Double(x0 + left) + Double(4 * t + 2) * Double(cw) / Double(newWidth) }
    }

    /// Cuts blank margins larger than 0.6 (above and below) or 1.5 (left and right) times the text
    /// height. Returns the pixels, their size, and how many columns were cut on the left.
    static func trimMargins(_ gray: [UInt8], pageWidth: Int, rows: Range<Int>, columns: Range<Int>)
        -> (pixels: [UInt8], width: Int, height: Int, left: Int) {
        guard !rows.isEmpty, !columns.isEmpty else { return ([UInt8](repeating: 255, count: 64), 8, 8, 0) }
        func value(_ y: Int, _ x: Int) -> UInt8 { gray[(rows.lowerBound + y) * pageWidth + columns.lowerBound + x] }
        let (w, h) = (columns.count, rows.count)
        var lo = UInt8.max, hi = UInt8.min
        for y in 0..<h { for x in 0..<w { let v = value(y, x); lo = min(lo, v); hi = max(hi, v) } }
        func cut(_ y0: Int, _ y1: Int, _ x0: Int, _ x1: Int) -> [UInt8] {
            var out: [UInt8] = []
            out.reserveCapacity((y1 - y0) * (x1 - x0))
            for y in y0..<y1 { for x in x0..<x1 { out.append(value(y, x)) } }
            return out
        }
        guard Int(hi) - Int(lo) >= 40 else { return (cut(0, h, 0, w), w, h, 0) }
        let middle = (Double(lo) + Double(hi)) / 2
        var top = h, bottom = -1, left = w, right = -1
        for y in 0..<h {
            for x in 0..<w where Double(value(y, x)) < middle {
                (top, bottom, left, right) = (min(top, y), max(bottom, y), min(left, x), max(right, x))
            }
        }
        bottom += 1
        right += 1
        let th = Double(bottom - top)
        let pv = max(2, Int((0.6 * th).rounded(.toNearestOrEven))), ph = max(2, Int((1.5 * th).rounded(.toNearestOrEven)))
        let x0 = max(0, left - ph), y0 = max(0, top - pv), y1 = min(h, bottom + pv), x1 = min(w, right + ph)
        return (cut(y0, y1, x0, x1), x1 - x0, y1 - y0, x0)
    }

    /// The reader's log-probabilities for one prepared line (one line per run: what shares a batch
    /// changes the reading).
    func frames(_ page: PageImage, box: Box) throws -> ReaderFrames { try frames(lineInput(page, box: box)) }

    func frames(_ line: LineInput) throws -> ReaderFrames {
        let lineHeight = runtime.lineHeight
        let width = (line.width + Self.padRight + 3) / 4 * 4
        var input = [Float](repeating: 0, count: lineHeight * width)
        for y in 0..<lineHeight {
            for x in 0..<line.width { input[y * width + x] = line.pixels[y * line.width + x] }
        }
        var frames = try runtime.readLine(input, width: width, inkWidth: line.width)
        for (symbol, to) in Self.folds {
            if let from = ids[symbol] { frames.fold(from, into: to.flatMap { ids[$0] } ?? 0) }
        }
        return frames
    }

    /// The symbols greedy CTC keeps, with each one's frame.
    private func symbols(_ lp: ReaderFrames) -> [(t: Int, symbol: Unicode.Scalar, probability: Double)] {
        var out: [(t: Int, symbol: Unicode.Scalar, probability: Double)] = []
        var previous = 0
        for t in 0..<lp.frames {
            let (k, value) = lp.best(t)
            let p = exp(Double(value))
            if k != 0 && k != previous {
                out.append((t, runtime.alphabet[k - 1], p))
            } else if k != 0, !out.isEmpty {
                out[out.count - 1].probability = max(out[out.count - 1].probability, p)  // a letter's best frame
            }
            previous = k
        }
        return out
    }

    /// Logical text as printed, and the mean peak probability per letter.
    func read(_ page: PageImage, box: Box) throws -> (text: String, confidence: Double) {
        let read = symbols(try frames(lineInput(page, box: box)))
        let visual = Layout.stripped(String(scalars: read.map(\.symbol)))
        let confidence = read.isEmpty ? 0 : read.map(\.probability).reduce(0, +) / Double(read.count)
        return (KetabText.tidy(Layout.stripped(Bidi.logicalFromVisual(visual))), confidence)
    }

    // MARK: - Note markers

    /// Raised note numbers on a line: the line re-read with a placeholder at each mark that has
    /// digits over it, and those digits. Placed after the junk filter (`placeKetabMarkers`).
    func markReading(_ page: PageImage, box: Box) throws -> KetabMarks? {
        let marks = NoteMarkers.superscripts(page: page, box: box)
        guard !marks.isEmpty, marks.count <= NoteMarkers.maxMarks else { return nil }
        // Read again with room above the line, so the raised numbers are in the crop; the reader's
        // frame positions show which digits sit over each mark.
        let above = lineInput(page, box: box, top: Self.markTop)
        let read = symbols(try frames(above)).map { (x: above.frameX($0.t), symbol: $0.symbol) }
        let h = box.height
        let numbers = marks.map { m in
            String(scalars: read.filter { Self.digits.contains($0.symbol) && Double(m.x) - 0.3 * h <= $0.x && $0.x <= Double(m.x + m.width) + 0.3 * h }.map(\.symbol))
        }
        let kept = zip(marks, numbers).filter { !$0.1.isEmpty }
        guard !kept.isEmpty else { return nil }
        let line = lineInput(page, box: box)
        var visual = symbols(try frames(line)).map { (x: line.frameX($0.t), symbol: $0.symbol) }
        for (i, (m, _)) in kept.enumerated() { visual.append((Double(m.x) + Double(m.width) / 2, NoteMarkers.holders[i])) }
        visual = visual.enumerated().sorted { $0.element.x != $1.element.x ? $0.element.x < $1.element.x : $0.offset < $1.offset }.map(\.element)
        let text = KetabText.tidy(Layout.stripped(Bidi.logicalFromVisual(Layout.stripped(String(scalars: visual.map(\.symbol))))))
        return KetabMarks(reading: text, numbers: kept.map(\.1))
    }

    // MARK: - Spelling check

    func score(_ lp: ReaderFrames, text: [Unicode.Scalar]) -> Double {
        var labels: [Int] = []
        for s in Bidi.visualLabel(text) {  // the reader emits characters left to right, as displayed
            guard let id = ids[s] else { return -.infinity }
            labels.append(id)
        }
        return CTC.logProbability(lp, labels: labels)
    }
}

/// A Ketab line's raised note numbers, waiting for the junk filter and the page check.
struct KetabMarks: Sendable {
    let reading: String   // the line re-read with NoteMarkers.holders where each numbered mark sits
    let numbers: [String] // the digits over each of those marks
}
