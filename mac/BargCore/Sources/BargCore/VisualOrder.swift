import CICU
import Foundation

/// The line reader emits characters left to right, as it sees them. On a right-to-left line that
/// is visual order; this turns it into logical (stored) order, and back, since the mapping is its
/// own inverse. Rules from the model card ("put the right-to-left text in logical order"):
/// the units of the line reverse, where a unit is a run of left-to-right text (Latin letters,
/// digits, and the neutrals between them) kept whole, or one other character with its combining
/// marks. Brackets and guillemets outside left-to-right runs swap for their mirror image.
enum VisualOrder {
    private static let mirrors: [Unicode.Scalar: Unicode.Scalar] = {
        let pairs = Array("()[]{}<>«»‹›".unicodeScalars)
        var map: [Unicode.Scalar: Unicode.Scalar] = [:]
        for i in stride(from: 0, to: pairs.count, by: 2) { map[pairs[i]] = pairs[i + 1]; map[pairs[i + 1]] = pairs[i] }
        return map
    }()

    private enum Direction { case rightToLeft, leftToRight, neutral }

    private static func direction(_ s: Unicode.Scalar) -> Direction {
        switch u_charDirection(UChar32(s.value)) {
        case U_RIGHT_TO_LEFT, U_RIGHT_TO_LEFT_ARABIC: .rightToLeft
        case U_LEFT_TO_RIGHT, U_EUROPEAN_NUMBER, U_ARABIC_NUMBER: .leftToRight
        default: .neutral
        }
    }

    private static func isMark(_ s: Unicode.Scalar) -> Bool {
        let category = s.properties.generalCategory
        return category == .nonspacingMark || category == .enclosingMark
    }

    /// Visual ⇄ logical order for a line whose paragraph direction is right to left.
    static func flip(_ scalars: [Unicode.Scalar]) -> [Unicode.Scalar] {
        guard scalars.contains(where: { direction($0) == .rightToLeft }) else { return scalars }
        var clusters: [[Unicode.Scalar]] = []
        for s in scalars {
            if !clusters.isEmpty && isMark(s) { clusters[clusters.count - 1].append(s) } else { clusters.append([s]) }
        }
        let kinds = clusters.map { direction($0[0]) }

        var units: [[Unicode.Scalar]] = []
        var i = 0
        while i < clusters.count {
            guard kinds[i] == .leftToRight else {
                var cluster = clusters[i]
                cluster[0] = mirrors[cluster[0]] ?? cluster[0]
                units.append(cluster)
                i += 1
                continue
            }
            // A left-to-right run: up to its last left-to-right cluster before a right-to-left one.
            var end = i, j = i
            while j < clusters.count && kinds[j] != .rightToLeft {
                if kinds[j] == .leftToRight { end = j }
                j += 1
            }
            units.append(clusters[i...end].flatMap { $0 })
            i = end + 1
        }
        return units.reversed().flatMap { $0 }
    }

    static func flip(_ text: String) -> String {
        var out = String.UnicodeScalarView()
        out.append(contentsOf: flip(Array(text.unicodeScalars)))
        return String(out)
    }
}
