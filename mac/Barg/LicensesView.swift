import AppKit
import SwiftUI

/// Credits for the app, the OCR model and the word list.
struct LicensesView: View {
    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 20) {
                entry("Barg",
                      "© 2026 Sallar Kaboli. Free and open source under the [MIT License](https://opensource.org/license/mit).")
                entry("Bina 0.4 Microscopy (Core ML)",
                      "OCR model by [Reza2kn](https://huggingface.co/Reza2kn/Bina-0.4-Microscopy-CoreML), licensed [CC BY-NC 4.0](https://creativecommons.org/licenses/by-nc/4.0/): non-commercial use only. Not included with Barg; downloaded from its author’s repository after you accept the license. The model’s metadata names [OCRia-nano-1](https://huggingface.co/llamaindex/OCRia-nano-1) as its base, whose license may also apply.")
                entry("Ketab OCR (Core ML)",
                      "Optional reading model by [iw4p](https://github.com/iw4p/ketab-ocr), licensed [Apache 2.0](https://www.apache.org/licenses/LICENSE-2.0): its v11 line reader and, as its line detector, [PaddleOCR](https://github.com/PaddlePaddle/PaddleOCR) PP-OCRv5 mobile (Apache 2.0), in the Core ML files its author publishes. Not included with Barg; downloaded from the author’s [Hugging Face repository](https://huggingface.co/iw4p/ketab-ocr) at a pinned commit after you accept the license. Barg’s right-to-left ordering and its Ketab line handling are adapted from Ketab OCR’s code (Apache 2.0, modified).")
                // The full text ships with Barg, which includes code adapted from Ketab OCR.
                licenseButton("Show the Apache 2.0 License", file: "Apache-2.0")
                entry("wordfreq Persian word list",
                      "Word frequencies from [wordfreq](https://github.com/rspeer/wordfreq) by Robyn Speer, licensed [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/), built from Wikipedia, OPUS subtitles and other sources. Barg ships its Persian list for the spelling check: the 30,000 words written only in Persian letters, with their frequencies, reformatted as a plain text file.")
                entry("Sparkle",
                      "Software updates by the [Sparkle project](https://sparkle-project.org), licensed under the MIT License.")
                licenseButton("Show the Sparkle License", file: "Sparkle-LICENSE")
            }
            .padding(24)
            .frame(width: 480, alignment: .leading)
        }
        .frame(height: 440)
    }

    private func licenseButton(_ title: LocalizedStringKey, file: String) -> some View {
        Button(title) {
            if let url = Bundle.main.url(forResource: file, withExtension: "txt") { NSWorkspace.shared.open(url) }
        }
        .glassButtonStyle()
    }

    private func entry(_ title: String, _ body: LocalizedStringKey) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(title).font(.headline)
            Text(body).foregroundStyle(.secondary)
        }
    }
}
