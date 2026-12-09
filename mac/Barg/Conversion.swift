import AppKit
import BargCore
import Foundation
import Observation

/// One PDF → EPUB conversion at a time. The EPUB is saved next to the PDF.
@Observable
final class Conversion {
    enum Phase {
        case idle
        case running(Run)
        case finished(ConversionResult, pdf: URL, seconds: Double)
        case failed(pdf: URL, message: String)
    }

    struct Run {
        let pdf: URL
        let checksSpelling: Bool
        var stage: ConversionStage?
        var stageStarted = Date()  // when the current kind of stage began, for time estimates
    }

    private(set) var phase: Phase = .idle
    private var task: Task<Void, Never>?
    private var converter: (model: ReadingModel, converter: Converter)?

    var isRunning: Bool {
        if case .running = phase { true } else { false }
    }

    func convert(_ pdf: URL, models: InstalledModels, checkSpelling: Bool) {
        guard !isRunning else { return }
        phase = .running(Run(pdf: pdf, checksSpelling: checkSpelling))
        var options = ConversionOptions()
        options.checkSpelling = checkSpelling
        let output = Self.availableOutput(for: pdf)
        let (stages, continuation) = AsyncStream.makeStream(of: ConversionStage.self, bufferingPolicy: .bufferingNewest(1))

        task = Task {
            // Keep converting when the window is hidden (no App Nap) and keep the Mac awake.
            let activity = ProcessInfo.processInfo.beginActivity(options: [.userInitiated, .idleSystemSleepDisabled],
                                                                 reason: "Converting a PDF to EPUB")
            defer { ProcessInfo.processInfo.endActivity(activity) }
            let updates = Task {
                for await stage in stages {
                    guard case .running(var run) = phase, run.pdf == pdf else { return }
                    if !run.stage.isSameKind(as: stage) { run.stageStarted = Date() }
                    run.stage = stage
                    phase = .running(run)
                }
            }
            let start = Date()
            do {
                let converter = try await converter(for: models)
                let result = try await converter.convert(pdf: pdf, to: output, options: options) { continuation.yield($0) }
                continuation.finish()
                await updates.value
                phase = .finished(result, pdf: pdf, seconds: Date().timeIntervalSince(start))
                NSApp.requestUserAttention(.informationalRequest)
            } catch {
                continuation.finish()
                await updates.value
                phase = error is CancellationError ? .idle : .failed(pdf: pdf, message: error.localizedDescription)
            }
        }
    }

    func cancel() {
        task?.cancel()
    }

    func reset() {
        guard !isRunning else { return }
        phase = .idle
    }

    /// Loading the Core ML models takes a moment, so it happens once and off the main actor.
    private func converter(for models: InstalledModels) async throws -> Converter {
        if let converter, converter.model == models.model { return converter.converter }
        let loaded = try await Task.detached(priority: .userInitiated) { try Converter(models: models) }.value
        converter = (models.model, loaded)
        return loaded
    }

    /// `book.epub` beside `book.pdf`, or `book 2.epub` and so on if that name is taken.
    private static func availableOutput(for pdf: URL) -> URL {
        let folder = pdf.deletingLastPathComponent(), name = pdf.deletingPathExtension().lastPathComponent
        var candidate = folder.appending(path: "\(name).epub")
        var n = 2
        while FileManager.default.fileExists(atPath: candidate.path) {
            candidate = folder.appending(path: "\(name) \(n).epub")
            n += 1
        }
        return candidate
    }
}

private extension ConversionStage? {
    func isSameKind(as other: ConversionStage) -> Bool {
        switch (self, other) {
        case (.recognizing, .recognizing), (.readingLatin, .readingLatin), (.checkingSpelling, .checkingSpelling),
             (.writingBook, .writingBook): true
        default: false
        }
    }
}
