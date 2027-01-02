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
        /// The model that checked the book last.
        var model: String
        /// The service to ask for the rest; nil for a review from before Barg was opened.
        var service: AIService?
        var cost: Double?  // nil when the model's prices aren't known
        var unchecked: [Int] = []
        var problem: AIError?
    }

    /// A PDF that was opened again though Barg still has its review: nobody should pay twice by accident.
    struct Reopened {
        let pdf: URL
        let review: SavedReview.Summary
        let models: InstalledModels
        let checkSpelling: Bool
    }

    private(set) var phase: Phase = .idle
    private(set) var fixRun: FixRun?
    private(set) var fixes: Fixes?
    var isReviewingFixes = false
    /// Why "Fix with AI" couldn't start, or its book couldn't be saved.
    var fixFailure: String?
    private(set) var reviews: [SavedReview.Summary] = []
    var reopened: Reopened?
    private let store: ReviewStore
    private let installed: (ReadingModel) -> InstalledModels?
    private var reader: ReadingModel?  // of the finished book
    private var file: ReviewFile?      // the finished book's review, once it has one
    private var isOpening = false
    private var task: Task<Void, Never>?
    private var saving: Task<Void, Never>?
    private var loading: Task<Void, Never>?
    private var converter: (model: ReadingModel, converter: Converter)?

    init(store: ReviewStore, installed: @escaping (ReadingModel) -> InstalledModels?) {
        (self.store, self.installed) = (store, installed)
        loadReviews()
    }

    var isRunning: Bool {
        if case .running = phase { true } else { fixRun != nil }
    }

    /// The finished book as "Fix with AI" needs it: its text as it was read, or only the pages that weren't
    /// checked. Nil when the reading model that read it isn't on this Mac any more.
    func fixableBook(onlyUnchecked: Bool) -> FixableBook? {
        guard case .finished(let result, _, _) = phase, let reader, installed(reader) != nil else { return nil }
        var pages = fixes?.review.original ?? result.pages
        if onlyUnchecked { pages = (fixes?.unchecked ?? []).map { pages[$0] } }
        return FixableBook(title: result.title, pages: pages, reader: reader, pageCount: AIModels.pagesToSend(pages))
    }

    /// Converts a PDF, unless Barg still has a review of it: then the user chooses.
    func open(_ pdf: URL, models: InstalledModels, checkSpelling: Bool) {
        guard !isRunning, !isOpening else { return }
        isOpening = true
        Task {
            await loading?.value
            let review = await store.find(pdf, in: reviews)
            isOpening = false
            if let review {
                reopened = Reopened(pdf: pdf, review: review, models: models, checkSpelling: checkSpelling)
            } else {
                convert(pdf, models: models, checkSpelling: checkSpelling)
            }
        }
    }

    func convert(_ pdf: URL, models: InstalledModels, checkSpelling: Bool) {
        guard !isRunning else { return }
        phase = .running(Run(pdf: pdf, checksSpelling: checkSpelling))
        (fixes, isReviewingFixes, file, reader) = (nil, false, nil, models.model)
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
        guard case .finished(let result, let pdf, let seconds) = phase, !isRunning, !isOpening, let reader, let models = installed(reader) else { return }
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
                let converter = try await converter(for: models)
                if file == nil { file = try await store.start(result, pdf: pdf, reader: reader, seconds: seconds) }
                let run = try await converter.fix(review, pages: earlier?.unchecked, pdf: pdf, with: AIFixer(service: service), savingTo: file) { continuation.yield($0) }
                continuation.finish()
                await updates.value
                fixRun = nil
                // Nothing was checked: whatever was there before stays.
                if run.unchecked.count == (earlier?.unchecked.count ?? AIModels.pagesToSend(review.original)), !run.unchecked.isEmpty {
                    fixFailure = run.problem?.localizedDescription
                    return
                }
                let cost = service.model.cost(of: run.usage)
                fixes = Fixes(review: run.review, model: service.model.name, service: service, cost: earlier == nil ? cost : cost.flatMap { new in earlier?.cost.map { $0 + new } },
                              unchecked: run.unchecked, problem: run.problem)
                isReviewingFixes = true
                save()
                loadReviews()
                NSApp.requestUserAttention(.informationalRequest)
            } catch {
                continuation.finish()
                // The pages that were checked before it failed are saved.
                if let file { try? await show(file.id, pdf: pdf) }
                fixRun = nil
                fixFailure = error.localizedDescription
                loadReviews()
            }
        }
    }

    // MARK: - Saved reviews

    private func loadReviews() {
        loading = Task { reviews = await store.list() }
    }

    /// Goes on with a saved review. `pdf` is where its PDF is now, if the user opened that.
    func resume(_ review: SavedReview.Summary, pdf: URL? = nil) {
        guard !isRunning, !isOpening else { return }
        isOpening = true
        Task {
            defer { isOpening = false }
            await saving?.value
            do {
                try await show(review.id, pdf: pdf)
            } catch {
                fixFailure = error.localizedDescription
            }
        }
    }

    private func show(_ id: SavedReview.ID, pdf: URL?) async throws {
        let open = try await store.open(id, pdf: pdf, newEPUB: Self.availableOutput)
        let saved = open.saved
        phase = .finished(open.result, pdf: open.pdf, seconds: saved.book.seconds)
        fixes = Fixes(review: saved.review, model: saved.model, service: nil, cost: saved.cost, unchecked: saved.unchecked)
        (reader, file, isReviewingFixes) = (saved.reader, open.file, true)
        if !open.isInBook { save() }
    }

    func remove(_ review: SavedReview.Summary) {
        do {
            try store.remove(review.id)
            reviews.removeAll { $0.id == review.id }
        } catch {
            fixFailure = error.localizedDescription
        }
    }

    // MARK: - Decisions

    func setApplied(_ isApplied: Bool, _ change: AIChange) {
        fixes?.review.setApplied(isApplied, change.id)
        decided()
    }

    func undoAllFixes() {
        fixes?.review.undoAll()
        decided()
    }

    func putBackFixes() {
        fixes?.review.applySupported()
        decided()
    }

    private func decided() {
        if let fixes { file?.decide(fixes.review) }
        save()
    }

    /// Writes the reviewed text into the book. Clicks made while one save runs share the next.
    private func save() {
        if let failure = file?.takeFailure() {
            fixFailure = "Barg can’t save this review, so it’ll be lost when you close Barg. \(failure.localizedDescription)"
        }
        guard saving == nil else { return }
        saving = Task {
            defer { saving = nil }
            var saved: [Bool]?
            while let review = fixes?.review, saved != review.changes.map(\.isApplied), case .finished(let result, let pdf, let seconds) = phase {
                do {
                    let fixed = try await result.replacingText(with: review.pages, pdf: pdf)
                    guard case .finished(let current, _, _) = phase, current.output == fixed.output else { return }  // another book by now
                    phase = .finished(fixed, pdf: pdf, seconds: seconds)
                    if fixes?.review.changes.map(\.isApplied) == review.changes.map(\.isApplied) { file?.savedBook() }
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
    nonisolated private static func availableOutput(for pdf: URL) -> URL {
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
