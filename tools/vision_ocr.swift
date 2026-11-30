// Reads Latin-script line images with Apple's Vision framework.
// usage: vision_ocr image1.png image2.png ...  -> one JSON string per line on stdout
import AppKit
import Foundation
import Vision

for path in CommandLine.arguments.dropFirst() {
    var text = ""
    if let image = NSImage(contentsOfFile: path),
       let cg = image.cgImage(forProposedRect: nil, context: nil, hints: nil) {
        let request = VNRecognizeTextRequest()
        request.recognitionLevel = .accurate
        request.recognitionLanguages = ["en-US", "de-DE", "fr-FR", "it-IT", "es-ES"]
        request.usesLanguageCorrection = true
        try? VNImageRequestHandler(cgImage: cg).perform([request])
        let lines = (request.results ?? []).sorted { $0.boundingBox.minX < $1.boundingBox.minX }
        text = lines.compactMap { $0.topCandidates(1).first?.string }.joined(separator: " ")
    }
    let data = try! JSONSerialization.data(withJSONObject: [text], options: [])
    let json = String(data: data, encoding: .utf8)!
    print(json.dropFirst().dropLast())
}
