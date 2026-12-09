// Adapted from Ketab OCR (https://github.com/iw4p/ketab-ocr, © 2026 iw4p, Apache License 2.0; full
// text in licenses/Apache-2.0.txt), by way of pdf2epub/ketab.py. Modified: ported to Swift. See NOTICE.md.

import Foundation

/// Ketab's reading as printed (port of `ketab.tidy`).
enum KetabText {
    // Ketab often reads the printed «هٔ» (he with a small hamza: «رسالهٔ», «ترجمهٔ») as the Arabic «ة»,
    // «ةٔ» or «هة» at the end of a word. In 16 of 16 sampled cases in a test book the page printed «هٔ».
    private static let heHamza = try! NSRegularExpression(pattern: "(?:هة|ةٔ|ة)(?=$|[\\s.,،؛:!?؟»«)\\]])")
    private static let heBeforeZWNJ = try! NSRegularExpression(pattern: "(?:هة|ةٔ|ة)(?=\u{200C})")  // «ترجمة‌ای» is «ترجمه‌ای»
    // A footnote that opens with a Latin word comes out of the bidi step as «Euclid .۴ از…» for the
    // printed «۴. Euclid از…».
    private static let latinFirst = try! NSRegularExpression(
        pattern: "^\\s*([A-Za-z][^\\s]*(?:\\s+[A-Za-z][^\\s]*)*)\\s+\\.([0-9۰-۹]{1,2})\\s+")

    static func tidy(_ text: String) -> String {
        latinFirst.replacing(in: heHamza.replacing(in: heBeforeZWNJ.replacing(in: text, with: "ه"), with: "هٔ"), with: "$2. $1 ")
    }
}

extension NSRegularExpression {
    /// `re.sub`: every match replaced by `template` ($1 for a group).
    func replacing(in text: String, with template: String) -> String {
        stringByReplacingMatches(in: text, range: NSRange(text.startIndex..., in: text), withTemplate: template)
    }
}
