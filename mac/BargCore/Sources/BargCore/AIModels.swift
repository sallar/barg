import Foundation

/// The AI services and models "Fix with AI" offers, with the prompt they were tested with, their
/// prices and the measured results. All of it is in `ai-models.json`, which the Windows app reads too.
/// Where the figures come from is in docs/DEVELOPMENT.md.
public struct AIModels: Sendable {
    public let providers: [AIProvider]
    /// The day the prices were last compared with the providers' own pages.
    public let pricesChecked: Date
    let imageMargin: Double
    let requestsAtOnce: Int
    let maximumOutputTokens: Int
    let typicalBook: File.Book
    let instructions: String
    /// Added for services that may not support answers in a set format.
    let jsonInstructions: String
    /// The answer's JSON schema, kept as JSON because it's only ever passed on.
    let schema: Data

    struct File: Decodable {
        struct Book: Decodable, Sendable { let pages, charactersPerPage: Int }
        let providers: [AIProvider]
        let pricesChecked: String
        let imageMargin: Double
        let requestsAtOnce, maximumOutputTokens: Int
        let typicalBook: Book
        let instructions, jsonInstructions: String
    }

    public static let shared: AIModels = {
        let data = try! Data(contentsOf: Bundle.module.url(forResource: "ai-models", withExtension: "json")!)
        return try! AIModels(json: data)
    }()

    init(json: Data) throws {
        let file = try JSONDecoder().decode(File.self, from: json)
        let object = try JSONSerialization.jsonObject(with: json) as! [String: Any]
        providers = file.providers
        pricesChecked = try Date(file.pricesChecked, strategy: .iso8601.year().month().day())
        imageMargin = file.imageMargin
        requestsAtOnce = file.requestsAtOnce
        maximumOutputTokens = file.maximumOutputTokens
        typicalBook = file.typicalBook
        instructions = file.instructions
        jsonInstructions = file.jsonInstructions
        schema = try JSONSerialization.data(withJSONObject: object["schema"]!)
    }

    public var suggested: AIModel { providers.flatMap(\.models).first { $0.isSuggested }! }

    public func provider(of model: AIModel) -> AIProvider { providers.first { $0.models.contains(model) } ?? .custom }
}

/// A company, or the user's own choice of server, that can correct a book's text.
public struct AIProvider: Decodable, Sendable, Identifiable, Hashable {
    public let id: String
    public let name: String
    public let keyPage: URL?
    public let billingPage: URL?
    public let keyNote: String?
    /// What the provider's own documents say it does with the text, and where they say it.
    public let dataPolicy: String
    public let policyPages: [URL]
    public let models: [AIModel]

    /// A server that understands OpenAI's chat completions: an aggregator, a company's own or a local one.
    public static let custom = AIProvider(
        id: "custom", name: "Other Service", keyPage: nil, billingPage: nil, keyNote: nil,
        dataPolicy: "What happens to your text depends on the service you enter. Check its privacy policy.",
        policyPages: [], models: [])
}

public struct AIModel: Decodable, Sendable, Identifiable, Hashable {
    public let id: String
    public let name: String
    let effort: String?
    private let suggested: Bool?
    /// US dollars per million tokens; nil when Barg doesn't know.
    public let inputPrice: Double?
    public let outputPrice: Double?
    let tokens: Tokens?
    private let measured: [String: Measured]?

    /// How many tokens a page takes. Measured, so only tested models have it.
    struct Tokens: Decodable, Sendable, Hashable {
        let inputPerPage, inputPerCharacter: Double
        /// By reading model: a text with more mistakes takes more thinking.
        let outputPerCharacter: [String: Double]
    }

    struct Measured: Decodable, Sendable, Hashable {
        let secondsPerPage, misreadWordsFixed, changesRight: Double
    }

    public var isSuggested: Bool { suggested == true }
    public var isTested: Bool { measured != nil }

    func measured(with reader: ReadingModel) -> Measured? { measured?[reader.rawValue] }

    /// A model on a server of the user's choice.
    static func custom(named name: String) -> AIModel {
        AIModel(id: name, name: name, effort: nil, suggested: nil, inputPrice: nil, outputPrice: nil, tokens: nil, measured: nil)
    }

    /// What's known without a test: the provider's own prices.
    public var priceText: String? {
        guard let inputPrice, let outputPrice else { return nil }
        return String(format: "$%.2f in, $%.2f out per million tokens", inputPrice, outputPrice)
    }

    public func cost(of usage: AIUsage) -> Double? {
        guard let inputPrice, let outputPrice else { return nil }
        return (Double(usage.inputTokens) * inputPrice + Double(usage.outputTokens) * outputPrice) / 1_000_000
    }
}

/// The tokens a provider says it counted. Thinking counts as output, as it's billed.
public struct AIUsage: Sendable, Equatable {
    public var inputTokens = 0
    public var outputTokens = 0

    public init(inputTokens: Int = 0, outputTokens: Int = 0) {
        (self.inputTokens, self.outputTokens) = (inputTokens, outputTokens)
    }

    static func += (a: inout AIUsage, b: AIUsage) {
        a.inputTokens += b.inputTokens
        a.outputTokens += b.outputTokens
    }
}

// MARK: - Estimates

/// What a tested model probably costs and does for a book. Ranges cover the reading models asked about.
public struct AIEstimate: Sendable, Equatable {
    public let cost: ClosedRange<Double>     // US dollars
    public let seconds: ClosedRange<Double>  // with pages sent side by side, which wasn't timed
    public let misreadWordsFixed: ClosedRange<Double>
    public let changesRight: ClosedRange<Double>

    /// "$0.35–0.55", in steps that don't promise more than an estimate can.
    public var costText: String {
        let (low, high) = (Self.rounded(cost.lowerBound), Self.rounded(cost.upperBound))
        if high < 0.01 { return "Under $0.01" }
        return low == high || low < 0.01 ? "$\(Self.dollars(high))" : "$\(Self.dollars(low))–\(Self.dollars(high))"
    }

    public var timeText: String {
        let (low, high) = (Int((seconds.lowerBound / 60).rounded()), Int((seconds.upperBound / 60).rounded()))
        if high < 1 { return "Under 1 min" }
        return low == high || low < 1 ? "\(high) min" : "\(low)–\(high) min"
    }

    public var misreadWordsFixedText: String { Self.percent(misreadWordsFixed, step: 5) }
    public var changesRightText: String { Self.percent(changesRight, step: 1) }

    private static func rounded(_ dollars: Double) -> Double {
        let step = dollars < 0.1 ? 0.01 : dollars < 1 ? 0.05 : dollars < 10 ? 0.5 : 1
        return (dollars / step).rounded() * step
    }

    private static func dollars(_ value: Double) -> String { String(format: value < 9.99 ? "%.2f" : "%.0f", value) }

    private static func percent(_ range: ClosedRange<Double>, step: Double) -> String {
        let (low, high) = (Int((range.lowerBound * 100 / step).rounded() * step), Int((range.upperBound * 100 / step).rounded() * step))
        return low == high ? "\(high)%" : "\(low)–\(high)%"
    }

    /// What a run cost, from the tokens the provider counted.
    public static func actualCostText(_ dollars: Double) -> String {
        dollars < 0.01 ? "under $0.01" : "$" + String(format: "%.2f", dollars)
    }
}

extension AIModels {
    /// For a typical 300-page book, whichever model reads it.
    public func typicalEstimate(_ model: AIModel) -> AIEstimate? {
        estimate(model, characters: Array(repeating: typicalBook.charactersPerPage, count: typicalBook.pages), readers: ReadingModel.allCases)
    }

    /// For this book's own pages, as `reader` read them.
    public func estimate(_ model: AIModel, pages: [OCRPage], reader: ReadingModel) -> AIEstimate? {
        estimate(model, characters: pages.map { AIText.prompt($0).unicodeScalars.count }.filter { $0 > 0 }, readers: [reader])
    }

    /// The pages with text: the others aren't sent.
    public static func pagesToSend(_ pages: [OCRPage]) -> Int { pages.count { !AIText.prompt($0).isEmpty } }

    private func estimate(_ model: AIModel, characters: [Int], readers: [ReadingModel]) -> AIEstimate? {
        guard let tokens = model.tokens, !characters.isEmpty else { return nil }
        let (pages, total) = (Double(characters.count), Double(characters.reduce(0, +)))
        let perReader = readers.compactMap { reader -> (cost: Double, seconds: Double, AIModel.Measured)? in
            guard let measured = model.measured(with: reader), let output = tokens.outputPerCharacter[reader.rawValue],
                  let cost = model.cost(of: AIUsage(inputTokens: Int(pages * tokens.inputPerPage + total * tokens.inputPerCharacter),
                                                    outputTokens: Int(total * output))) else { return nil }
            return (cost, max(1, pages / Double(requestsAtOnce)) * measured.secondsPerPage, measured)
        }
        guard !perReader.isEmpty else { return nil }
        func range(_ value: ((cost: Double, seconds: Double, AIModel.Measured)) -> Double) -> ClosedRange<Double> {
            let values = perReader.map(value)
            return values.min()!...values.max()!
        }
        return AIEstimate(cost: range { $0.cost }, seconds: range { $0.seconds },
                          misreadWordsFixed: range { $0.2.misreadWordsFixed }, changesRight: range { $0.2.changesRight })
    }
}
