import Foundation

/// Separable image resizing with the two filters the OCR model was trained with:
/// pixel-area averaging when shrinking an axis, bilinear (pixel centres at +0.5) when growing it.
enum Resample {
    private struct Tap { let index: Int; let weight: Float }

    private static func taps(source: Int, target: Int) -> [[Tap]] {
        let scale = Double(source) / Double(target)
        return (0..<target).map { d in
            if scale >= 1 {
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
                       toWidth: Int, toHeight: Int) -> [UInt8] {
        let xs = taps(source: width, target: toWidth), ys = taps(source: height, target: toHeight)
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
}
