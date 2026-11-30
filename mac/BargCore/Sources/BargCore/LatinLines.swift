import CoreGraphics
import Foundation
import Vision

/// Latin-script lines (footnotes with German or English names, a title page's original title)
/// read again with Apple's Vision OCR (port of `pdf2epub/latin.py`). The Bina reader is trained
/// for Persian and reads Latin text letter by letter with many slips («Friedrieh zāllnor»).
enum LatinLines {
    static let minimumShare = 0.6  // share of letters that must be Latin
    static let dpi = 300.0         // Vision does best with a sharper crop than the Persian reader needs

    static func isLatin(_ text: String) -> Bool {
        var latin = 0, persian = 0
        for s in text.unicodeScalars {
            if ("A"..."Z").contains(s) || ("a"..."z").contains(s) || (0xC0...0x24F).contains(s.value) { latin += 1 }
            if (0x600...0x6FF).contains(s.value) { persian += 1 }
        }
        return latin >= 3 && Double(latin) >= minimumShare * Double(latin + persian)
    }

    /// Replaces mostly-Latin lines with Vision's reading, a few pages at once. Returns how many changed.
    static func reread(pages: inout [OCRPage], pdf: PDFSource, ocrDPI: Double, pagesInFlight: Int,
                       progress: (Int, Int) -> Void) async throws -> Int {
        let todo = pages.indices.compactMap { p -> (Int, [Int])? in
            let lines = pages[p].lines.indices.filter { isLatin(pages[p].lines[$0].text) }
            return lines.isEmpty ? nil : (p, lines)
        }
        let total = todo.reduce(0) { $0 + $1.1.count }
        guard total > 0 else { return 0 }
        let scale = dpi / ocrDPI
        var changed = 0, done = 0
        let snapshot = pages
        try await withThrowingTaskGroup(of: (Int, [(Int, String)]).self) { group in
            var next = 0
            func submit() {
                let (p, lines) = todo[next]
                next += 1
                let image = pdf.render(page: p, dpi: dpi)  // rendering stays on this task
                let boxes = lines.map { snapshot[p].lines[$0].box }
                group.addTask {
                    var texts: [(Int, String)] = []
                    for (li, box) in zip(lines, boxes) {
                        try Task.checkCancellation()
                        texts.append((li, try recognize(crop(image, box: box, scale: scale))))
                    }
                    return (p, texts)
                }
            }
            while next < min(pagesInFlight, todo.count) { submit() }
            while let (p, texts) = try await group.next() {
                for (li, text) in texts where !text.isEmpty && isLatin(text) && text != pages[p].lines[li].text {
                    pages[p].lines[li].text = text
                    changed += 1
                }
                done += texts.count
                progress(done, total)
                if next < todo.count { try Task.checkCancellation(); submit() }
            }
        }
        return changed
    }

    /// The line at `scale` with a quarter line height of margin; outside the page is black, as
    /// Pillow's crop leaves it.
    private static func crop(_ image: PageImage, box: Box, scale: Double) -> CGImage {
        let (x0, y0, x1, y1) = (box.x0 * scale, box.y0 * scale, box.x1 * scale, box.y1 * scale)
        let pad = 0.25 * (y1 - y0)
        let left = Int(x0 - pad), top = Int(y0 - pad), width = Int(x1 + pad) - left, height = Int(y1 + pad) - top
        var rgb = [UInt8](repeating: 0, count: max(1, width * height * 3))
        for y in max(0, top)..<min(image.height, top + height) {
            for x in max(0, left)..<min(image.width, left + width) {
                let s = 3 * (y * image.width + x), d = 3 * ((y - top) * width + x - left)
                rgb[d] = image.rgb[s]; rgb[d + 1] = image.rgb[s + 1]; rgb[d + 2] = image.rgb[s + 2]
            }
        }
        return CGImage(width: width, height: height, bitsPerComponent: 8, bitsPerPixel: 24, bytesPerRow: 3 * width,
                       space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.none.rawValue),
                       provider: CGDataProvider(data: Data(rgb) as CFData)!, decode: nil, shouldInterpolate: false,
                       intent: .defaultIntent)!
    }

    /// Vision's accurate text recognition for European languages; the pieces it finds, left to right.
    private static func recognize(_ image: CGImage) throws -> String {
        let request = VNRecognizeTextRequest()
        request.recognitionLevel = .accurate
        request.recognitionLanguages = ["en-US", "de-DE", "fr-FR", "it-IT", "es-ES"]
        request.usesLanguageCorrection = true
        try VNImageRequestHandler(cgImage: image).perform([request])
        return (request.results ?? []).sorted { $0.boundingBox.minX < $1.boundingBox.minX }
            .compactMap { $0.topCandidates(1).first?.string }.joined(separator: " ")
    }
}
