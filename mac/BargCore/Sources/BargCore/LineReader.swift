import CoreML
import Foundation

/// A 64-pixel-high line image for the reader: ink = 1, paper = 0, row-major.
struct LineCrop {
    static let height = 64
    let width: Int
    let ink: [Float]

    /// Crops `box` with 20% vertical and 30% horizontal margins (of the line height), scales it to
    /// 64 px high and maps ink to 1. Light text on a dark ground is detected and read inverted.
    init(page: PageImage, box: Box) {
        let h = box.height
        let ix0 = Int((box.x0 - 0.3 * h).rounded(.down)), ix1 = Int((box.x1 + 0.3 * h).rounded(.up))
        let iy0 = Int((box.y0 - 0.2 * h).rounded(.down)), iy1 = Int((box.y1 + 0.2 * h).rounded(.up))
        let cw = ix1 - ix0, ch = iy1 - iy0
        let dark = Self.isDark(page: page, box: box)
        var canvas = [UInt8](repeating: dark ? 0 : 255, count: cw * ch)
        let sx0 = max(0, ix0), sy0 = max(0, iy0), sx1 = min(page.width, ix1), sy1 = min(page.height, iy1)
        if sx1 > sx0 && sy1 > sy0 {
            for y in sy0..<sy1 {
                let src = y * page.width, dst = (y - iy0) * cw - ix0
                for x in sx0..<sx1 { canvas[dst + x] = page.gray[src + x] }
            }
        }
        let width = max(1, Int((Double(cw) * 64 / Double(ch)).rounded(.toNearestOrEven)))
        let scaled = Resample.resize(canvas, width: cw, height: ch, channels: 1, toWidth: width, toHeight: Self.height)
        self.width = width
        self.ink = scaled.map { dark ? Float($0) / 255 : 1 - Float($0) / 255 }
    }

    /// Light-on-dark when the bright tail of the box's histogram is far longer than the dark tail.
    private static func isDark(page: PageImage, box: Box) -> Bool {
        let x0 = max(0, Int(box.x0)), x1 = min(page.width, Int(box.x1) + 1)
        let y0 = max(0, Int(box.y0)), y1 = min(page.height, Int(box.y1) + 1)
        guard x1 > x0 && y1 > y0 else { return false }
        var histogram = [Int](repeating: 0, count: 256)
        for y in y0..<y1 { for x in x0..<x1 { histogram[Int(page.gray[y * page.width + x])] += 1 } }
        let n = (x1 - x0) * (y1 - y0)
        var cumulative = histogram
        for v in 1..<256 { cumulative[v] += cumulative[v - 1] }
        // The k-th smallest value (0-based): the first level whose cumulative count exceeds k.
        func value(at k: Int) -> Double { Double(cumulative.firstIndex { $0 > k } ?? 255) }
        func percentile(_ q: Double) -> Double {
            let x = q * Double(n - 1), i = Int(x.rounded(.down)), g = x - Double(i)
            let lo = value(at: i), hi = value(at: min(i + 1, n - 1))
            return lo + g * (hi - lo)
        }
        let (lo, mid, hi) = (percentile(0.02), percentile(0.5), percentile(0.98))
        return hi - mid > 2 * (mid - lo) + 8
    }
}

/// A line reader as the spelling check uses it: a line's log-probabilities, and how likely they
/// make a given text.
protocol LineScoring: Sendable {
    func frames(_ page: PageImage, box: Box) throws -> ReaderFrames
    func score(_ lp: ReaderFrames, text: [Unicode.Scalar]) -> Double
}

/// The CTC line reader: line image → per-frame log-probabilities over the vocabulary (blank = 0).
struct LineReader: LineScoring, @unchecked Sendable {  // MLModel predictions are thread-safe; each branch still gets its own instance.
    let model: MLModel
    let vocabulary: Vocabulary

    typealias Frames = ReaderFrames

    func frames(_ page: PageImage, box: Box) throws -> ReaderFrames { try frames(LineCrop(page: page, box: box)) }

    func frames(_ crop: LineCrop) throws -> Frames {
        let padded = (crop.width + 7) / 8 * 8
        let x = try MLMultiArray(shape: [1, 1, 64, NSNumber(value: padded)], dataType: .float16)
        x.withUnsafeMutableBufferPointer(ofType: Float16.self) { buffer, strides in
            let rowStride = strides[2]
            for y in 0..<LineCrop.height {
                for i in 0..<padded { buffer[y * rowStride + i] = i < crop.width ? Float16(crop.ink[y * crop.width + i]) : 0 }
            }
        }
        let widths = try MLMultiArray(shape: [1], dataType: .int32)
        widths[0] = NSNumber(value: crop.width)
        let input = try MLDictionaryFeatureProvider(dictionary: ["x": x, "widths": widths])
        let output = try model.prediction(from: input).featureValue(for: "logprobs")!.multiArrayValue!
        let frames = (crop.width + 3) / 4, classes = output.shape[2].intValue
        var values = [Float](repeating: 0, count: frames * classes)
        output.withUnsafeBufferPointer(ofType: Float16.self) { buffer in
            let ts = output.strides[1].intValue, ks = output.strides[2].intValue
            for t in 0..<frames { for k in 0..<classes { values[t * classes + k] = Float(buffer[t * ts + k * ks]) } }
        }
        return Frames(frames: frames, classes: classes, values: values)
    }

    /// Greedy CTC decoding: the best symbol per frame, repeats collapsed, blanks dropped; the
    /// confidence is the mean probability of the kept frames. Text comes back in logical order.
    func read(_ crop: LineCrop) throws -> (text: String, confidence: Double) {
        let lp = try frames(crop)
        var symbols: [Unicode.Scalar] = []
        var probabilities: [Double] = []
        var previous = -1
        for t in 0..<lp.frames {
            var best = 0, bestValue = lp[t, 0]
            for k in 1..<lp.classes where lp[t, k] > bestValue { (best, bestValue) = (k, lp[t, k]) }
            if best != 0 && best != previous {
                symbols.append(vocabulary.symbols[best - 1])
                probabilities.append(exp(Double(bestValue)))
            }
            previous = best
        }
        let confidence = probabilities.isEmpty ? 0 : probabilities.reduce(0, +) / Double(probabilities.count)
        return (String(scalars: PrintedOrder.asPrinted(symbols)), confidence)
    }

    /// log P(text | line image): the CTC forward score of `text` (logical order) on these frames.
    func score(_ lp: Frames, text: [Unicode.Scalar]) -> Double {
        var labels: [Int] = []
        for s in Bidi.visualLabel(text) {  // the reader emits characters left to right, as displayed
            guard let id = vocabulary.ids[s] else { return -.infinity }
            labels.append(id)
        }
        return CTC.logProbability(lp, labels: labels)
    }
}

/// A reader's left-to-right reading of a line → logical text that displays exactly as printed
/// (port of `ocr.as_printed`). Bina writes a combining mark after its letter even in left-to-right
/// order, while the conversion reverses characters one by one, which would move «اً» to «ًا»;
/// so each letter's marks are put before it first.
enum PrintedOrder {
    static func asPrinted(_ visual: [Unicode.Scalar]) -> [Unicode.Scalar] {
        var clusters: [[Unicode.Scalar]] = []
        for s in visual {
            let category = s.properties.generalCategory
            if (category == .nonspacingMark || category == .enclosingMark) && !clusters.isEmpty {
                clusters[clusters.count - 1].append(s)
            } else {
                clusters.append([s])
            }
        }
        return Bidi.logicalFromVisual(clusters.flatMap { $0.reversed() })
    }
}

/// The reader's 1,624 symbols (`vocab.json`); class k is symbol k − 1, class 0 is the CTC blank.
struct Vocabulary: Sendable {
    let symbols: [Unicode.Scalar]
    let ids: [Unicode.Scalar: Int]

    init(contentsOf url: URL) throws {
        struct File: Decodable { let chars: [String] }
        let chars = try JSONDecoder().decode(File.self, from: Data(contentsOf: url)).chars
        symbols = chars.map { $0.unicodeScalars.first! }
        ids = Dictionary(symbols.enumerated().map { ($1, $0 + 1) }, uniquingKeysWith: { a, _ in a })
    }
}

enum CTC {
    /// log P(labels | frames) under CTC with blank 0 (the forward algorithm, in log space).
    static func logProbability(_ lp: ReaderFrames, labels: [Int]) -> Double {
        let T = lp.frames
        var ext = [0]
        for l in labels { ext += [l, 0] }
        let S = ext.count
        guard S <= 2 * T + 1, T > 0 else { return -.infinity }
        // A path may skip the blank between two different labels.
        let skip = (0..<S).map { s in s >= 3 && s % 2 == 1 && ext[s] != ext[s - 2] }
        var a = [Double](repeating: -.infinity, count: S)
        a[0] = Double(lp[0, ext[0]])
        if S > 1 { a[1] = Double(lp[0, ext[1]]) }
        var next = a
        for t in 1..<T {
            for s in 0..<S {
                var v = a[s]
                if s >= 1 { v = logAddExp(v, a[s - 1]) }
                if skip[s] { v = logAddExp(v, a[s - 2]) }
                next[s] = v + Double(lp[t, ext[s]])
            }
            swap(&a, &next)
        }
        return S > 1 ? logAddExp(a[S - 1], a[S - 2]) : a[S - 1]
    }

    private static func logAddExp(_ x: Double, _ y: Double) -> Double {
        if x == -.infinity { return y }
        if y == -.infinity { return x }
        let m = max(x, y)
        return m + log(exp(x - m) + exp(y - m))
    }
}
