import CoreML
import CryptoKit
import Foundation

/// The two reading models Barg can use. Bina is the default; Ketab OCR is optional.
public enum ReadingModel: String, CaseIterable, Sendable, Identifiable {
    case bina, ketab

    public var id: String { rawValue }

    public var descriptor: ModelDescriptor {
        switch self {
        case .bina: .bina
        case .ketab: .ketab
        }
    }
}

/// What a reading model is, who made it, its licence, and its files with their SHA-256.
public struct ModelDescriptor: Sendable {
    public let name: String
    public let author: String
    public let licenseName: String
    public let licenseURL: URL
    /// Where people can read about the model.
    public let pageURL: URL
    /// Files are downloaded from `downloadBase/<path>`, a pinned commit of the author's repository.
    public let downloadBase: URL
    /// Under the store's root; the first path component is the model's own folder.
    let folder: String
    let files: [File]
    /// Core ML packages among the files, compiled after installing.
    let packages: [String]

    struct File {
        let path: String
        let size: Int
        let sha256: String
    }

    public var downloadSize: Int { files.reduce(0) { $0 + $1.size } }
    public var isNonCommercial: Bool { licenseName.contains("NC") }

    /// Bina 0.4 Microscopy, Core ML packages by its author, pinned to one commit.
    static let bina = ModelDescriptor(
        name: "Bina 0.4 Microscopy (Core ML)", author: "Reza2kn", licenseName: "CC BY-NC 4.0",
        licenseURL: URL(string: "https://creativecommons.org/licenses/by-nc/4.0/")!,
        pageURL: URL(string: "https://huggingface.co/Reza2kn/Bina-0.4-Microscopy-CoreML/tree/8ec2dce662531a496521c9a200517a951732ac20")!,
        downloadBase: URL(string: "https://huggingface.co/Reza2kn/Bina-0.4-Microscopy-CoreML/resolve/8ec2dce662531a496521c9a200517a951732ac20")!,
        folder: "Bina-0.4-Microscopy-CoreML/8ec2dce",
        files: [
            File(path: "vocab.json", size: 20007, sha256: "d4330d46b65dca6f328fa6191bf02240c819ad83d9216bd9c78c13de895048dc"),
            File(path: "det_main.fp16.mlpackage/Manifest.json", size: 617, sha256: "5c2e510f4ae03586d64b393f8f7d3e18ead30247b8cb608d5bba1e4a0c32184f"),
            File(path: "det_main.fp16.mlpackage/Data/com.apple.CoreML/model.mlmodel", size: 70636, sha256: "51ac7078ad1cc2fff9fa8276d9e355e9254aa60f01bbf1633a9b4cf56cd4ce57"),
            File(path: "det_main.fp16.mlpackage/Data/com.apple.CoreML/weights/weight.bin", size: 1417216, sha256: "a124b7c6d288fd981841ca54d7fb71614bf669b5450fa68d8f3f0dff76fb800c"),
            File(path: "det_print.fp16.mlpackage/Manifest.json", size: 617, sha256: "df17ab5d9b5275e790672bbd29f357d99e826b766639a7826545ed9dec07d885"),
            File(path: "det_print.fp16.mlpackage/Data/com.apple.CoreML/model.mlmodel", size: 70636, sha256: "01693b389aa2e277689e066170bad4fe38952d11b5db252c24338346837521e9"),
            File(path: "det_print.fp16.mlpackage/Data/com.apple.CoreML/weights/weight.bin", size: 1417216, sha256: "d1f08a9fbcc4ae62ad5b80ed0b6881b956f2cf1c4a19c3e41cc0a7535cc108f2"),
            File(path: "reader.fp16.mlpackage/Manifest.json", size: 617, sha256: "4848650f29e5fc686d47d746c902eaf2f04322e94294ce3701d15522eac19a21"),
            File(path: "reader.fp16.mlpackage/Data/com.apple.CoreML/model.mlmodel", size: 184853, sha256: "3c8faaffb14bcb8c64d8e93e66be571b9342d3709f8ac151461dbb6a219a9d71"),
            File(path: "reader.fp16.mlpackage/Data/com.apple.CoreML/weights/weight.bin", size: 16283506, sha256: "695cb55e4d7b8aaf798627ee30b3b9645bb320217efd5099d0378ad17bdd935c"),
        ],
        packages: ["det_main.fp16", "det_print.fp16", "reader.fp16"])

    /// Ketab OCR's own Core ML files, by its author: the v9 line reader, its alphabet, and the line
    /// detector (PaddleOCR PP-OCRv5 mobile), pinned to one commit. Only these; the repository's other
    /// Core ML models (layout, couplets, English, tables) aren't used.
    static let ketab = ModelDescriptor(
        name: "Ketab OCR v9 (Core ML)", author: "iw4p", licenseName: "Apache 2.0",
        licenseURL: URL(string: "https://www.apache.org/licenses/LICENSE-2.0")!,
        pageURL: URL(string: "https://huggingface.co/iw4p/ketab-ocr/tree/be242846e44186d500231c10f3ec3f9a5e43c535/coreml")!,
        downloadBase: URL(string: "https://huggingface.co/iw4p/ketab-ocr/resolve/be242846e44186d500231c10f3ec3f9a5e43c535")!,
        folder: "Ketab-OCR-CoreML/be24284",
        files: [
            File(path: "coreml/v9_alphabet.json", size: 1006, sha256: "d85a8bb8b82f64275151d32b412e20b9864cb4e0e8f0495add47e975b01f4939"),
            File(path: "coreml/v9.mlpackage/Manifest.json", size: 617, sha256: "33937f72d64fb7a3cf2114ac7c6d3eb6bbdc5891568cae7a4697ef64cd1a9d23"),
            File(path: "coreml/v9.mlpackage/Data/com.apple.CoreML/model.mlmodel", size: 68263, sha256: "385a314d754d182b85f3a22f0fc4e98ee7d82d6e80aecf937921c4c05e85efd8"),
            File(path: "coreml/v9.mlpackage/Data/com.apple.CoreML/weights/weight.bin", size: 22532032, sha256: "fe423ef55d5dcdd2d45614beb34ac2afef74ba4a39c6c582b4729c79c297ad23"),
            File(path: "coreml/book/lines.mlpackage/Manifest.json", size: 617, sha256: "bd28af5c26183a24891f19b24553903d06aab6449b64485611550d4d70750406"),
            File(path: "coreml/book/lines.mlpackage/Data/com.apple.CoreML/model.mlmodel", size: 124968, sha256: "5fe31ed1921238ee1e1d4c2267d9fb42a11efa0d7b15860db96865e23e9651a0"),
            File(path: "coreml/book/lines.mlpackage/Data/com.apple.CoreML/weights/weight.bin", size: 4693344, sha256: "f5469fd464978f48472cb2de09350431efa32c4441acba9505ad32ece01378cd"),
        ],
        packages: ["coreml/v9", "coreml/book/lines"])
}

/// A reading model's files on disk, verified and compiled for Core ML.
public struct InstalledModels: Sendable {
    public let model: ReadingModel
    let directory: URL

    // Bina
    var vocabulary: URL { directory.appending(path: "vocab.json") }
    var reader: URL { directory.appending(path: "compiled/reader.fp16.mlmodelc") }
    func detector(_ detector: Detector) -> URL {
        directory.appending(path: detector == .main ? "compiled/det_main.fp16.mlmodelc" : "compiled/det_print.fp16.mlmodelc")
    }

    // Ketab
    var ketabDetector: URL { directory.appending(path: "compiled/coreml/book/lines.mlmodelc") }
    var ketabReader: URL { directory.appending(path: "compiled/coreml/v9.mlmodelc") }
    var ketabAlphabet: URL { directory.appending(path: "coreml/v9_alphabet.json") }
}

/// Installs a reading model into Application Support and checks every file against its SHA-256:
/// at install and on every launch. Weights are never bundled with the app: each model is downloaded
/// from its author's repository, pinned to one commit, after the user accepts its licence. Only Core
/// ML packages and data are fetched: no code, no pickles.
public struct ModelStore: Sendable {
    public enum Status: Sendable {
        case missing
        case damaged
        case ready(InstalledModels)
    }

    public enum Failure: LocalizedError {
        case http(String, Int)
        case checksum(String)

        public var errorDescription: String? {
            switch self {
            case .http(let path, let code): "Downloading \(path) failed (HTTP \(code))."
            case .checksum(let path): "\(path) didn’t match its published checksum."
            }
        }
    }

    /// `~/Library/Application Support/Barg/Models`, shared by the app and the command-line tool.
    /// `BARG_MODELS_ROOT` points it elsewhere, to see the first-run screen without moving the models.
    public static let defaultRoot = ProcessInfo.processInfo.environment["BARG_MODELS_ROOT"].map { URL(fileURLWithPath: $0) }
        ?? URL.applicationSupportDirectory.appending(path: "Barg/Models")

    public let model: ReadingModel
    public let root: URL

    public init(model: ReadingModel = .bina, root: URL = ModelStore.defaultRoot) {
        self.model = model
        self.root = root
    }

    public var descriptor: ModelDescriptor { model.descriptor }
    var directory: URL { root.appending(path: descriptor.folder) }

    /// Checks every file against its checksum and compiles the Core ML packages if needed.
    public func status() async throws -> Status {
        let manager = FileManager.default
        guard descriptor.files.allSatisfy({ manager.fileExists(atPath: directory.appending(path: $0.path).path) }) else {
            return .missing
        }
        for file in descriptor.files where try Self.sha256(of: directory.appending(path: file.path)) != file.sha256 {
            return .damaged
        }
        try await compile(in: directory)
        return .ready(InstalledModels(model: model, directory: directory))
    }

    /// Downloads every file into a staging folder, checks it, compiles the packages, then moves the
    /// result into place. `progress` gets the fraction of bytes downloaded.
    public func install(progress: @escaping @Sendable (Double) -> Void) async throws -> InstalledModels {
        let base = descriptor.downloadBase
        let staging = root.appending(path: ".download-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: staging) }
        var done = 0
        for file in descriptor.files {
            let (bytes, response) = try await URLSession.shared.bytes(from: base.appending(path: file.path))
            let code = (response as? HTTPURLResponse)?.statusCode ?? 0
            guard code == 200 else { throw Failure.http(file.path, code) }
            var data = Data(capacity: file.size)
            var hasher = SHA256()
            var chunk = [UInt8]()
            chunk.reserveCapacity(1 << 16)
            for try await byte in bytes {
                chunk.append(byte)
                if chunk.count == 1 << 16 {
                    data.append(contentsOf: chunk); hasher.update(data: chunk); chunk.removeAll(keepingCapacity: true)
                    progress(Double(done + data.count) / Double(descriptor.downloadSize))
                }
            }
            data.append(contentsOf: chunk); hasher.update(data: chunk)
            guard Self.hex(hasher.finalize()) == file.sha256 else { throw Failure.checksum(file.path) }
            try write(data, to: staging.appending(path: file.path))
            done += file.size
            progress(Double(done) / Double(descriptor.downloadSize))
        }
        return try await finish(staging)
    }

    /// Deletes the model's downloaded files.
    public func remove() throws {
        let models = root.appending(path: String(descriptor.folder.split(separator: "/")[0]))
        if FileManager.default.fileExists(atPath: models.path) { try FileManager.default.removeItem(at: models) }
    }

    private func write(_ data: Data, to destination: URL) throws {
        try FileManager.default.createDirectory(at: destination.deletingLastPathComponent(), withIntermediateDirectories: true)
        try data.write(to: destination)
    }

    private func finish(_ staging: URL) async throws -> InstalledModels {
        let manager = FileManager.default
        try await compile(in: staging)
        if manager.fileExists(atPath: directory.path) { try manager.removeItem(at: directory) }
        try manager.createDirectory(at: directory.deletingLastPathComponent(), withIntermediateDirectories: true)
        try manager.moveItem(at: staging, to: directory)
        return InstalledModels(model: model, directory: directory)
    }

    private func compile(in directory: URL) async throws {
        let manager = FileManager.default
        for name in descriptor.packages {
            let compiled = directory.appending(path: "compiled/\(name).mlmodelc")
            guard !manager.fileExists(atPath: compiled.path) else { continue }
            let temporary = try await MLModel.compileModel(at: directory.appending(path: "\(name).mlpackage"))
            try manager.createDirectory(at: compiled.deletingLastPathComponent(), withIntermediateDirectories: true)
            try manager.moveItem(at: temporary, to: compiled)
        }
    }

    private static func sha256(of url: URL) throws -> String {
        hex(SHA256.hash(data: try Data(contentsOf: url, options: .mappedIfSafe)))
    }

    private static func hex(_ digest: SHA256.Digest) -> String {
        digest.map { String(format: "%02x", $0) }.joined()
    }
}
