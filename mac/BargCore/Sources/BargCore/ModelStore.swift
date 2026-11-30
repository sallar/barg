import CoreML
import CryptoKit
import Foundation

/// The OCR model's files on disk, verified and compiled for Core ML.
public struct InstalledModels: Sendable {
    let directory: URL

    var vocabulary: URL { directory.appending(path: "vocab.json") }
    var reader: URL { directory.appending(path: "compiled/reader.fp16.mlmodelc") }

    func detector(_ detector: Detector) -> URL {
        directory.appending(path: detector == .main ? "compiled/det_main.fp16.mlmodelc" : "compiled/det_print.fp16.mlmodelc")
    }
}

/// Downloads Bina 0.4 Microscopy (Core ML) from its author's Hugging Face repository, pinned to one
/// commit, and checks every file against its SHA-256. Weights are never bundled with the app: the
/// model is CC BY-NC 4.0, and the user accepts that licence before calling `install`.
/// Only Core ML packages and the vocabulary are fetched: no Python code, no pickles.
public struct ModelStore: Sendable {
    public static let name = "Bina 0.4 Microscopy (Core ML)"
    public static let author = "Reza2kn"
    public static let repository = "Reza2kn/Bina-0.4-Microscopy-CoreML"
    public static let revision = "8ec2dce662531a496521c9a200517a951732ac20"
    public static let licenseName = "CC BY-NC 4.0"
    public static let licenseURL = URL(string: "https://creativecommons.org/licenses/by-nc/4.0/")!
    public static let modelURL = URL(string: "https://huggingface.co/\(repository)/tree/\(revision)")!

    struct File {
        let path: String
        let size: Int
        let sha256: String
    }

    static let files: [File] = [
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
    ]
    static let packages = ["det_main.fp16", "det_print.fp16", "reader.fp16"]

    public static var downloadSize: Int { files.reduce(0) { $0 + $1.size } }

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
    public static let defaultRoot = URL.applicationSupportDirectory.appending(path: "Barg/Models")

    public let root: URL

    public init(root: URL = ModelStore.defaultRoot) {
        self.root = root
    }

    var directory: URL { root.appending(path: "Bina-0.4-Microscopy-CoreML/\(Self.revision.prefix(7))") }

    /// Checks every file against its checksum and compiles the Core ML packages if needed.
    public func status() async throws -> Status {
        let manager = FileManager.default
        guard Self.files.allSatisfy({ manager.fileExists(atPath: directory.appending(path: $0.path).path) }) else {
            return .missing
        }
        for file in Self.files where try Self.sha256(of: directory.appending(path: file.path)) != file.sha256 {
            return .damaged
        }
        try await compile(in: directory)
        return .ready(InstalledModels(directory: directory))
    }

    /// Downloads every file into a staging folder, checks it, compiles the packages, then moves the
    /// result into place. `progress` gets the fraction of bytes downloaded.
    public func install(progress: @escaping @Sendable (Double) -> Void) async throws -> InstalledModels {
        let manager = FileManager.default
        let staging = root.appending(path: ".download-\(UUID().uuidString)")
        defer { try? manager.removeItem(at: staging) }
        var done = 0
        for file in Self.files {
            let url = URL(string: "https://huggingface.co/\(Self.repository)/resolve/\(Self.revision)/\(file.path)")!
            let (bytes, response) = try await URLSession.shared.bytes(from: url)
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
                    progress(Double(done + data.count) / Double(Self.downloadSize))
                }
            }
            data.append(contentsOf: chunk); hasher.update(data: chunk)
            guard Self.hex(hasher.finalize()) == file.sha256 else { throw Failure.checksum(file.path) }
            let destination = staging.appending(path: file.path)
            try manager.createDirectory(at: destination.deletingLastPathComponent(), withIntermediateDirectories: true)
            try data.write(to: destination)
            done += file.size
            progress(Double(done) / Double(Self.downloadSize))
        }
        try await compile(in: staging)
        if manager.fileExists(atPath: directory.path) { try manager.removeItem(at: directory) }
        try manager.createDirectory(at: directory.deletingLastPathComponent(), withIntermediateDirectories: true)
        try manager.moveItem(at: staging, to: directory)
        return InstalledModels(directory: directory)
    }

    /// Deletes every downloaded model file.
    public func remove() throws {
        let models = root.appending(path: "Bina-0.4-Microscopy-CoreML")
        if FileManager.default.fileExists(atPath: models.path) { try FileManager.default.removeItem(at: models) }
    }

    private func compile(in directory: URL) async throws {
        let manager = FileManager.default
        for name in Self.packages {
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
