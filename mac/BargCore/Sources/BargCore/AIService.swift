import Foundation

/// Why an AI service didn't correct a page, in words for the person whose key it is.
public enum AIError: LocalizedError, Equatable, Sendable {
    // These would fail every page, so they stop the run.
    case wrongKey, noCredit, limitReached, tooManyRequests, accessRefused, unknownModel
    case offline, unreachable, insecureAddress
    case rejected(String)
    // These are about one page.
    case serverProblem, timedOut, answerTooLong, answerRefused, unreadableAnswer

    public var stopsRun: Bool {
        switch self {
        case .wrongKey, .noCredit, .limitReached, .tooManyRequests, .accessRefused, .unknownModel, .offline, .unreachable,
             .insecureAddress, .rejected: true
        case .serverProblem, .timedOut, .answerTooLong, .answerRefused, .unreadableAnswer: false
        }
    }

    /// The key itself was accepted, whatever else went wrong.
    public var keyWorks: Bool { self == .noCredit || self == .limitReached || self == .tooManyRequests }

    public var errorDescription: String? {
        switch self {
        case .wrongKey: "The service didn’t accept this key. Check that you copied all of it and that it hasn’t been deleted."
        case .noCredit: "This key works, but its account has no credit. Add some on the provider’s billing page, then try again."
        case .limitReached: "This key has reached its spending or daily limit. Raise the limit on the provider’s page, or try again later."
        case .tooManyRequests: "The service is limiting how fast this account can send pages. Wait a few minutes, then try again."
        case .accessRefused: "The service refused the connection. It may not be available in your country, or this key may not be allowed to use this model."
        case .unknownModel: "The service doesn’t have this model at this address. Check the model’s name and the address."
        case .offline: "There’s no internet connection."
        case .unreachable: "The service couldn’t be reached. Check your connection and the address, then try again."
        case .insecureAddress: "Use an address that starts with https://. Only a server on your own computer or network can use http://."
        case .rejected(let message): message.isEmpty ? "The service didn’t accept the request." : "The service didn’t accept the request: “\(message)”"
        case .serverProblem: "The service had a problem."
        case .timedOut: "The service took too long to answer."
        case .answerTooLong: "The answer was cut off."
        case .answerRefused: "The model declined to answer."
        case .unreadableAnswer: "The answer wasn’t a list of corrections."
        }
    }
}

/// Sends one HTTP request. Tests answer without a network.
public protocol AITransport: Sendable {
    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse)
}

/// A session that keeps nothing on disk and never follows a redirect: the key is for one server only.
public final class AIWebTransport: NSObject, AITransport, URLSessionTaskDelegate {
    private let session: URLSession = {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.timeoutIntervalForRequest = 300  // the slowest tested page took 54 s
        configuration.httpMaximumConnectionsPerHost = 16
        return URLSession(configuration: configuration)
    }()

    public func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        let (data, response) = try await session.data(for: request, delegate: self)
        return (data, response as! HTTPURLResponse)
    }

    public func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                           newRequest request: URLRequest) async -> URLRequest? { nil }
}

/// A model at a provider, with the user's key: everything needed to ask about a page.
public struct AIService: Sendable {
    public let provider: AIProvider
    public let model: AIModel
    private let key: String
    public let address: URL?  // only for the user's own choice of server
    private let transport: any AITransport
    private let models: AIModels

    public init(model: AIModel, key: String, transport: any AITransport, models: AIModels = .shared) {
        (self.provider, self.model, self.key, self.address) = (models.provider(of: model), model, key, nil)
        (self.transport, self.models) = (transport, models)
    }

    /// A server with OpenAI's chat completions, at `address` (which ends before `/chat/completions`).
    public init(customModel name: String, address: URL, key: String, transport: any AITransport, models: AIModels = .shared) {
        (self.provider, self.model, self.key, self.address) = (.custom, .custom(named: name), key, address)
        (self.transport, self.models) = (transport, models)
    }

    /// An address someone typed, as the start of every request's address. nil when it isn't one.
    public static func customAddress(_ typed: String) -> URL? {
        var text = typed.trimmingCharacters(in: .whitespacesAndNewlines)
        if !text.contains("://") { text = "https://" + text }
        for ending in ["/", "/chat/completions", "/"] where text.hasSuffix(ending) { text.removeLast(ending.count) }
        guard let url = URL(string: text), ["http", "https"].contains(url.scheme?.lowercased()), url.host()?.isEmpty == false,
              url.user() == nil, url.query() == nil else { return nil }
        return url
    }

    /// Plain http would show the key and the book to anyone on the way, so only a nearby server can use it.
    static func isNearby(_ host: String) -> Bool {
        let parts = host.split(separator: ".").map { Int($0) }
        if parts.count == 4, let a = parts[0], let b = parts[1], parts[2] != nil, parts[3] != nil {
            return a == 127 || a == 10 || a == 192 && b == 168 || a == 172 && (16...31).contains(b)
        }
        return host == "localhost" || host == "::1" || host == "[::1]" || host.hasSuffix(".local") || host.hasSuffix(".localhost")
    }

    struct Answer: Equatable {
        let text: String
        let usage: AIUsage
    }

    enum Outcome {
        case answered([AIProposal], AIUsage)
        /// `usage` is what the page cost anyway.
        case failed(AIError, AIUsage)
        /// Worth trying again, after `seconds` if the service said how long.
        case busy(AIError, after: Double?)
    }

    /// One made-up sentence, to check the key, the account's credit and the model in one go.
    public func test() async throws(AIError) {
        switch await ask("1: این یک کتاب است.") {
        case .answered: return
        case .failed(let error, _), .busy(let error, _): throw error
        }
    }

    /// Asks for the changes to one page of numbered lines. Tries once; the caller decides about trying again.
    func ask(_ prompt: String) async -> Outcome {
        if let address, address.scheme?.lowercased() == "http", !Self.isNearby(address.host() ?? "") { return .failed(.insecureAddress, AIUsage()) }
        var (data, response): (Data, HTTPURLResponse)
        do {
            (data, response) = try await transport.send(request(prompt))
            // Some servers don't know answers in a set format; the instructions ask for the same one.
            if address != nil, [400, 422].contains(response.statusCode) {
                (data, response) = try await transport.send(request(prompt, setsFormat: false))
            }
        } catch {
            return Self.outcome(of: error)
        }
        guard response.statusCode == 200 else { return outcome(status: response.statusCode, data, retryAfter: response.value(forHTTPHeaderField: "Retry-After")) }
        return read(data)
    }

    // MARK: - Requests

    func request(_ prompt: String, setsFormat: Bool = true) -> URLRequest {
        let schema = try! JSONSerialization.jsonObject(with: models.schema)
        let maximum = models.maximumOutputTokens
        var headers: [String: String] = [:]
        let url: URL, body: [String: Any]
        switch provider.id {
        case "openai":
            url = URL(string: "https://api.openai.com/v1/responses")!
            headers["Authorization"] = "Bearer \(key)"
            body = ["model": model.id, "instructions": models.instructions, "input": prompt, "max_output_tokens": maximum, "store": false,
                    "reasoning": ["effort": model.effort!],
                    "text": ["format": ["type": "json_schema", "name": "changes", "schema": schema, "strict": true]]]
        case "anthropic":
            url = URL(string: "https://api.anthropic.com/v1/messages")!
            headers["x-api-key"] = key
            headers["anthropic-version"] = "2023-06-01"
            body = ["model": model.id, "max_tokens": maximum, "system": models.instructions, "messages": [["role": "user", "content": prompt]],
                    "output_config": ["effort": model.effort!, "format": ["type": "json_schema", "schema": schema]]]
        case "gemini":
            url = URL(string: "https://generativelanguage.googleapis.com/v1beta/interactions")!
            headers["x-goog-api-key"] = key
            headers["Api-Revision"] = "2026-05-20"
            body = ["model": model.id, "system_instruction": models.instructions, "input": prompt, "store": false,
                    "generation_config": ["thinking_level": model.effort!, "max_output_tokens": maximum],
                    "response_format": ["type": "text", "mime_type": "application/json", "schema": schema]]
        default:
            url = address!.appending(path: "chat/completions")
            if !key.isEmpty { headers["Authorization"] = "Bearer \(key)" }
            var chat: [String: Any] = ["model": model.id, "messages": [["role": "system", "content": models.instructions + models.jsonInstructions],
                                                                      ["role": "user", "content": prompt]]]
            if setsFormat { chat["response_format"] = ["type": "json_schema", "json_schema": ["name": "changes", "schema": schema, "strict": true]] }
            body = chat
        }
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.httpBody = try! JSONSerialization.data(withJSONObject: body, options: [.sortedKeys, .withoutEscapingSlashes])
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        for (name, value) in headers { request.setValue(value, forHTTPHeaderField: name) }
        return request
    }

    // MARK: - Answers

    private func read(_ data: Data) -> Outcome {
        guard let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return .failed(.unreadableAnswer, AIUsage()) }
        let usage = object["usage"] as? [String: Any] ?? [:]
        func count(_ names: String...) -> Int { names.reduce(0) { $0 + (usage[$1] as? Int ?? 0) } }
        func texts(_ items: Any?, _ type: String) -> String {
            (items as? [[String: Any]] ?? []).filter { $0["type"] as? String == type }.compactMap { $0["text"] as? String }.joined()
        }
        let used: AIUsage, stop: String?
        var text: String
        switch provider.id {
        case "openai":
            used = AIUsage(inputTokens: count("input_tokens"), outputTokens: count("output_tokens"))
            let content = (object["output"] as? [[String: Any]] ?? []).filter { $0["type"] as? String == "message" }.flatMap { $0["content"] as? [[String: Any]] ?? [] }
            text = texts(content, "output_text")
            let status = object["status"] as? String
            let reason = (object["incomplete_details"] as? [String: Any])?["reason"] as? String
            stop = content.contains { $0["type"] as? String == "refusal" } ? "refusal" : status == "completed" ? nil : reason ?? status
        case "anthropic":
            used = AIUsage(inputTokens: count("input_tokens", "cache_read_input_tokens", "cache_creation_input_tokens"), outputTokens: count("output_tokens"))
            text = texts(object["content"], "text")
            let reason = object["stop_reason"] as? String
            stop = reason == "end_turn" ? nil : reason
        case "gemini":
            used = AIUsage(inputTokens: count("total_input_tokens"), outputTokens: count("total_output_tokens", "total_thought_tokens"))
            text = (object["steps"] as? [[String: Any]] ?? []).filter { $0["type"] as? String == "model_output" }.map { texts($0["content"], "text") }.joined()
            let status = object["status"] as? String
            stop = status == "completed" ? nil : status
        default:
            used = AIUsage(inputTokens: count("prompt_tokens"), outputTokens: count("completion_tokens"))
            let choice = (object["choices"] as? [[String: Any]])?.first
            text = (choice?["message"] as? [String: Any])?["content"] as? String ?? ""
            let reason = choice?["finish_reason"] as? String
            stop = reason == "stop" ? nil : reason
            // Without a set format, models wrap the answer in their thoughts or a code block.
            if let start = text.range(of: "\\{\\s*\"changes\"", options: [.regularExpression])?.lowerBound, let end = text.lastIndex(of: "}"), start < end {
                text = String(text[start...end])
            }
        }
        switch stop {
        case nil: break
        case "max_output_tokens", "max_tokens", "length", "incomplete", "model_context_window_exceeded": return .failed(.answerTooLong, used)
        case "refusal", "content_filter": return .failed(.answerRefused, used)
        default: return .failed(.unreadableAnswer, used)
        }
        guard let proposals = AIProposal.list(from: text) else { return .failed(.unreadableAnswer, used) }
        return .answered(proposals, used)
    }

    private func outcome(status: Int, _ data: Data, retryAfter: String?) -> Outcome {
        let error = (try? JSONSerialization.jsonObject(with: data) as? [String: Any])?["error"]
        let fields = error as? [String: Any] ?? [:]
        let codes = Set([fields["code"], fields["type"], fields["status"], (fields["details"] as? [String: Any])?["error_code"]].compactMap { $0 as? String })
        // Some services repeat the key they were sent.
        var message = fields["message"] as? String ?? error as? String ?? ""
        if !key.isEmpty { message = message.replacingOccurrences(of: key, with: "…") }
        message = String(message.prefix(200))

        if status == 402 || !codes.isDisjoint(with: ["credit_balance_exhausted", "insufficient_quota", "billing_error"])
            || message.localizedCaseInsensitiveContains("credit balance") { return .failed(.noCredit, AIUsage()) }
        if codes.contains("quota_exceeded") || codes.contains(where: { $0.contains("spend_limit") }) { return .failed(.limitReached, AIUsage()) }
        switch status {
        case 401: return .failed(.wrongKey, AIUsage())
        case 403: return .failed(.accessRefused, AIUsage())
        case 404: return .failed(.unknownModel, AIUsage())
        case 429: return .busy(.tooManyRequests, after: retryAfter.flatMap(Double.init))
        case 408, 409, 500...: return .busy(.serverProblem, after: retryAfter.flatMap(Double.init))
        default: return .failed(.rejected(message), AIUsage())
        }
    }

    private static func outcome(of error: any Error) -> Outcome {
        switch (error as? URLError)?.code {
        case .timedOut: .busy(.timedOut, after: nil)
        case .notConnectedToInternet, .dataNotAllowed, .internationalRoamingOff: .failed(.offline, AIUsage())
        case .appTransportSecurityRequiresSecureConnection: .failed(.insecureAddress, AIUsage())
        default: .busy(.unreachable, after: nil)  // a dropped connection, usually
        }
    }
}
