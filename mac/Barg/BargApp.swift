import AppKit
import BargCore
import SwiftUI

@main
struct BargApp: App {
    // The composition root: every long-lived object is made here and passed down.
    @State private var bina = ModelSetup(store: ModelStore(model: .bina))
    @State private var ketab = ModelSetup(store: ModelStore(model: .ketab))
    @State private var conversion = Conversion()
    @AppStorage("checkSpelling") private var checkSpelling = true
    @AppStorage("readingModel") private var readingModel: ReadingModel = .bina

    /// The selected reading model's setup: the first-run screen and conversions follow it.
    private var setup: ModelSetup { readingModel == .ketab ? ketab : bina }
    @State private var waitingPDF: URL?  // opened before the model was checked

    var body: some Scene {
        Window("Barg", id: "main") {
            ContentView(setup: setup, conversion: conversion, choosePDF: choosePDF, convert: convert,
                        readingModel: $readingModel)
                // Both models are checked once, so choosing between them doesn't flash a checking state.
                .task {
                    async let first: Void = bina.check()
                    async let second: Void = ketab.check()
                    _ = await (first, second)
                }
                // PDFs opened from Finder (Open With) or dropped on the Dock icon.
                .onOpenURL { url in
                    if url.isFileURL && url.pathExtension.lowercased() == "pdf" { convert(url) }
                }
                .onChange(of: setup.phase) {
                    if setup.phase == .ready, let pdf = waitingPDF {
                        waitingPDF = nil
                        convert(pdf)
                    }
                }
        }
        // The content runs to the top edge; the empty title bar would only add a band of chrome.
        .windowStyle(.hiddenTitleBar)
        .windowBackgroundDragBehavior(.enabled)
        .defaultSize(width: 720, height: 600)
        .windowResizability(.contentMinSize)
        .commands {
            CommandGroup(replacing: .newItem) {
                Button("Open PDF…", action: choosePDF)
                    .keyboardShortcut("o")
                    .disabled(setup.models == nil || conversion.isRunning)
            }
            CommandGroup(after: .appInfo) {
                LicensesMenuItem()
            }
        }

        Window("Licenses", id: "licenses") {
            LicensesView()
        }
        .windowResizability(.contentSize)

        Settings {
            SettingsView(setup: setup, readingModel: $readingModel, checkSpelling: $checkSpelling,
                         isConverting: conversion.isRunning)
        }
    }

    private func choosePDF() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.pdf]
        panel.message = "Choose a Persian book to convert."
        guard panel.runModal() == .OK, let url = panel.url else { return }
        convert(url)
    }

    private func convert(_ pdf: URL) {
        guard let models = setup.models else {
            waitingPDF = pdf
            return
        }
        conversion.convert(pdf, models: models, checkSpelling: checkSpelling)
    }
}

private struct LicensesMenuItem: View {
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        Button("Licenses") { openWindow(id: "licenses") }
    }
}
