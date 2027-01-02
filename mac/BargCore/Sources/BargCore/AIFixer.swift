import Foundation

/// How far a run is.
public struct AIProgress: Sendable, Equatable {
    public var pagesDone = 0
    public let pageCount: Int
    public var fixes = 0
    public var suggestions = 0
    public var usage = AIUsage()
}

/// Asks an AI service about a book's pages, a few at once, and checks every change it proposes
/// against the page image. Pages that are done stay done, whatever happens to the rest.
public struct AIFixer: Sendable {
    /// What came out of a run. `unchecked` pages have no answer: try them again with `pages:`.
    public struct Run: Sendable {
        public internal(set) var review: AIReview
        public internal(set) var unchecked: [Int] = []
        public internal(set) var usage = AIUsage()
        /// Why pages are unchecked; nil when none are, or when the user stopped the run.
        public internal(set) var problem: AIError?
        public internal(set) var wasCancelled = false
    }

    /// For one page. Limits are often per minute, so waiting for those takes more tries.
    static func attempts(for error: AIError) -> Int { error == .tooManyRequests ? 8 : 4 }
    static let failuresInARow = 5  // then it isn't the pages

    private let service: AIService
    private let models: AIModels
    /// Seconds to wait before the next attempt; tests don't wait.
    private let pause: @Sendable (Double) async -> Void

    public init(service: AIService, models: AIModels = .shared,
                pause: @escaping @Sendable (Double) async -> Void = { try? await Task.sleep(for: .seconds($0)) }) {
        (self.service, self.models, self.pause) = (service, models, pause)
    }

    private enum Event {
        case outcome(Int, AIService.Outcome)
        case checked(Int, [AIChange])
        case waited
    }

    /// `checksAtOnce` limits the image checks, which use the processor; the requests mostly wait.
    /// Each page goes into `file` as soon as it's checked.
    func run(_ review: AIReview, pages indices: [Int]? = nil, file: ReviewFile? = nil, checksAtOnce: Int, image: (Int) -> PageImage, reader: any LineScoring,
             progress: (AIProgress) -> Void) async throws -> Run {
        let pages = review.original
        let prompts = pages.map(AIText.prompt)
        var waiting = (indices ?? Array(pages.indices)).filter { !prompts[$0].isEmpty }
        var run = Run(review: review), state = AIProgress(pageCount: waiting.count)
        var found: [Int: [AIChange]] = [:], failed: [Int: AIError] = [:], attempts: [Int: Int] = [:]
        var toCheck: [(index: Int, proposals: [AIProposal])] = []
        var asking = 0, checking = 0, failures = 0
        // Halved each time the service says it's too fast, and raised again by one with every answer.
        var limit = models.requestsAtOnce
        var isPaused = false
        let margin = models.imageMargin
        file?.begin(model: service.model.name, startsOver: indices == nil)
        progress(state)

        try await withThrowingTaskGroup(of: Event.self) { [service, pause] group in
            func fail(_ index: Int, _ error: AIError) {
                failed[index] = error
                failures += 1
                if error.stopsRun || failures >= Self.failuresInARow { run.problem = run.problem ?? error }
            }
            while true {
                let stopping = Task.isCancelled || run.problem != nil
                if stopping { group.cancelAll() }
                // Pages are saved once checked, so those waiting for it count too: a crash can't lose more than `limit`.
                while !stopping, !isPaused, asking + toCheck.count + checking < limit, let index = waiting.first {
                    waiting.removeFirst()
                    asking += 1
                    group.addTask { .outcome(index, await service.ask(prompts[index])) }
                }
                // Answers already paid for are still checked when a run stops.
                while checking < checksAtOnce, let next = toCheck.first {
                    toCheck.removeFirst()
                    checking += 1
                    let page = pages[next.index], image = image(next.index)  // rendering stays on this task
                    group.addTask {
                        .checked(next.index, try AIChange.checked(next.proposals, page: page, index: next.index, image: image, reader: reader, margin: margin))
                    }
                }
                guard let event = try await group.next() else { break }
                switch event {
                case .waited: isPaused = false
                case .checked(let index, let changes):
                    checking -= 1
                    found[index] = changes
                    file?.add(changes, page: index, cost: service.model.cost(of: run.usage))
                    state.pagesDone += 1
                    state.fixes += changes.count { $0.isSupported }
                    state.suggestions += changes.count { !$0.isSupported }
                    progress(state)
                case .outcome(let index, .answered(let proposals, let usage)):
                    asking -= 1
                    failures = 0
                    limit = min(models.requestsAtOnce, limit + 1)
                    run.usage += usage
                    state.usage = run.usage
                    toCheck.append((index, proposals))
                case .outcome(let index, .failed(let error, let usage)):
                    asking -= 1
                    run.usage += usage
                    state.usage = run.usage
                    if !stopping { fail(index, error) }
                case .outcome(let index, .busy(let error, let after)):
                    asking -= 1
                    guard !stopping else { break }
                    attempts[index, default: 0] += 1
                    let attempt = attempts[index]!
                    guard attempt < Self.attempts(for: error) else { fail(index, error); break }
                    waiting.insert(index, at: 0)
                    if error == .tooManyRequests { limit = max(1, limit / 2) }
                    guard !isPaused else { break }
                    isPaused = true
                    let seconds = min(60, max(after ?? 0, pow(2, Double(attempt)) * Double.random(in: 0.75...1.25)))
                    group.addTask { await pause(seconds); return .waited }
                }
            }
        }

        file?.end(cost: service.model.cost(of: run.usage))
        for index in found.keys.sorted() { run.review.add(found[index]!) }
        run.unchecked = (indices ?? Array(pages.indices)).filter { !prompts[$0].isEmpty && found[$0] == nil }
        run.wasCancelled = Task.isCancelled && !run.unchecked.isEmpty
        if run.problem == nil && !run.wasCancelled { run.problem = failed.min { $0.key < $1.key }?.value }
        return run
    }
}

extension Converter {
    /// Corrects a converted book with an AI service, checked by the reading model that read it.
    /// Cancelling returns what was finished.
    @concurrent
    public func fix(_ review: AIReview, pages: [Int]? = nil, pdf: URL, with fixer: AIFixer, savingTo file: ReviewFile? = nil, dpi: Double = ConversionOptions().dpi,
                    progress: @escaping @Sendable (AIProgress) -> Void) async throws -> AIFixer.Run {
        let source = try PDFSource(url: pdf)
        guard source.pageCount == review.original.count else { throw PDFError.changed(pdf) }
        return try await fixer.run(review, pages: pages, file: file, checksAtOnce: Self.pagesInFlight, image: { source.render(page: $0, dpi: dpi) },
                                   reader: scorer, progress: progress)
    }
}

extension ConversionResult {
    /// The same book with other text in its pages: lays it out again and replaces the EPUB.
    @concurrent
    public func replacingText(with pages: [OCRPage], pdf: URL, author: String = "") async throws -> ConversionResult {
        let cover = try PDFSource(url: pdf).png(page: 0, dpi: ConversionOptions().coverDPI)
        let (blocks, title) = try Converter.writeBook(pages: pages, to: output, title: pdf.deletingPathExtension().lastPathComponent,
                                                      author: author, coverPNG: cover)
        return ConversionResult(output: output, title: title, pages: pages, blocks: blocks, cleanup: cleanup,
                                recognitionSeconds: recognitionSeconds, cleanupSeconds: cleanupSeconds)
    }
}
