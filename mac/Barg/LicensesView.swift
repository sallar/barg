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
                entry("wordfreq Persian word list",
                      "Word frequencies from [wordfreq](https://github.com/rspeer/wordfreq) by Robyn Speer, licensed [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/), built from Wikipedia, OPUS subtitles and other sources. Barg ships its Persian list for the spelling check: the 30,000 words written only in Persian letters, with their frequencies, reformatted as a plain text file.")
            }
            .padding(24)
            .frame(width: 480, alignment: .leading)
        }
        .frame(height: 360)
    }

    private func entry(_ title: String, _ body: LocalizedStringKey) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(title).font(.headline)
            Text(body).foregroundStyle(.secondary)
        }
    }
}
