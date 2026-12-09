// Copyright 2026 iw4p. Licensed under the Apache License, Version 2.0:
// http://www.apache.org/licenses/LICENSE-2.0 (full text in licenses/Apache-2.0.txt).
// From ketab-ocr (https://github.com/iw4p/ketab-ocr), src/ketab_ocr/bidi.py at commit 2153bab.
// Modified: ported to Swift (strings as Unicode scalars, ICU for character directions). See NOTICE.md.

import CICU
import Foundation

/// Reading order for mixed right-to-left / left-to-right text.
///
/// A line reader reads a line left to right, so its output is in visual order. `logicalFromVisual`
/// turns that back into the order the text is read and stored in (Unicode bidi, UAX #9).
/// `visualLabel` does the opposite and is used to check candidates.
enum Bidi {
    typealias Text = [Unicode.Scalar]

    static let mirror: [Unicode.Scalar: Unicode.Scalar] = [
        "(": ")", ")": "(", "[": "]", "]": "[", "{": "}", "}": "{", "<": ">", ">": "<",
        "«": "»", "»": "«", "‹": "›", "›": "‹",
    ]
    static let brackets: [Unicode.Scalar: Unicode.Scalar] = ["(": ")", "[": "]", "{": "}"]

    /// Visual (left-to-right) text → logical reading order.
    static func logicalFromVisual(_ visual: Text) -> Text {
        guard hasRightToLeft(visual) else { return visual }
        let candidates = [islands(visual, digitsJoin: true), reverseRuns(visual), islands(visual, digitsJoin: false)]
        for base in [1, 0] {  // right-to-left paragraph first, then left-to-right
            for candidate in candidates where visualLabel(candidate, base: base) == visual { return candidate }
        }
        return candidates[0]
    }

    /// Logical text → the left-to-right order it is displayed in (base 1 = right-to-left paragraph).
    static func visualLabel(_ text: Text, base: Int = 1) -> Text {
        let levels = levels(text, base: base)
        return visualOrder(levels).map { levels[$0] % 2 == 1 ? mirror[text[$0]] ?? text[$0] : text[$0] }
    }

    /// Python's `unicodedata.bidirectional` names, from ICU.
    static func bidiClass(_ s: Unicode.Scalar) -> String {
        switch u_charDirection(UChar32(s.value)) {
        case U_LEFT_TO_RIGHT: "L"
        case U_RIGHT_TO_LEFT: "R"
        case U_EUROPEAN_NUMBER: "EN"
        case U_EUROPEAN_NUMBER_SEPARATOR: "ES"
        case U_EUROPEAN_NUMBER_TERMINATOR: "ET"
        case U_ARABIC_NUMBER: "AN"
        case U_COMMON_NUMBER_SEPARATOR: "CS"
        case U_BLOCK_SEPARATOR: "B"
        case U_SEGMENT_SEPARATOR: "S"
        case U_WHITE_SPACE_NEUTRAL: "WS"
        case U_LEFT_TO_RIGHT_EMBEDDING: "LRE"
        case U_LEFT_TO_RIGHT_OVERRIDE: "LRO"
        case U_RIGHT_TO_LEFT_ARABIC: "AL"
        case U_RIGHT_TO_LEFT_EMBEDDING: "RLE"
        case U_RIGHT_TO_LEFT_OVERRIDE: "RLO"
        case U_POP_DIRECTIONAL_FORMAT: "PDF"
        case U_DIR_NON_SPACING_MARK: "NSM"
        case U_BOUNDARY_NEUTRAL: "BN"
        case U_FIRST_STRONG_ISOLATE: "FSI"
        case U_LEFT_TO_RIGHT_ISOLATE: "LRI"
        case U_RIGHT_TO_LEFT_ISOLATE: "RLI"
        case U_POP_DIRECTIONAL_ISOLATE: "PDI"
        default: "ON"
        }
    }

    /// Embedding level per character, following the UAX #9 rules named in the comments.
    static func levels(_ text: Text, base: Int = 1) -> [Int] {
        let n = text.count
        let types = text.map(bidiClass)
        let real = (0..<n).filter { types[$0] != "BN" }  // X9: boundary neutrals (e.g. ZWNJ) are skipped
        var t = real.map { types[$0] }
        let sos = base % 2 == 1 ? "R" : "L"
        let embedding = sos

        for k in t.indices where t[k] == "NSM" { t[k] = k > 0 ? t[k - 1] : sos }  // W1
        var last = sos
        for k in t.indices {  // W2
            if ["R", "L", "AL"].contains(t[k]) { last = t[k] } else if t[k] == "EN" && last == "AL" { t[k] = "AN" }
        }
        t = t.map { $0 == "AL" ? "R" : $0 }  // W3
        if t.count > 2 {
            for k in 1..<(t.count - 1) {  // W4
                if t[k] == "ES" && t[k - 1] == "EN" && t[k + 1] == "EN" {
                    t[k] = "EN"
                } else if t[k] == "CS" && t[k - 1] == t[k + 1] && (t[k - 1] == "EN" || t[k - 1] == "AN") {
                    t[k] = t[k - 1]
                }
            }
        }
        for (start, end) in runs(t, { $0 == "ET" }) {  // W5
            if (start > 0 && t[start - 1] == "EN") || (end < t.count && t[end] == "EN") {
                for k in start..<end { t[k] = "EN" }
            }
        }
        t = t.map { ["ES", "ET", "CS"].contains($0) ? "ON" : $0 }  // W6
        last = sos
        for k in t.indices {  // W7
            if t[k] == "R" || t[k] == "L" { last = t[k] } else if t[k] == "EN" && last == "L" { t[k] = "L" }
        }

        // N0: a bracket pair takes the direction of the text inside it
        let chars = real.map { text[$0] }
        for (open, close) in bracketPairs(chars, t).sorted(by: { $0 < $1 }) {
            let inside = Set(t[(open + 1)..<close].compactMap(strong))
            guard !inside.isEmpty else { continue }
            let direction: String
            if inside.contains(embedding) {
                direction = embedding
            } else {
                direction = stride(from: open - 1, through: 0, by: -1).lazy.compactMap { strong(t[$0]) }.first ?? sos
            }
            t[open] = direction
            t[close] = direction
        }

        let neutral: Set<String> = ["B", "S", "WS", "ON"]  // N1, N2
        for (start, end) in runs(t, { neutral.contains($0) }) {
            let before = start > 0 ? asStrong(t[start - 1]) : sos
            let after = end < t.count ? asStrong(t[end]) : sos
            for k in start..<end { t[k] = before == after ? before : embedding }
        }

        let resolved = t.map { x in  // I1, I2
            base % 2 == 0
                ? base + (x == "R" ? 1 : x == "AN" || x == "EN" ? 2 : 0)
                : base + (["L", "EN", "AN"].contains(x) ? 1 : 0)
        }
        var levels = [Int](repeating: base, count: n)
        for (i, level) in zip(real, resolved) { levels[i] = level }
        for i in 0..<n where types[i] == "BN" {  // boundary neutrals take their neighbour's level
            levels[i] = i > 0 ? levels[i - 1] : (i + 1 < n ? levels[i + 1] : base)
        }
        var i = n - 1
        while i >= 0 && (types[i] == "WS" || types[i] == "BN") {  // L1: trailing white space goes to the base level
            levels[i] = base
            i -= 1
        }
        return levels
    }

    /// L2: character indices in left-to-right display order.
    static func visualOrder(_ levels: [Int]) -> [Int] {
        var order = Array(levels.indices)
        guard let lowestOdd = levels.filter({ $0 % 2 == 1 }).min() else { return order }
        for level in stride(from: levels.max()!, through: lowestOdd, by: -1) {
            for (start, end) in runs(order, { levels[$0] >= level }) { order[start..<end].reverse() }
        }
        return order
    }

    private static func strong(_ x: String) -> String? {
        ["R", "EN", "AN"].contains(x) ? "R" : x == "L" ? "L" : nil
    }

    /// N1: numbers count as right-to-left.
    private static func asStrong(_ x: String) -> String {
        ["R", "EN", "AN"].contains(x) ? "R" : x
    }

    /// (start, end) of each maximal stretch of items passing `test`.
    private static func runs<T>(_ items: [T], _ test: (T) -> Bool) -> [(Int, Int)] {
        var out: [(Int, Int)] = []
        var start: Int?
        for (k, item) in items.enumerated() {
            if test(item) {
                start = start ?? k
            } else if let s = start {
                out.append((s, k))
                start = nil
            }
        }
        if let s = start { out.append((s, items.count)) }
        return out
    }

    private static func bracketPairs(_ chars: Text, _ types: [String]) -> [(Int, Int)] {
        var stack: [(close: Unicode.Scalar, at: Int)] = []
        var pairs: [(Int, Int)] = []
        for (k, ch) in chars.enumerated() where types[k] == "ON" {
            if let close = brackets[ch] {
                if stack.count < 63 { stack.append((close, k)) }
            } else if brackets.values.contains(ch) {
                for depth in stride(from: stack.count - 1, through: 0, by: -1) where stack[depth].close == ch {
                    pairs.append((stack[depth].at, k))
                    stack.removeSubrange(depth...)
                    break
                }
            }
        }
        return pairs
    }

    static func hasRightToLeft(_ s: Text) -> Bool {
        s.contains { let b = bidiClass($0); return b == "R" || b == "AL" }
    }

    /// Candidate: reverse the whole line, then restore the order of its left-to-right runs.
    private static func reverseRuns(_ visual: Text) -> Text {
        let reversed = visual.reversed().map { mirror[$0] ?? $0 }
        let levels = levels(reversed, base: 1)
        var out: Text = []
        var i = 0
        while i < reversed.count {
            if levels[i] % 2 == 0 {
                var j = i
                while j < reversed.count && levels[j] % 2 == 0 { j += 1 }
                out += reversed[i..<j].reversed().map { mirror[$0] ?? $0 }
                i = j
            } else {
                out.append(reversed[i])
                i += 1
            }
        }
        return out
    }

    /// Candidate: reverse the line but keep each left-to-right stretch (Latin words, numbers and the
    /// punctuation between them) together and in its own order.
    private static func islands(_ visual: Text, digitsJoin: Bool) -> Text {
        enum Kind { case ltr, rtl, digit, neutral }
        let kinds = visual.map { c -> Kind in
            let b = bidiClass(c)
            if b == "L" || (digitsJoin && (b == "EN" || b == "AN")) { return .ltr }
            if b == "R" || b == "AL" { return .rtl }
            return b == "EN" || b == "AN" ? .digit : .neutral
        }
        func isLeftToRight(_ k: Kind) -> Bool { k == .ltr || k == .digit }
        var tokens: [Text] = []
        var i = 0
        while i < visual.count {
            if isLeftToRight(kinds[i]) {
                let k = kinds[i]
                var j = i, last = i
                while j < visual.count && kinds[j] != .rtl && !(isLeftToRight(kinds[j]) && kinds[j] != k) {
                    if kinds[j] == k { last = j }
                    j += 1
                }
                // a stretch that opens a bracket also takes its closing bracket
                while last + 1 < visual.count && ")]}".unicodeScalars.contains(visual[last + 1])
                    && openBrackets(visual[i...last]) > 0 {
                    last += 1
                }
                tokens.append(Array(visual[i...last]))
                i = last + 1
            } else {
                tokens.append([mirror[visual[i]] ?? visual[i]])
                i += 1
            }
        }
        return tokens.reversed().flatMap { $0 }
    }

    private static func openBrackets(_ s: ArraySlice<Unicode.Scalar>) -> Int {
        [("(", ")"), ("[", "]"), ("{", "}")].reduce(0) { sum, pair in
            sum + s.filter { $0 == pair.0 }.count - s.filter { $0 == pair.1 }.count
        }
    }
}

extension Bidi {
    static func logicalFromVisual(_ visual: String) -> String { String(scalars: logicalFromVisual(Array(visual.unicodeScalars))) }
    static func visualLabel(_ text: String, base: Int = 1) -> String { String(scalars: visualLabel(Array(text.unicodeScalars), base: base)) }
}
