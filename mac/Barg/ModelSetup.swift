import BargCore
import Foundation
import Observation

/// One reading model on this Mac: checked at launch, installed only after the user accepts its licence.
@Observable
final class ModelSetup {
    enum Phase: Equatable {
        case checking
        case needsDownload(damaged: Bool)
        case downloading(fraction: Double)
        case failed(String)
        case ready
    }

    private(set) var phase: Phase = .checking
    private(set) var models: InstalledModels?

    private let store: ModelStore

    init(store: ModelStore) {
        self.store = store
    }

    var folder: URL { store.root }
    var model: ReadingModel { store.model }
    var descriptor: ModelDescriptor { store.descriptor }

    func check() async {
        phase = .checking
        do {
            switch try await store.status() {
            case .missing: phase = .needsDownload(damaged: false)
            case .damaged: phase = .needsDownload(damaged: true)
            case .ready(let models): ready(models)
            }
        } catch {
            phase = .failed(error.localizedDescription)
        }
    }

    /// Call only after the user has accepted the model's licence.
    func download() async {
        phase = .downloading(fraction: 0)
        do {
            let models = try await store.install { [weak self] fraction in
                Task { @MainActor in
                    // Progress hops may arrive out of order; never move backwards.
                    guard let self, case .downloading(let current) = self.phase, fraction > current else { return }
                    self.phase = .downloading(fraction: fraction)
                }
            }
            ready(models)
        } catch {
            phase = .failed(error.localizedDescription)
        }
    }

    /// Deletes the downloaded files; the setup screen then asks again before downloading.
    func remove() {
        do {
            try store.remove()
            models = nil
            phase = .needsDownload(damaged: false)
        } catch {
            phase = .failed(error.localizedDescription)
        }
    }

    private func ready(_ models: InstalledModels) {
        self.models = models
        phase = .ready
    }
}
