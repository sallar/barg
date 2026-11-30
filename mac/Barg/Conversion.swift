import AppKit
import BargCore
import Foundation
import Observation

/// One PDF → EPUB conversion at a time. The EPUB is saved next to the PDF.
@Observable
final class Conversion {
    enum Phase {
        case idle
        case running(pdf: URL, stage: ConversionStage?)
        case finished(ConversionResult, seconds: Double)
        case failed(pdf: URL, message: String)
    }

    private(set) var phase: Phase = .idle
    private var task: Task<Void, Never>?
    private var converter: Converter?

    var isRunning: Bool {
        if case .running = phase { true } else { false }
    }

    func convert(_ pdf: URL, models: InstalledModels, checkSpelling: Bool) {
        guard !isRunning else { return }
        phase = .running(pdf: pdf, stage: nil)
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
                    guard case .running(let current, _) = phase, current == pdf else { return }
                    phase = .running(pdf: pdf, stage: stage)
                }
            }
            let start = Date()
            do {
                let converter = try await converter(for: models)
                let result = try await converter.convert(pdf: pdf, to: output, options: options) { continuation.yield($0) }
                continuation.finish()
                await updates.value
                phase = .finished(result, seconds: Date().timeIntervalSince(start))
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
        if let converter { return converter }
        let loaded = try await Task.detached(priority: .userInitiated) { try Converter(models: models) }.value
        converter = loaded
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
