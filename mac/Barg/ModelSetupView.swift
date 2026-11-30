import BargCore
import SwiftUI

/// First run: what will be downloaded, from whom, and under which licence. Nothing is
/// downloaded until the user accepts the licence.
struct ModelSetupView: View {
    let setup: ModelSetup
    @State private var accepted = false

    var body: some View {
        Form {
            Section {
            } header: {
                welcome
            }

            Section("What Will Be Downloaded") {
                LabeledContent("Model", value: ModelStore.name)
                LabeledContent("Author", value: ModelStore.author)
                LabeledContent("Size", value: ModelStore.downloadSize.formatted(.byteCount(style: .file)))
                LabeledContent("Source") {
                    Link("huggingface.co/\(ModelStore.repository)", destination: ModelStore.modelURL)
                }
                LabeledContent("License") {
                    Link(ModelStore.licenseName, destination: ModelStore.licenseURL)
                }
            }

            Section {
                Toggle("I accept the model’s license, CC BY-NC 4.0", isOn: $accepted)
                    .disabled(isDownloading)
            } footer: {
                Text("The license allows non-commercial use only: you may not sell the model, books made with it, or a service built on it. It also asks you to credit the author.")
                    .foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .bottomBar {
            HStack(spacing: 16) {
                status
                    .frame(maxWidth: .infinity, alignment: .leading)
                // Stays in place while downloading, so the bar keeps its layout.
                Button(buttonTitle) { Task { await setup.download() } }
                    .prominentButtonStyle()
                    .controlSize(.large)
                    .keyboardShortcut(.defaultAction)
                    .disabled(!accepted || isDownloading)
            }
            .scenePadding()
        }
    }

    private var welcome: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack(spacing: 16) {
                Image(nsImage: NSApp.applicationIconImage)
                    .resizable()
                    .frame(width: 72, height: 72)
                    .accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 2) {
                    Text("Welcome to Barg")
                        .font(.largeTitle.bold())
                    Text("Persian PDF books, ready to read as right-to-left EPUBs.")
                        .font(.title3)
                        .foregroundStyle(.secondary)
                }
            }
            Text("Barg reads Persian text with Bina 0.4 Microscopy, an OCR model made by Reza2kn. The model isn’t part of the app: Barg downloads it once from its author’s Hugging Face page and keeps it on this Mac. Your books are converted entirely on this Mac and never uploaded.")
                .font(.body)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
        .foregroundStyle(.primary)
        .padding(.bottom, 8)
    }

    private var isDownloading: Bool {
        if case .downloading = setup.phase { true } else { false }
    }

    private var buttonTitle: LocalizedStringKey {
        switch setup.phase {
        case .downloading: "Downloading…"
        case .failed: "Try Again"
        case .needsDownload(damaged: true): "Download Again"
        default: "Download"
        }
    }

    @ViewBuilder
    private var status: some View {
        switch setup.phase {
        case .downloading(let fraction):
            let total = ModelStore.downloadSize
            let size = ByteCountFormatStyle(style: .file, spellsOutZero: false)
            HStack(spacing: 12) {
                ProgressView(value: fraction)
                    .accessibilityLabel("Downloading the reading model")
                Text("\(Int(fraction * Double(total)).formatted(size)) of \(total.formatted(size))")
                    .foregroundStyle(.secondary)
                    .monospacedDigit()
                    .fixedSize()
            }
        case .needsDownload(damaged: true):
            Label("The model files on this Mac didn’t pass their check.", systemImage: "exclamationmark.triangle.fill")
                .symbolRenderingMode(.multicolor)
        case .failed(let message):
            Label(message, systemImage: "exclamationmark.triangle.fill")
                .symbolRenderingMode(.multicolor)
                .textSelection(.enabled)
        case .needsDownload(damaged: false), .checking, .ready:
            Label("Downloads \(ModelStore.downloadSize.formatted(.byteCount(style: .file))) once.", systemImage: "arrow.down.circle")
                .foregroundStyle(.secondary)
        }
    }
}
