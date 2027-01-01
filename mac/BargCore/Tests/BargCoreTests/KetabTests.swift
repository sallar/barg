import Foundation
import Testing
@testable import BargCore

/// Expected values from the Python prototype (`mac/Scripts/make-test-vectors.py` → ketab.json).
private struct KetabVectors: Decodable {
    struct BidiCase: Decodable { let visual: String; let logical: String }
    struct TidyCase: Decodable { let text: String; let tidy: String }
    struct OrderCase: Decodable { let boxes: [[Double]]; let ordered: [[Double]] }
    struct PlaceCase: Decodable { let text: String; let line: String; let numbers: [String]; let expected: String? }

    let bidi: [BidiCase]
    let tidy: [TidyCase]
    let readingOrder: [OrderCase]
    let placeNumbers: [PlaceCase]

    static let shared: KetabVectors = try! JSONDecoder().decode(
        KetabVectors.self, from: Data(contentsOf: Bundle.module.url(forResource: "Fixtures/ketab.json", withExtension: nil)!))
}

@Suite("Ketab text steps match the Python prototype")
struct KetabTests {
    @Test("A left-to-right reading is put in logical order as Ketab's bidi does")
    func bidi() {
        for c in KetabVectors.shared.bidi { #expect(Bidi.logicalFromVisual(c.visual) == c.logical, "\(c.logical)") }
    }

    @Test("Ketab's «ة» becomes «هٔ», and a Latin-first note gets its number back in front")
    func tidy() {
        for c in KetabVectors.shared.tidy { #expect(KetabText.tidy(c.text) == c.tidy, "\(c.text)") }
    }

    @Test("A symbol that isn't text gives its probability to the class it counts as")
    func folds() {
        // Two frames of three classes; the second has neither class 2 nor the blank.
        var frames = ReaderFrames(frames: 2, classes: 3, values: [log(0.3), log(0.2), log(0.5), -.infinity, 0, -.infinity])
        frames.fold(2, into: 0)
        #expect(abs(exp(frames.values[0]) - 0.8) < 1e-6)
        #expect(abs(exp(frames.values[1]) - 0.2) < 1e-6)
        #expect(Array(frames.values[2...]) == [-.infinity, -.infinity, 0, -.infinity])
    }

    @Test("Boxes are ordered right to left by columns, then rows")
    func readingOrder() {
        for c in KetabVectors.shared.readingOrder {
            let boxes = c.boxes.map { Box($0[0], $0[1], $0[2], $0[3]) }
            #expect(ReadingOrder.order(boxes) == c.ordered.map { Box($0[0], $0[1], $0[2], $0[3]) })
        }
    }

    @Test("Note numbers read over a mark are written after the word they follow")
    func placeNumbers() {
        for c in KetabVectors.shared.placeNumbers {
            #expect(NoteMarkers.placeNumbers(c.text, line: c.line, numbers: c.numbers) == c.expected, "\(c.text)")
        }
    }
}
