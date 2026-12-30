import Sparkle
import SwiftUI

/// Barg → Check for Updates…, unavailable while a check is already under way.
struct CheckForUpdatesMenuItem: View {
    let updater: SPUUpdater
    @State private var canCheck = false

    var body: some View {
        Button("Check for Updates…", action: updater.checkForUpdates)
            .disabled(!canCheck)
            .onReceive(updater.publisher(for: \.canCheckForUpdates)) { canCheck = $0 }
    }
}

/// Sparkle keeps both choices itself, and its own windows can change them too, so they are read from it.
struct UpdateSettings: View {
    let updater: SPUUpdater
    @State private var checks = false
    @State private var downloads = false

    var body: some View {
        Section {
            Toggle("Check for updates automatically",
                   isOn: Binding { checks } set: { updater.automaticallyChecksForUpdates = $0 })
            Toggle("Download and install updates automatically",
                   isOn: Binding { downloads } set: { updater.automaticallyDownloadsUpdates = $0 })
                .disabled(!checks)
        }
        .onReceive(updater.publisher(for: \.automaticallyChecksForUpdates)) { checks = $0 }
        .onReceive(updater.publisher(for: \.automaticallyDownloadsUpdates)) { downloads = $0 }
    }
}
