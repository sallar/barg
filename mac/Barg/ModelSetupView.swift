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
                VStack(alignment: .leading, spacing: 8) {
                    Text("Download the Reading Model")
                        .font(.title2.bold())
                    Text("Barg reads Persian text with Bina 0.4 Microscopy, an OCR model made by Reza2kn. The model isn’t part of the app: Barg downloads it once from its author’s Hugging Face page and keeps it on this Mac. Books are converted entirely on this Mac.")
                        .foregroundStyle(.secondary)
                }
                .padding(.vertical, 4)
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
        .safeAreaInset(edge: .bottom) {
            HStack(spacing: 16) {
                status
                Spacer(minLength: 0)
                if !isDownloading {
                    Button("Download") { Task { await setup.download() } }
                        .buttonStyle(.borderedProminent)
                        .keyboardShortcut(.defaultAction)
                        .disabled(!accepted)
                }
            }
            .padding()
            .background(.bar)
        }
    }

    private var isDownloading: Bool {
        if case .downloading = setup.phase { true } else { false }
    }

    @ViewBuilder
    private var status: some View {
        switch setup.phase {
        case .downloading(let fraction):
            let total = ModelStore.downloadSize
            ProgressView(value: fraction) {
                Text("Downloading \(Int(fraction * Double(total)).formatted(.byteCount(style: .file))) of \(total.formatted(.byteCount(style: .file)))…")
            }
        case .needsDownload(damaged: true):
            Label("The model files on this Mac didn’t pass their check. Download them again.", systemImage: "exclamationmark.triangle")
        case .failed(let message):
            Label(message, systemImage: "exclamationmark.triangle")
        case .needsDownload(damaged: false), .checking, .ready:
            EmptyView()
        }
    }
}
