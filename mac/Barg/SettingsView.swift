import BargCore
import SwiftUI

struct SettingsView: View {
    let setup: ModelSetup
    @Binding var checkSpelling: Bool
    @State private var confirmingDelete = false

    var body: some View {
        Form {
            Section {
                Toggle("Check spelling", isOn: $checkSpelling)
            } footer: {
                Text("Words that aren’t in a Persian word list are compared with known words one letter away. A fix is kept only if the page image supports it almost as well, so names and old spellings stay as printed.")
                    .foregroundStyle(.secondary)
            }

            Section("Reading Model") {
                LabeledContent("Model", value: ModelStore.name)
                LabeledContent("Status", value: status)
                HStack {
                    Button("Check Files") { Task { await setup.check() } }
                    Button("Show in Finder") { NSWorkspace.shared.open(setup.folder) }
                    Spacer()
                    Button("Delete…", role: .destructive) { confirmingDelete = true }
                }
                .disabled(setup.models == nil)
            }
        }
        .formStyle(.grouped)
        .frame(width: 460)
        .fixedSize(horizontal: false, vertical: true)
        .confirmationDialog("Delete the reading model?", isPresented: $confirmingDelete) {
            Button("Delete", role: .destructive) { setup.remove() }
        } message: {
            Text("Barg will ask before downloading it again (\(ModelStore.downloadSize.formatted(.byteCount(style: .file)))).")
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
