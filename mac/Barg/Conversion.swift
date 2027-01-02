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

    /// "Fix with AI" at work on the finished book.
    struct FixRun {
        let service: AIService
        var progress: AIProgress?
        let started = Date()
        var isStopping = false
    }

    /// What "Fix with AI" did to the finished book, and what the user decided about it.
    struct Fixes {
        var review: AIReview
        var service: AIService
        var cost: Double?  // nil when the model's prices aren't known
        var unchecked: [Int] = []
        var problem: AIError?
    }

    private(set) var phase: Phase = .idle
    private(set) var fixRun: FixRun?
    private(set) var fixes: Fixes?
    var isReviewingFixes = false
    /// Why "Fix with AI" couldn't start, or its book couldn't be saved.
    var fixFailure: String?
    private var task: Task<Void, Never>?
    private var saving: Task<Void, Never>?
    private var converter: (model: ReadingModel, converter: Converter)?

    var isRunning: Bool {
        if case .running = phase { true } else { fixRun != nil }
    }

    /// The finished book as "Fix with AI" needs it: its text as it was read.
    var fixableBook: FixableBook? {
        guard case .finished(let result, _, _) = phase, let converter else { return nil }
        let pages = fixes?.review.original ?? result.pages
        return FixableBook(title: result.title, pages: pages, reader: converter.model, pageCount: AIModels.pagesToSend(pages))
    }

    func convert(_ pdf: URL, models: InstalledModels, checkSpelling: Bool) {
        guard !isRunning else { return }
        phase = .running(Run(pdf: pdf, checksSpelling: checkSpelling))
        (fixes, isReviewingFixes) = (nil, false)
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
        fixRun?.isStopping = true
    }

    // MARK: - Fix with AI

    /// Sends the book's text to `service`: all of it as it was read, or only the pages an earlier run missed.
    func fix(with service: AIService, onlyUnchecked: Bool = false) {
        guard case .finished(let result, let pdf, _) = phase, !isRunning, let converter else { return }
        let earlier = onlyUnchecked ? fixes : nil
        let review = earlier?.review ?? AIReview(original: fixes?.review.original ?? result.pages)
        fixRun = FixRun(service: service)
        let (steps, continuation) = AsyncStream.makeStream(of: AIProgress.self, bufferingPolicy: .bufferingNewest(1))

        task = Task {
            let activity = ProcessInfo.processInfo.beginActivity(options: [.userInitiated, .idleSystemSleepDisabled],
                                                                 reason: "Correcting a book with AI")
            defer { ProcessInfo.processInfo.endActivity(activity) }
            let updates = Task { for await step in steps { fixRun?.progress = step } }
            do {
                let run = try await converter.converter.fix(review, pages: earlier?.unchecked, pdf: pdf, with: AIFixer(service: service)) { continuation.yield($0) }
                continuation.finish()
                await updates.value
                fixRun = nil
                // Nothing was checked: whatever was there before stays.
                if run.unchecked.count == (earlier?.unchecked.count ?? AIModels.pagesToSend(review.original)), !run.unchecked.isEmpty {
                    fixFailure = run.problem?.localizedDescription
                    return
                }
                let cost = service.model.cost(of: run.usage)
                fixes = Fixes(review: run.review, service: service, cost: earlier == nil ? cost : cost.flatMap { new in earlier?.cost.map { $0 + new } },
                              unchecked: run.unchecked, problem: run.problem)
                isReviewingFixes = true
                save()
                NSApp.requestUserAttention(.informationalRequest)
            } catch {
                continuation.finish()
                fixRun = nil
                fixFailure = error.localizedDescription
            }
        }
    }

    func setApplied(_ isApplied: Bool, _ change: AIChange) {
        fixes?.review.setApplied(isApplied, change.id)
        save()
    }

    func undoAllFixes() {
        fixes?.review.undoAll()
        save()
    }

    func putBackFixes() {
        fixes?.review.applySupported()
        save()
    }

    /// Writes the reviewed text into the book. Clicks made while one save runs share the next.
    private func save() {
        guard saving == nil else { return }
        saving = Task {
            defer { saving = nil }
            var saved: [Bool]?
            while let review = fixes?.review, saved != review.changes.map(\.isApplied), case .finished(let result, let pdf, let seconds) = phase {
                do {
                    let fixed = try await result.replacingText(with: review.pages, pdf: pdf)
                    guard case .finished(let current, _, _) = phase, current.output == fixed.output else { return }  // another book by now
                    phase = .finished(fixed, pdf: pdf, seconds: seconds)
                } catch {
                    fixFailure = error.localizedDescription
                }
                saved = review.changes.map(\.isApplied)
            }
        }
    }

    /// The finished book once the latest decisions about its changes are in it.
    func savedResult() async -> ConversionResult? {
        await saving?.value
        if case .finished(let result, _, _) = phase { return result }
        return nil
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
