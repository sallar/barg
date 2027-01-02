import BargCore
import Sparkle
import SwiftUI

struct SettingsView: View {
    let setup: ModelSetup
    @Binding var readingModel: ReadingModel
    @Binding var checkSpelling: Bool
    /// A conversion keeps its model: switching mid-way would replace its progress with a setup screen.
    let isConverting: Bool
    let ai: AISetup
    let updater: SPUUpdater
    @State private var choosingService = false
    @State private var confirmingDelete = false
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        Form {
            Section {
                Toggle("Check spelling", isOn: $checkSpelling)
            } footer: {
                Text("Words that aren’t in a Persian word list are compared with known words one letter away. A fix is kept only if the page image supports it almost as well, so names and old spellings stay as printed.")
                    .foregroundStyle(.secondary)
            }

            Section {
                Picker("Reading model", selection: $readingModel) {
                    ForEach(ReadingModel.allCases) { Text($0.displayName).tag($0) }
                }
                .disabled(isConverting)
                LabeledContent("Status") {
                    HStack {
                        Text(status)
                        if setup.models == nil && setup.phase != .checking {
                            // The download and its license are in the main window.
                            Button("Install…") { openWindow(id: "main") }
                        }
                    }
                }
                HStack {
                    Button("Check Files") { Task { await setup.check() } }
                    Button("Show in Finder") { NSWorkspace.shared.open(setup.folder) }
                    Spacer()
                    Button("Delete…", role: .destructive) { confirmingDelete = true }
                }
                .disabled(setup.models == nil)
            } header: {
                Text("Reading Model")
            } footer: {
                Text("\(readingModel.summary) Each model has its own download and license.")
                    .foregroundStyle(.secondary)
            }

            Section {
                LabeledContent("Service") {
                    HStack {
                        Text(ai.modelName ?? "Not set up")
                        Button(ai.choice == nil ? "Set Up…" : "Change…") { choosingService = true }
                    }
                }
            } header: {
                Text("Fix with AI")
            } footer: {
                Text("After a book is converted, an AI service you choose can correct words the reading model misread. It gets the book’s text only when you start it.")
                    .foregroundStyle(.secondary)
            }

            UpdateSettings(updater: updater)
        }
        .formStyle(.grouped)
        .frame(width: 460)
        .fixedSize(horizontal: false, vertical: true)
        .sheet(isPresented: $choosingService) {
            AIServiceView(setup: ai, doneTitle: "Done", cancel: { choosingService = false }, done: { choosingService = false })
        }
        .confirmationDialog("Delete the reading model?", isPresented: $confirmingDelete) {
            Button("Delete", role: .destructive) { setup.remove() }
        } message: {
            Text("Barg will ask before installing it again (\(setup.descriptor.downloadSize.formatted(.byteCount(style: .file)))).")
        }
    }

    private var status: String {
        switch setup.phase {
        case .checking: "Checking…"
        case .ready: "Installed and verified"
        case .downloading: "Downloading…"
        case .needsDownload(let damaged): damaged ? "Damaged" : "Not installed"
        case .failed: "Error"
        }
    }
}
