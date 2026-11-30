import Foundation

/// String similarity on Unicode scalars, as RapidFuzz scores it (0–100).
enum Fuzzy {
    /// 100 × 2·LCS / (|a| + |b|): the normalized indel similarity.
    static func ratio(_ a: [Unicode.Scalar], _ b: [Unicode.Scalar]) -> Double {
        let total = a.count + b.count
        guard total > 0 else { return 100 }
        return 100 * Double(2 * longestCommonSubsequence(a, b)) / Double(total)
    }

    /// The best `ratio` of the shorter string against every window of the longer one,
    /// including windows cut short at either end.
    static func partialRatio(_ a: [Unicode.Scalar], _ b: [Unicode.Scalar]) -> Double {
        let (short, long) = a.count <= b.count ? (a, b) : (b, a)
        guard !short.isEmpty else { return 0 }
        var best = 0.0
        for start in (1 - short.count)..<long.count {
            let window = Array(long[max(0, start)..<min(long.count, start + short.count)])
            best = max(best, ratio(short, window))
            if best == 100 { break }
        }
        return best
    }

    private static func longestCommonSubsequence(_ a: [Unicode.Scalar], _ b: [Unicode.Scalar]) -> Int {
        guard !a.isEmpty && !b.isEmpty else { return 0 }
        var previous = [Int](repeating: 0, count: b.count + 1), current = previous
        for x in a {
            for (j, y) in b.enumerated() {
                current[j + 1] = x == y ? previous[j] + 1 : max(previous[j + 1], current[j])
            }
            swap(&previous, &current)
        }
        return previous[b.count]
    }
}
