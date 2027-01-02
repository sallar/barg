import BargCore
import Foundation
import Observation
import Security

/// The AI service "Fix with AI" uses: which one, and the user's keys. Nothing is set up, or sent
/// anywhere, until the user does it.
@Observable
final class AISetup {
    enum Choice: Hashable {
        case model(AIModel)
        case custom
    }

    /// What the provider screen edits. An empty key means the saved one.
    struct Draft: Equatable {
        var choice: Choice
        var key = ""
        var customAddress = ""
        var customModel = ""
    }

    let models: AIModels
    private let defaults: UserDefaults
    private let transport: any AITransport
    private(set) var choice: Choice?
    private var customAddress: String
    private var customModel: String
    /// Kept so that showing the screen doesn't read the keys themselves.
    private var providersWithKey: Set<AIProvider.ID>

    init(models: AIModels, defaults: UserDefaults, transport: any AITransport) {
        (self.models, self.defaults, self.transport) = (models, defaults, transport)
        customAddress = defaults.string(forKey: "aiCustomAddress") ?? ""
        customModel = defaults.string(forKey: "aiCustomModel") ?? ""
        let saved = defaults.string(forKey: "aiModel")
        choice = saved == AIProvider.custom.id ? .custom : models.providers.flatMap(\.models).first { $0.id == saved }.map(Choice.model)
        providersWithKey = Set((models.providers + [.custom]).map(\.id).filter(Keychain.hasKey))
    }

    var draft: Draft {
        Draft(choice: choice ?? .model(models.suggested), customAddress: customAddress, customModel: customModel)
    }

    /// "GPT-6 Luna", or the model on the user's own server.
    var modelName: String? {
        switch choice {
        case .model(let model): model.name
        case .custom: customModel
        case nil: nil
        }
    }

    func provider(of choice: Choice) -> AIProvider {
        switch choice {
        case .model(let model): models.provider(of: model)
        case .custom: .custom
        }
    }

    /// A key for another server isn't this one's.
    func hasKey(for draft: Draft) -> Bool {
        let provider = provider(of: draft.choice)
        guard providersWithKey.contains(provider.id) else { return false }
        return draft.choice != .custom || Self.origin(draft.customAddress) == Self.origin(customAddress)
    }

    /// Whether there's enough to try: the user's own server may not need a key.
    func isComplete(_ draft: Draft) -> Bool {
        draft.choice == .custom
            ? AIService.customAddress(draft.customAddress) != nil && !draft.customModel.trimmed.isEmpty
            : !draft.key.trimmed.isEmpty || hasKey(for: draft)
    }

    /// The chosen service, when it's ready to use.
    var service: AIService? { choice == nil ? nil : service(for: draft) }

    private func service(for draft: Draft) -> AIService? {
        guard isComplete(draft) else { return nil }
        let key = draft.key.trimmed.isEmpty && hasKey(for: draft) ? Keychain.key(for: provider(of: draft.choice).id) ?? "" : draft.key.trimmed
        switch draft.choice {
        case .model(let model):
            return key.isEmpty ? nil : AIService(model: model, key: key, transport: transport, models: models)
        case .custom:
            return AIService.customAddress(draft.customAddress).map {
                AIService(customModel: draft.customModel.trimmed, address: $0, key: key, transport: transport, models: models)
            }
        }
    }

    /// Asks the service about one made-up sentence, and keeps the key if it's a real one.
    func test(_ draft: Draft) async throws {
        guard let service = service(for: draft) else { throw AIError.wrongKey }
        do {
            try await service.test()
        } catch {
            if error.keyWorks { try saveKey(of: draft) }
            throw error
        }
        try saveKey(of: draft)
    }

    private func saveKey(of draft: Draft) throws {
        let id = provider(of: draft.choice).id
        if draft.choice == .custom {
            if !hasKey(for: draft) { removeKey(of: .custom) }
            customAddress = draft.customAddress.trimmed
            customModel = draft.customModel.trimmed
            defaults.set(customAddress, forKey: "aiCustomAddress")
            defaults.set(customModel, forKey: "aiCustomModel")
        }
        guard !draft.key.trimmed.isEmpty else { return }
        try Keychain.save(draft.key.trimmed, for: id)
        providersWithKey.insert(id)
    }

    func choose(_ choice: Choice) {
        self.choice = choice
        defaults.set(choice == .custom ? AIProvider.custom.id : { if case .model(let model) = choice { model.id } else { nil } }(), forKey: "aiModel")
    }

    func removeKey(of provider: AIProvider) {
        Keychain.remove(provider.id)
        providersWithKey.remove(provider.id)
    }

    private static func origin(_ address: String) -> String? {
        AIService.customAddress(address).map { "\($0.scheme ?? "")://\($0.host() ?? ""):\($0.port ?? 0)" }
    }
}

private extension String {
    var trimmed: String { trimmingCharacters(in: .whitespacesAndNewlines) }
}

/// The user's keys, in the login keychain: one per provider.
private enum Keychain {
    struct Failure: LocalizedError {
        let status: OSStatus
        var errorDescription: String? {
            "The key works, but it couldn’t be saved in your keychain: \(SecCopyErrorMessageString(status, nil) as String? ?? "error \(status)")"
        }
    }

    private static func query(_ provider: AIProvider.ID) -> [CFString: Any] {
        [kSecClass: kSecClassGenericPassword, kSecAttrService: "dev.sallar.barg.ai", kSecAttrAccount: provider]
    }

    static func hasKey(_ provider: AIProvider.ID) -> Bool {
        SecItemCopyMatching(query(provider) as CFDictionary, nil) == errSecSuccess
    }

    static func key(for provider: AIProvider.ID) -> String? {
        var result: CFTypeRef?
        let query = query(provider).merging([kSecReturnData: true]) { $1 }
        guard SecItemCopyMatching(query as CFDictionary, &result) == errSecSuccess, let data = result as? Data else { return nil }
        return String(data: data, encoding: .utf8)
    }

    static func save(_ key: String, for provider: AIProvider.ID) throws {
        remove(provider)
        let item = query(provider).merging([kSecValueData: Data(key.utf8), kSecAttrLabel: "Barg AI Key (\(provider))"]) { $1 }
        let status = SecItemAdd(item as CFDictionary, nil)
        guard status == errSecSuccess else { throw Failure(status: status) }
    }

    static func remove(_ provider: AIProvider.ID) {
        SecItemDelete(query(provider) as CFDictionary)
    }
}
