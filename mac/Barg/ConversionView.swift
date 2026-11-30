import AppKit
import BargCore
import SwiftUI

struct ConversionView: View {
    let conversion: Conversion
    let choosePDF: () -> Void
    let convert: (URL) -> Void
    @State private var isTargeted = false

    var body: some View {
        content
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .dropDestination(for: URL.self) { urls, _ in
                guard !conversion.isRunning, let pdf = urls.first(where: { $0.pathExtension.lowercased() == "pdf" }) else { return false }
                convert(pdf)
                return true
            } isTargeted: { isTargeted = $0 && !conversion.isRunning }
            .overlay {
                if isTargeted {
                    RoundedRectangle(cornerRadius: 12)
                        .strokeBorder(.tint, style: StrokeStyle(lineWidth: 3, dash: [8, 6]))
                        .padding()
                }
            }
    }

    @ViewBuilder
    private var content: some View {
        switch conversion.phase {
        case .idle:
            ContentUnavailableView {
                Label("Drop a PDF Here", systemImage: "doc.text.magnifyingglass")
            } description: {
                Text("Barg reads a scanned or digital Persian book and saves a right-to-left EPUB next to it.")
            } actions: {
                Button("Choose PDF…", action: choosePDF)
            }
        case .running(let pdf, let stage):
            RunningView(pdf: pdf, stage: stage, cancel: conversion.cancel)
        case .finished(let result, let seconds):
            ResultView(result: result, seconds: seconds, convertAnother: choosePDF)
        case .failed(let pdf, let message):
            ContentUnavailableView {
                Label("Couldn’t Convert “\(pdf.lastPathComponent)”", systemImage: "exclamationmark.triangle")
            } description: {
                Text(message)
            } actions: {
                Button("Try Again") { convert(pdf) }
                Button("Choose Another PDF…", action: choosePDF)
            }
        }
    }
}

// MARK: - Running

private struct RunningView: View {
    let pdf: URL
    let stage: ConversionStage?
    let cancel: () -> Void

    var body: some View {
        VStack(spacing: 20) {
            Image(nsImage: NSWorkspace.shared.icon(forFile: pdf.path))
                .resizable()
                .frame(width: 64, height: 64)
            Text(pdf.lastPathComponent)
                .font(.headline)
            progress
                .frame(maxWidth: 360)
            Button("Cancel", role: .cancel, action: cancel)
                .keyboardShortcut(.cancelAction)
        }
        .padding()
    }

    @ViewBuilder
    private var progress: some View {
        switch stage {
        case .recognizing(let page, let count):
            ProgressView(value: Double(page), total: Double(count)) {
                Text("Reading pages")
            } currentValueLabel: {
                Text("Page \(page) of \(count)")
            }
        case .readingLatin(let line, let count):
            ProgressView(value: Double(line), total: Double(count)) {
                Text("Reading Latin text")
            } currentValueLabel: {
                Text("Line \(line) of \(count)")
            }
        case .checkingSpelling(let page, let count):
            ProgressView(value: Double(page), total: Double(count)) {
                Text("Checking spelling")
            } currentValueLabel: {
                Text("Page \(page) of \(count)")
            }
        case .writingBook:
            ProgressView { Text("Writing the EPUB…") }
        case nil:
            ProgressView { Text("Loading the reading model…") }
        }
    }
}

// MARK: - Result

private struct ResultView: View {
    let result: ConversionResult
    let seconds: Double
    let convertAnother: () -> Void

    var body: some View {
        VStack(spacing: 0) {
            VStack(spacing: 6) {
                Text(result.title)
                    .font(.title2.bold())
                    .multilineTextAlignment(.center)
                Text("Saved as \(result.output.lastPathComponent)")
                    .foregroundStyle(.secondary)
                Text(summary)
                    .font(.callout)
                    .foregroundStyle(.secondary)
                HStack {
                    Button("Open in Books", action: openInBooks)
                        .buttonStyle(.borderedProminent)
                        .keyboardShortcut(.defaultAction)
                    Button("Show in Finder") { NSWorkspace.shared.activateFileViewerSelecting([result.output]) }
                    Button("Convert Another…", action: convertAnother)
                }
                .padding(.top, 10)
            }
            .padding()

            List {
                Section("Contents") {
                    if contents.isEmpty {
                        Text("No headings were found; the book is one long chapter.")
                            .foregroundStyle(.secondary)
                    }
                    ForEach(contents) { heading in
                        Text(heading.text)
                            .padding(.leading, CGFloat(heading.level - 1) * 16)
                            .font(heading.level == 1 ? .body.bold() : .body)
                    }
                }
            }
            .environment(\.layoutDirection, .rightToLeft)
        }
    }

    private struct Heading: Identifiable {
        let id: Int
        let level: Int
        let text: String
    }

    private var contents: [Heading] {
        result.blocks.enumerated().filter { $0.element.kind == .heading }.map { Heading(id: $0.offset, level: $0.element.level, text: $0.element.text) }
    }

    private var summary: String {
        let duration = Duration.seconds(seconds).formatted(.units(allowed: [.minutes, .seconds], width: .abbreviated))
        return [
            count(result.pages.count, "page", "pages"),
            count(result.headingCount, "heading", "headings"),
            count(result.paragraphCount, "paragraph", "paragraphs"),
            count(result.noteCount, "footnote", "footnotes"),
            count(result.corrections.count, "spelling fix", "spelling fixes"),
            duration,
        ].joined(separator: " · ")
    }

    private func count(_ n: Int, _ one: String, _ many: String) -> String {
        "\(n.formatted()) \(n == 1 ? one : many)"
    }

    private func openInBooks() {
        let books = NSWorkspace.shared.urlForApplication(withBundleIdentifier: "com.apple.iBooksX")
        if let books {
            NSWorkspace.shared.open([result.output], withApplicationAt: books, configuration: NSWorkspace.OpenConfiguration())
        } else {
            NSWorkspace.shared.open(result.output)
        }
    }
}
