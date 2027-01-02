import CoreGraphics
import Foundation
import Synchronization
import Testing
@testable import BargCore

/// Answers from the services are recorded or made up; nothing here uses a network or a key.
/// The Windows app's tests read the same `ai.json`, so both apps treat an answer alike.
@Suite("Fix with AI")
struct AIFixTests {
    private static func fixture() throws -> [String: Any] {
        let data = try Data(contentsOf: Bundle.module.url(forResource: "Fixtures/ai", withExtension: "json")!)
        return try JSONSerialization.jsonObject(with: data) as! [String: Any]
    }

    // MARK: - Reading answers

    private struct Canned: AITransport {
        let answer: @Sendable (URLRequest) async throws -> (status: Int, body: Data, headers: [String: String])
        func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
            let (status, body, headers) = try await answer(request)
            return (body, HTTPURLResponse(url: request.url!, statusCode: status, httpVersion: nil, headerFields: headers)!)
        }
    }

    private static func service(_ provider: String, _ transport: any AITransport) -> AIService {
        provider == "custom"
            ? AIService(customModel: "my-model", address: URL(string: "http://localhost:1/v1")!, key: "made-up-key", transport: transport)
            : AIService(model: AIModels.shared.providers.first { $0.id == provider }!.models[0], key: "made-up-key", transport: transport)
    }

    @Test("Each service's answers and errors are understood, and the same as on Windows")
    func answers() async throws {
        let cases = try Self.fixture()["answers"] as! [[String: Any]]
        #expect(cases.count > 40)
        for entry in cases {
            let name = "\(entry["provider"]!): \(entry["name"]!)"
            let body = try (entry["body"] as? String).map { Data($0.utf8) } ?? JSONSerialization.data(withJSONObject: entry["body"]!)
            let status = entry["status"] as! Int
            let headers = (entry["retryAfter"] as? String).map { ["Retry-After": $0] } ?? [:]
            let outcome = await Self.service(entry["provider"] as! String, Canned { _ in (status, body, headers) }).ask("1: x")
            switch outcome {
            case .answered(let proposals, let usage):
                #expect(entry["outcome"] as! String == "answered", "\(name)")
                #expect(proposals == Array(repeating: AIProposal(line: 2, old: "کناب", new: "کتاب"), count: entry["changes"] as? Int ?? -1), "\(name)")
                #expect(usage == AIUsage(inputTokens: 700, outputTokens: 1200), "\(name)")
            case .failed(let error, let usage):
                #expect(entry["outcome"] as! String == Self.describe(error), "\(name)")
                // A page that was cut off is paid for too.
                if error == .answerTooLong { #expect(usage == AIUsage(inputTokens: 700, outputTokens: 1200), "\(name)") }
            case .busy(let error, let after):
                #expect(entry["outcome"] as! String == "busy \(Self.describe(error))", "\(name)")
                #expect(after == (entry["retryAfter"] as? String).flatMap(Double.init), "\(name)")
            }
        }
    }

    private static func describe(_ error: AIError) -> String {
        if case .rejected(let message) = error { "rejected \(message)" } else { "\(error)" }
    }

    @Test("Only the text and the tested settings are sent, to the provider's own address")
    func requests() throws {
        let hosts = ["openai": "api.openai.com", "anthropic": "api.anthropic.com", "gemini": "generativelanguage.googleapis.com"]
        for provider in AIModels.shared.providers {
            let request = Self.service(provider.id, Canned { _ in fatalError() }).request("1: سلام")
            #expect(request.url?.host() == hosts[provider.id] && request.url?.scheme == "https")
            let body = try JSONSerialization.jsonObject(with: request.httpBody!) as! [String: Any]
            #expect(body["model"] as? String == provider.models[0].id)
            let text = String(decoding: request.httpBody!, as: UTF8.self)
            #expect(text.contains("1: سلام") && text.contains("\"additionalProperties\":false"))
            #expect(!text.contains("made-up-key") && !request.url!.absoluteString.contains("made-up-key"))
            #expect(request.allHTTPHeaderFields!.values.contains { $0.contains("made-up-key") })
            if provider.id != "anthropic" { #expect(body["store"] as? Bool == false) }
        }
    }

    @Test("A server that doesn't know answers in a set format is asked again without one")
    func formatFallback() async {
        let asked = Mutex(0)
        let service = Self.service("custom", Canned { request in
            asked.withLock { $0 += 1 }
            let hasFormat = String(decoding: request.httpBody!, as: UTF8.self).contains("response_format")
            return hasFormat ? (400, Data("{}".utf8), [:]) : (200, Data(#"{"choices":[{"message":{"content":"{\"changes\":[]}"},"finish_reason":"stop"}]}"#.utf8), [:])
        })
        guard case .answered = await service.ask("1: x") else { Issue.record("no answer"); return }
        #expect(asked.withLock { $0 } == 2)
    }

    @Test("Addresses are tidied, and only a nearby server can do without https")
    func addresses() async throws {
        let fixture = try Self.fixture()
        for pair in fixture["addresses"] as! [[Any]] {
            #expect(AIService.customAddress(pair[0] as! String)?.absoluteString == pair[1] as? String, "\(pair)")
        }
        for (host, isNearby) in fixture["nearby"] as! [String: Bool] { #expect(AIService.isNearby(host) == isNearby, "\(host)") }
        let service = AIService(customModel: "m", address: URL(string: "http://example.com/v1")!, key: "k", transport: Canned { _ in fatalError("sent") })
        await #expect(throws: AIError.insecureAddress) { try await service.test() }
    }

    @Test("Connection problems are told apart")
    func connection() async {
        for (code, expected) in [(URLError.notConnectedToInternet, AIError.offline), (.cannotFindHost, .unreachable), (.timedOut, .timedOut)] {
            let service = Self.service("openai", Canned { _ in throw URLError(code) })
            await #expect(throws: expected) { try await service.test() }
        }
    }

    // MARK: - Changes

    @Test("A change is placed only where its words are, once and whole")
    func places() throws {
        for entry in try Self.fixture()["places"] as! [[String: Any]] {
            let line = entry["line"] as! String
            let place = AIText.place(AIProposal(line: 1, old: entry["old"] as! String, new: entry["new"] as! String), in: line)
            let result = place.map { String(scalars: AIText.replacing($0.range, in: Array(line.unicodeScalars), with: $0.new)) }
            // Compared by scalar: Swift strings are equal when only their normalization differs.
            #expect(result.map { Array($0.unicodeScalars) } == (entry["result"] as? String).map { Array($0.unicodeScalars) }, "\(entry["name"]!)")
        }
    }

    /// Scores a line by what the test says about it; everything else is equally likely.
    private struct Reader: LineScoring {
        var scores: [String: Double] = [:]
        var delay = 0.0
        func frames(_ page: PageImage, box: Box) -> ReaderFrames { Thread.sleep(forTimeInterval: delay); return ReaderFrames(frames: 0, classes: 0, values: []) }
        func score(_ lp: ReaderFrames, text: [Unicode.Scalar]) -> Double { scores[String(scalars: text)] ?? 0 }
    }

    private static let blank = PageImage(width: 1, height: 1, rgb: [255, 255, 255])

    private static func page(_ lines: String...) -> OCRPage {
        OCRPage(width: 1000, height: 1400, lines: lines.enumerated().map { OCRLine(box: Box(100, Double($0) * 50, 900, Double($0) * 50 + 40), text: $1, confidence: 1) })
    }

    private static func check(_ proposals: [AIProposal], _ page: OCRPage, _ scores: [String: Double] = [:]) throws -> [AIChange] {
        try AIChange.checked(proposals, page: page, index: 0, image: blank, reader: Reader(scores: scores), margin: AIModels.shared.imageMargin)
    }

    @Test("The page image decides what goes into the book and what is only suggested")
    func gate() throws {
        let page = Self.page("یک کناب", "دو کناب", "سه کناب", "چهار کناب")
        let changes = try Self.check((1...4).map { AIProposal(line: $0, old: "کناب", new: "کتاب") } + [AIProposal(line: 9, old: "کناب", new: "کتاب"), AIProposal(line: 0, old: "کناب", new: "کتاب")],
                                     page, ["یک کتاب": 5, "دو کتاب": -8, "سه کتاب": -8.1, "چهار کتاب": -.infinity])
        #expect(changes.map(\.isSupported) == [true, true, false, false])
        #expect(changes.map(\.imageDelta) == [5, -8, -8.1, nil])
    }

    @Test("A line the reader can't score is never changed on its own")
    func unscorableLine() throws {
        #expect(try Self.check([AIProposal(line: 1, old: "کناب", new: "کتاب")], Self.page("یک کناب"), ["یک کناب": -.infinity]).map(\.isSupported) == [false])
    }

    @Test("Note marks aren't sent or scored, and stay in the text")
    func noteMarks() throws {
        let page = Self.page("یک کناب\u{E000} خوب")
        #expect(AIText.prompt(page) == "1: یک کناب خوب")
        var review = AIReview(original: [page])
        review.add(try Self.check([AIProposal(line: 1, old: "کناب", new: "کتاب")], page, ["یک کناب\u{E000} خوب": -.infinity, "یک کتاب خوب": 1]))
        #expect(review.pages[0].lines[0].text == "یک کتاب\u{E000} خوب")
    }

    @Test("Changes are undone and accepted one by one, and the text follows")
    func review() throws {
        let page = Self.page("یک کناب و دو مرذ")
        var review = AIReview(original: [page])
        review.add(try Self.check([AIProposal(line: 1, old: "مرذ", new: "مرد"), AIProposal(line: 1, old: "کناب", new: "کتاب خوب"),
                                   AIProposal(line: 1, old: "دو مرذ", new: "دو مردم")], page, ["یک کناب و دو مردم": -20]))
        func text() -> String { review.pages[0].lines[0].text }
        #expect(text() == "یک کتاب خوب و دو مرد" && review.applied == 2)
        review.setApplied(false, 1)
        #expect(text() == "یک کناب و دو مرد")
        review.setApplied(true, 2)  // takes the place of the other answer for the same word
        #expect(text() == "یک کناب و دو مردم" && review.changes.map(\.isApplied) == [false, false, true])
        review.undoAll()
        #expect(text() == page.lines[0].text && review.applied == 0)
        review.applySupported()
        #expect(review.changes.map(\.isApplied) == [true, true, false])
        #expect(review.context(of: review.changes[1]) == ("یک ", " و دو مرد"))
    }

    // MARK: - Runs

    private static func answer(_ changes: String = "") -> (Int, Data, [String: String]) {
        let text = #"{"changes":[\#(changes)]}"#
        let body = ["status": "completed", "output": [["type": "message", "content": [["type": "output_text", "text": text]]]],
                    "usage": ["input_tokens": 100, "output_tokens": 10]] as [String: Any]
        return (200, try! JSONSerialization.data(withJSONObject: body), [:])
    }

    private static let fix = #"{"line":1,"old":"کناب","new":"کتاب"}"#

    /// The number a test page starts with, from a request.
    private static func pageNumber(_ request: URLRequest) -> Int {
        let body = try! JSONSerialization.jsonObject(with: request.httpBody!) as! [String: Any]
        return Int((body["input"] as! String).split(separator: " ")[1])!
    }

    private static func book(_ count: Int) -> AIReview { AIReview(original: (0..<count).map { page("\($0) کناب") }) }

    private static func run(_ review: AIReview, pages: [Int]? = nil, file: ReviewFile? = nil, reader: Reader = Reader(), progress: (AIProgress) -> Void = { _ in },
                            _ answer: @escaping @Sendable (URLRequest) async throws -> (Int, Data, [String: String])) async throws -> AIFixer.Run {
        try await AIFixer(service: service("openai", Canned(answer: answer)), pause: { _ in }).run(
            review, pages: pages, file: file, checksAtOnce: 2, image: { _ in blank }, reader: reader, progress: progress)
    }

    @Test("Every page is asked about, in any order, and the changes end up in page order")
    func wholeBook() async throws {
        var review = Self.book(30)
        review = AIReview(original: review.original + [Self.page(), Self.page(" ")])  // nothing to read on these
        var last: AIProgress?
        let run = try await Self.run(review, progress: { last = $0 }) { request in
            try await Task.sleep(for: .milliseconds(Int.random(in: 0...5)))
            return Self.answer(Self.fix)
        }
        #expect(run.review.changes.map(\.page) == Array(0..<30) && run.review.applied == 30)
        #expect(run.unchecked.isEmpty && run.problem == nil && !run.wasCancelled)
        #expect(run.usage == AIUsage(inputTokens: 3000, outputTokens: 300))
        #expect(last == AIProgress(pagesDone: 30, pageCount: 30, fixes: 30, suggestions: 0, usage: run.usage))
    }

    @Test("A page that fails leaves the others fixed, and can be tried again alone")
    func failedPage() async throws {
        let run = try await Self.run(Self.book(6)) { request in
            Self.pageNumber(request) == 3 ? (200, Data("{}".utf8), [:]) : Self.answer(Self.fix)
        }
        #expect(run.unchecked == [3] && run.problem == .unreadableAnswer && run.review.applied == 5)
        let again = try await Self.run(run.review, pages: run.unchecked) { #expect(Self.pageNumber($0) == 3); return Self.answer(Self.fix) }
        #expect(again.unchecked.isEmpty && again.problem == nil && again.review.applied == 6)
    }

    @Test("However slow the image check is, no more pages are unfinished than are asked about at once")
    func slowCheck() async throws {
        let count = Mutex((asked: 0, done: 0, unfinished: 0))
        let run = try await Self.run(Self.book(40), reader: Reader(delay: 0.005), progress: { state in count.withLock { $0.done = state.pagesDone } }) { _ in
            count.withLock { $0.asked += 1; $0.unfinished = max($0.unfinished, $0.asked - $0.done) }
            return Self.answer(Self.fix)
        }
        #expect(run.review.applied == 40 && count.withLock { $0.unfinished } <= AIModels.shared.requestsAtOnce)
    }

    @Test("A wrong key stops the run at once")
    func wrongKey() async throws {
        let asked = Mutex(0)
        let run = try await Self.run(Self.book(50)) { _ in asked.withLock { $0 += 1 }; return (401, Data("{}".utf8), [:]) }
        #expect(run.problem == .wrongKey && run.unchecked.count == 50 && asked.withLock { $0 } <= AIModels.shared.requestsAtOnce)
    }

    @Test("Credit that runs out halfway keeps the pages that were paid for")
    func creditRunsOut() async throws {
        let run = try await Self.run(Self.book(40)) { request in
            Self.pageNumber(request) < 20 ? Self.answer(Self.fix) : (402, Data("{}".utf8), [:])
        }
        #expect(run.problem == .noCredit && run.review.applied > 0 && run.review.applied + run.unchecked.count == 40)
    }

    @Test("A rate limit slows the run down and loses nothing")
    func rateLimit() async throws {
        let refused = Mutex(Set<Int>())
        let run = try await Self.run(Self.book(30)) { request in
            refused.withLock { $0.insert(Self.pageNumber(request)).inserted } ? (429, Data("{}".utf8), ["Retry-After": "1"]) : Self.answer(Self.fix)
        }
        #expect(run.problem == nil && run.review.applied == 30)
    }

    @Test("A service that stays down stops the run instead of trying every page")
    func serviceDown() async throws {
        let asked = Mutex(Set<Int>())
        let run = try await Self.run(Self.book(100)) { request in
            _ = asked.withLock { $0.insert(Self.pageNumber(request)) }
            return (500, Data("{}".utf8), [:])
        }
        #expect(run.problem == .serverProblem && run.unchecked.count == 100 && asked.withLock { $0.count } < 20)
    }

    @Test("Stopping keeps the finished pages")
    func cancelling() async throws {
        let task = Task {
            try await Self.run(Self.book(40), progress: { if $0.pagesDone == 5 { withUnsafeCurrentTask { $0?.cancel() } } }) { _ in
                try await Task.sleep(for: .milliseconds(5))
                return Self.answer(Self.fix)
            }
        }
        let run = try await task.value
        #expect(run.wasCancelled && run.problem == nil && run.review.applied >= 5 && run.review.applied + run.unchecked.count == 40 && !run.unchecked.isEmpty)
    }

    // MARK: - Saved reviews

    private static func temporaryFolder() throws -> URL {
        let folder = URL.temporaryDirectory.appending(path: UUID().uuidString, directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder
    }

    private static func pdf(in folder: URL, named name: String = "کتاب.pdf") -> URL {
        let pdf = folder.appending(path: name)
        var box = CGRect(x: 0, y: 0, width: 400, height: 600)
        let context = CGContext(pdf as CFURL, mediaBox: &box, nil)!
        context.beginPDFPage(nil); context.endPDFPage(); context.closePDF()
        return pdf
    }

    /// What can be told apart about a review.
    private static func facts(_ review: AIReview) -> [String] {
        review.changes.map { "\($0.id) p\($0.page) \($0.range) \($0.new) \($0.imageDelta ?? 99) \($0.isSupported) \($0.isApplied)" }
    }

    @Test("A saved review is read the same as on Windows, without the line a crash cut off")
    func savedReviewFixture() throws {
        let saved = try #require(SavedReview(contentsOf: Bundle.module.url(forResource: "Fixtures/review", withExtension: "jsonl")!))
        #expect(saved.review.changes.map(\.page) == [0, 1, 1, 2] && saved.review.changes.map(\.new) == ["کتاب", "مرد", "کتاب", "کتاب"])
        #expect(saved.review.changes.map(\.isSupported) == [true, false, true, true] && saved.review.changes.map(\.imageDelta) == [-8, nil, 2, 0.5])
        #expect(saved.review.changes.map(\.isApplied) == [false, true, false, true])
        #expect(saved.review.pages.map { $0.lines.first?.text } == ["یک کناب خوب", "دو کناب و یک مرد", "سه کتاب", "چهار کناب", nil, "شش کناب"])
        #expect(saved.unchecked == [5] && saved.model == "Second Model" && !saved.isInBook && saved.reader == .ketab)
        #expect(abs(saved.cost! - 0.04) < 1e-9 && saved.pdf.path == "/books/b.pdf" && saved.epub.path == "/books/b.epub")
        #expect(saved.book.title == "کتاب آزمایشی" && saved.book.seconds == 61.5 && saved.corrections.count == 1)
        #expect(saved.summary.fixes == 3 && saved.summary.suggestions == 1 && saved.summary.unchecked == 1 && saved.summary.pageCount == 5)
    }

    @Test("A review that was closed goes on with the same changes, decisions and cost, and no page is paid for twice")
    func continuing() async throws {
        let folder = try Self.temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let pdf = Self.pdf(in: folder), store = ReviewStore(folder: folder.appending(path: "Reviews"))
        let epub = folder.appending(path: "book.epub")
        let book = ConversionResult(output: epub, title: "کتاب", pages: Self.book(20).original, blocks: [], cleanup: Cleanup(), recognitionSeconds: 1, cleanupSeconds: 2)
        let file = try await store.start(book, pdf: pdf, reader: .bina, seconds: 3)
        #expect(await store.list().isEmpty)  // nothing is kept before a page is checked

        let first = try await Self.run(Self.book(20), file: file) { request in
            let page = Self.pageNumber(request)
            try await Task.sleep(for: .milliseconds(Int.random(in: 0...5)))
            return page % 5 == 4 ? (200, Data("{}".utf8), [:]) : Self.answer(Self.fix)
        }
        #expect(first.unchecked == [4, 9, 14, 19])
        func cost(_ run: AIFixer.Run) -> Double? { Self.service("openai", Canned { _ in fatalError() }).model.cost(of: run.usage) }
        let firstCost = cost(first)
        var review = first.review
        review.setApplied(false, 3)
        file.decide(review)

        let summary = try #require(await store.list().first)
        #expect(summary.unchecked == 4 && summary.fixes == 16)
        var open = try await store.open(summary.id) { _ in epub }
        #expect(Self.facts(open.saved.review) == Self.facts(review) && open.saved.unchecked == first.unchecked && !open.isInBook)
        #expect(open.saved.cost == firstCost && firstCost != nil)
        #expect(open.result.pages.map { $0.lines[0].text } == review.pages.map { $0.lines[0].text } && open.result.title == "کتاب")

        let asked = Mutex(Set<Int>())
        let second = try await Self.run(open.saved.review, pages: open.saved.unchecked, file: open.file) { request in
            _ = asked.withLock { $0.insert(Self.pageNumber(request)) }
            return Self.answer(Self.fix)
        }
        #expect(asked.withLock { $0 } == [4, 9, 14, 19])
        try Data().write(to: epub)
        open.file.savedBook()
        open = try await store.open(summary.id) { _ in epub }
        #expect(Self.facts(open.saved.review) == Self.facts(second.review) && open.saved.unchecked.isEmpty && open.isInBook)
        #expect(open.saved.review.changes[3].isApplied == false && open.saved.review.applied == 19)
        #expect(abs(open.saved.cost! - firstCost! - cost(second)!) < 1e-12)

        let text = try String(contentsOf: summary.id, encoding: .utf8)
        #expect(!text.contains("made-up-key"))
        try store.remove(summary.id)
        #expect(await store.list().isEmpty)
    }

    @Test("A new run replaces the saved one only once it has checked a page")
    func runAgainSaved() async throws {
        let folder = try Self.temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let store = ReviewStore(folder: folder), book = Self.book(3)
        let result = ConversionResult(output: folder.appending(path: "b.epub"), title: "", pages: book.original, blocks: [], cleanup: Cleanup(), recognitionSeconds: 0, cleanupSeconds: 0)
        let file = try await store.start(result, pdf: Self.pdf(in: folder), reader: .bina, seconds: 3)
        var review = try await Self.run(book, file: file) { _ in Self.answer(Self.fix) }.review
        _ = try await Self.run(book, file: file) { _ in (401, Data("{}".utf8), [:]) }
        review.undoAll()
        file.decide(review)
        #expect(Self.facts(SavedReview(contentsOf: file.url)!.review) == Self.facts(review))
        let again = try await Self.run(book, file: file) { _ in Self.answer() }
        #expect(again.review.changes.isEmpty && SavedReview(contentsOf: file.url)!.review.changes.isEmpty)
    }

    @Test("A review is found by its PDF's content, and says so when the PDF is gone or another")
    func findingReviews() async throws {
        let folder = try Self.temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let pdf = Self.pdf(in: folder), store = ReviewStore(folder: folder.appending(path: "Reviews")), book = Self.book(1)
        let result = ConversionResult(output: folder.appending(path: "b.epub"), title: "", pages: book.original, blocks: [], cleanup: Cleanup(), recognitionSeconds: 0, cleanupSeconds: 0)
        _ = try await Self.run(book, file: store.start(result, pdf: pdf, reader: .bina, seconds: 3)) { _ in Self.answer() }
        let list = await store.list(), moved = folder.appending(path: "moved.pdf"), other = folder.appending(path: "other.pdf")
        try FileManager.default.moveItem(at: pdf, to: moved)
        try Data("another".utf8).write(to: other)
        #expect(await store.find(moved, in: list) == list[0])
        #expect(await store.find(other, in: list) == nil)
        await #expect(throws: ReviewStore.Failure.self) { try await store.open(list[0].id) { $0 } }
        await #expect(throws: PDFError.self) { try await store.open(list[0].id, pdf: other) { $0 } }
        let open = try await store.open(list[0].id, pdf: moved) { _ in folder.appending(path: "new.epub") }
        #expect(open.pdf == moved && open.result.output.lastPathComponent == "new.epub" && !open.isInBook)
        #expect(SavedReview(contentsOf: list[0].id)?.pdf == moved)
    }

    @Test("Files that aren't a whole review are left alone")
    func unreadableReviews() async throws {
        let folder = try Self.temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let good = try String(contentsOf: Bundle.module.url(forResource: "Fixtures/review", withExtension: "jsonl")!, encoding: .utf8)
        let files = ["empty": "", "newer": good.replacingOccurrences(of: #""version":1"#, with: #""version":2"#),
                     "no pages checked": good.split(separator: "\n").prefix(3).joined(separator: "\n"), "text cut off": String(good.prefix(400)),
                     "another reader": good.replacingOccurrences(of: #""reader":"ketab""#, with: #""reader":"x""#)]
        for (name, text) in files { try Data(text.utf8).write(to: folder.appending(path: "\(name).jsonl")) }
        #expect(await ReviewStore(folder: folder).list().isEmpty)
        #expect(try FileManager.default.contentsOfDirectory(atPath: folder.path).count == files.count)
    }

    @Test("What can't be saved is told once and saved later")
    func failedSaving() async throws {
        let folder = try Self.temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let blocked = folder.appending(path: "Reviews"), book = Self.book(2)
        try Data().write(to: blocked)  // a file where the folder should be
        let result = ConversionResult(output: folder.appending(path: "b.epub"), title: "", pages: book.original, blocks: [], cleanup: Cleanup(), recognitionSeconds: 0, cleanupSeconds: 0)
        let file = try await ReviewStore(folder: blocked).start(result, pdf: Self.pdf(in: folder), reader: .bina, seconds: 3)
        let review = try await Self.run(book, file: file) { _ in Self.answer(Self.fix) }.review
        #expect(file.takeFailure() != nil && file.takeFailure() == nil)
        try FileManager.default.removeItem(at: blocked)
        file.decide(review)
        #expect(SavedReview(contentsOf: file.url).map { Self.facts($0.review) } == Self.facts(review) && file.takeFailure() == nil)
    }

    // MARK: - The book

    @Test("The saved book, text and Markdown have the reviewed text")
    func savedBook() async throws {
        struct OCRFile: Decodable { let pages: [OCRPage] }
        let data = try Data(contentsOf: Bundle.module.url(forResource: "Fixtures/notes.ocr", withExtension: "json")!)
        let folder = try Self.temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let pdf = Self.pdf(in: folder)

        var pages = try JSONDecoder().decode(OCRFile.self, from: data).pages
        let (page, line) = (0, pages[0].lines.firstIndex { $0.text.split(separator: " ").count > 5 }!)
        let word = String(pages[page].lines[line].text.split(separator: " ")[2])
        let output = folder.appending(path: "book.epub")
        let result = ConversionResult(output: output, title: "", pages: pages, blocks: [], cleanup: Cleanup(), recognitionSeconds: 1, cleanupSeconds: 2)
        pages[page].lines[line].text = pages[page].lines[line].text.replacingOccurrences(of: word, with: "شگفتانه")

        let fixed = try await result.replacingText(with: pages, pdf: pdf)
        for format in TextFormat.allCases {
            let file = folder.appending(path: "book.\(format.rawValue)")
            try fixed.write(format, to: file)
            #expect(try String(contentsOf: file, encoding: .utf8).contains("شگفتانه"))
        }
        let unzip = Process()
        (unzip.executableURL, unzip.arguments) = (URL(filePath: "/usr/bin/unzip"), ["-p", output.path, "*.xhtml"])
        let pipe = Pipe()
        unzip.standardOutput = pipe
        try unzip.run()
        #expect(String(decoding: pipe.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self).contains("شگفتانه"))
    }

    // MARK: - Estimates

    @Test("Estimates for a typical book are ranges over both reading models")
    func typicalEstimates() {
        let models = AIModels.shared
        let rows = models.providers.flatMap(\.models).map { model -> [String] in
            guard let estimate = models.typicalEstimate(model) else { return [model.id] }
            return [model.id, estimate.costText, estimate.timeText, estimate.misreadWordsFixedText, estimate.changesRightText]
        }
        #expect(rows == [["gpt-6-luna", "$0.35–0.55", "4–6 min", "50–55%", "96–98%"],
                         ["claude-sonnet-5-6", "$3.50–5.50", "3–4 min", "60–65%", "98–99%"],
                         ["claude-haiku-5-5", "$0.55–0.95", "6–11 min", "40–45%", "96–98%"],
                         ["gemini-3.5-flash-lite"]])
        #expect(models.suggested.id == "gpt-6-luna")
    }

    @Test("A book's estimate comes from its own text and the model that read it")
    func bookEstimates() throws {
        let models = AIModels.shared
        let line = String(repeating: "کتاب ", count: 340)
        let short = try #require(models.estimate(models.suggested, pages: [Self.page(line)], reader: .ketab))
        let long = try #require(models.estimate(models.suggested, pages: Array(repeating: Self.page(line), count: 100) + [Self.page()], reader: .ketab))
        #expect(short.costText == "Under $0.01" && short.timeText == "Under 1 min")
        #expect(abs(long.cost.upperBound - 100 * short.cost.upperBound) < 1e-4)
        #expect(long.misreadWordsFixedText == "50%" && long.changesRightText == "96%")
        #expect(models.estimate(models.suggested, pages: [Self.page()], reader: .bina) == nil)
        #expect(AIEstimate.actualCostText(0.004) == "under $0.01" && AIEstimate.actualCostText(1.234) == "$1.23")
    }
}
