import Foundation

/// Separable image resizing with the filters the OCR models were trained with, as OpenCV computes them.
enum Resample {
    enum Filter {
        /// Bina: pixel-area averaging when shrinking an axis, bilinear when growing it.
        case areaOrBilinear
        /// `cv2.INTER_LINEAR`: bilinear on both axes, pixel centres at +0.5, no averaging when shrinking.
        case bilinear
        /// `cv2.INTER_AREA`: area averaging when both axes shrink; otherwise OpenCV's area-mode linear
        /// weights on both axes.
        case opencvArea
    }

    private struct Tap { let index: Int; let weight: Float }

    private static func taps(source: Int, target: Int, filter: Filter, areaOnBothAxes: Bool) -> [[Tap]] {
        let scale = Double(source) / Double(target)
        return (0..<target).map { d in
            if filter == .opencvArea && !areaOnBothAxes {
                // OpenCV's linear weights in area mode, used when either axis grows.
                var sx = Int((Double(d) * scale).rounded(.down))
                var fx = Double(d + 1) - Double(sx + 1) / scale
                fx = fx <= 0 ? 0 : fx - fx.rounded(.down)
                if sx < 0 { (sx, fx) = (0, 0) }
                if sx >= source - 1 { (sx, fx) = (source - 1, 0) }
                return fx == 0 ? [Tap(index: sx, weight: 1)] : [Tap(index: sx, weight: Float(1 - fx)), Tap(index: sx + 1, weight: Float(fx))]
            }
            if (filter == .areaOrBilinear && scale >= 1) || filter == .opencvArea {
                // Area: every source pixel weighted by how much of it the target pixel covers.
                let lo = Double(d) * scale, hi = lo + scale
                var taps: [Tap] = []
                var s = Int(lo.rounded(.down))
                while Double(s) < hi - 1e-9 && s < source {
                    let overlap = min(hi, Double(s + 1)) - max(lo, Double(s))
                    if overlap > 1e-9 { taps.append(Tap(index: s, weight: Float(overlap / scale))) }
                    s += 1
                }
                return taps
            }
            let x = (Double(d) + 0.5) * scale - 0.5
            let i = Int(x.rounded(.down)), f = Float(x - Double(i))
            let a = min(max(i, 0), source - 1), b = min(max(i + 1, 0), source - 1)
            return a == b ? [Tap(index: a, weight: 1)] : [Tap(index: a, weight: 1 - f), Tap(index: b, weight: f)]
        }
    }

    /// Resizes an interleaved `channels`-channel 8-bit image, rounding back to 8 bits as OpenCV does.
    static func resize(_ pixels: [UInt8], width: Int, height: Int, channels: Int,
                       toWidth: Int, toHeight: Int, filter: Filter = .areaOrBilinear) -> [UInt8] {
        let bothShrink = width >= toWidth && height >= toHeight
        if filter == .opencvArea && !bothShrink {
            return fixedPointLinear(pixels, width: width, height: height, channels: channels, toWidth: toWidth, toHeight: toHeight)
        }
        let xs = taps(source: width, target: toWidth, filter: filter, areaOnBothAxes: bothShrink)
        let ys = taps(source: height, target: toHeight, filter: filter, areaOnBothAxes: bothShrink)
        // Horizontal pass into floats, then vertical pass.
        var rows = [Float](repeating: 0, count: toWidth * height * channels)
        pixels.withUnsafeBufferPointer { src in
            for y in 0..<height {
                let srcRow = y * width * channels, dstRow = y * toWidth * channels
                for x in 0..<toWidth {
                    for c in 0..<channels {
                        var sum: Float = 0
                        for t in xs[x] { sum += Float(src[srcRow + t.index * channels + c]) * t.weight }
                        rows[dstRow + x * channels + c] = sum
                    }
                }
            }
        }
        var out = [UInt8](repeating: 0, count: toWidth * toHeight * channels)
        let rowLength = toWidth * channels
        for y in 0..<toHeight {
            for i in 0..<rowLength {
                var sum: Float = 0
                for t in ys[y] { sum += rows[t.index * rowLength + i] * t.weight }
                out[y * rowLength + i] = UInt8(max(0, min(255, sum.rounded(.toNearestOrEven))))
            }
        }
        return out
    }

    /// OpenCV's 8-bit linear resize in area mode, bit for bit as its NEON code computes it: 11-bit
    /// weights, a horizontal pass in integers, and a vertical pass that drops the low 4 bits and keeps
    /// the high half of each product. (A float version is 0.3% lighter on average on Ketab's crops.)
    private static func fixedPointLinear(_ pixels: [UInt8], width: Int, height: Int, channels: Int,
                                         toWidth: Int, toHeight: Int) -> [UInt8] {
        func weights(_ source: Int, _ target: Int) -> [(index: Int, w0: Int, w1: Int)] {
            taps(source: source, target: target, filter: .opencvArea, areaOnBothAxes: false).map { t in
                let fx = t.count == 2 ? t[1].weight : 0
                return (t[0].index, Int(((1 - fx) * 2048).rounded(.toNearestOrEven)), Int((fx * 2048).rounded(.toNearestOrEven)))
            }
        }
        let xs = weights(width, toWidth), ys = weights(height, toHeight)
        let rowLength = toWidth * channels
        var rows = [Int](repeating: 0, count: rowLength * height)
        for y in 0..<height {
            for (x, t) in xs.enumerated() {
                let next = min(t.index + 1, width - 1)
                for c in 0..<channels {
                    rows[y * rowLength + x * channels + c] = Int(pixels[(y * width + t.index) * channels + c]) * t.w0
                        + Int(pixels[(y * width + next) * channels + c]) * t.w1
                }
            }
        }
        var out = [UInt8](repeating: 0, count: toHeight * rowLength)
        for (y, t) in ys.enumerated() {
            let r0 = t.index * rowLength, r1 = min(t.index + 1, height - 1) * rowLength
            for i in 0..<rowLength {
                let v = (((rows[r0 + i] >> 4) * t.w0) >> 16) + (((rows[r1 + i] >> 4) * t.w1) >> 16)
                out[y * rowLength + i] = UInt8(max(0, min(255, (v + 2) >> 2)))
            }
        }
        return out
    }
}
