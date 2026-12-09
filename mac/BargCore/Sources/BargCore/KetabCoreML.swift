import CoreML
import Foundation

/// Ketab OCR's own Core ML files (iw4p, Apache 2.0): the v9 line reader and the PaddleOCR PP-OCRv5
/// line detector. The reader's alphabet comes from `v9_alphabet.json`, as its model card says: another
/// version's alphabet would garble the text without an error.
public final class KetabCoreML: KetabRuntime, @unchecked Sendable {  // MLModel predictions are thread-safe
    /// The line widths the v9 reader accepts; a line is padded on the right to the next one.
    static let readerWidths = [128, 256, 384, 512, 768, 1024, 1280, 1600]

    public let alphabet: [Unicode.Scalar]
    public let lineHeight = 48
    private let detector: MLModel
    private let reader: MLModel

    /// `units`: the compute units for both networks. Our own conversions crashed in Metal's graph
    /// compiler on macOS 27 on the GPU, and the CPU matches ONNX exactly, so the default is the CPU.
    public init(detector detectorURL: URL, reader readerURL: URL, alphabet alphabetURL: URL, units: MLComputeUnits = .cpuOnly) throws {
        let configuration = MLModelConfiguration()
        configuration.computeUnits = units
        detector = try MLModel(contentsOf: detectorURL, configuration: configuration)
        reader = try MLModel(contentsOf: readerURL, configuration: configuration)
        alphabet = try JSONDecoder().decode([String].self, from: Data(contentsOf: alphabetURL)).map { $0.unicodeScalars.first! }
    }

    public func lineProbability(_ input: [Float], width: Int, height: Int) throws -> [Float] {
        let x = try MLMultiArray(shape: [1, 3, NSNumber(value: height), NSNumber(value: width)], dataType: .float32)
        x.withUnsafeMutableBufferPointer(ofType: Float.self) { buffer, strides in
            for c in 0..<3 {
                for y in 0..<height {
                    for i in 0..<width { buffer[c * strides[1] + y * strides[2] + i * strides[3]] = input[(c * height + y) * width + i] }
                }
            }
        }
        let output = try detector.prediction(from: MLDictionaryFeatureProvider(dictionary: ["x": x])).featureValue(for: "prob")!.multiArrayValue!
        return Self.values(output, rows: height, columns: width, rowAxis: 2, columnAxis: 3)
    }

    public func readLine(_ input: [Float], width: Int, inkWidth: Int) throws -> ReaderFrames {
        // The next width the reader accepts; the widest line (1600 + padding) is cut to 1600.
        let readerWidth = Self.readerWidths.first { $0 >= width } ?? Self.readerWidths.last!
        let image = try MLMultiArray(shape: [1, 1, NSNumber(value: lineHeight), NSNumber(value: readerWidth)], dataType: .float32)
        image.withUnsafeMutableBufferPointer(ofType: Float.self) { buffer, strides in
            for y in 0..<lineHeight {
                for i in 0..<readerWidth { buffer[y * strides[2] + i * strides[3]] = i < width ? input[y * width + i] : 0 }
            }
        }
        // The line's own width, as the prototype gives the ONNX reader: the reader ignores the padding
        // after it (the 16 blank columns and the zeros up to the fixed width).
        let widths = try MLMultiArray(shape: [1], dataType: .float32)
        widths[0] = NSNumber(value: Float(min(inkWidth, readerWidth)))
        let output = try reader.prediction(from: MLDictionaryFeatureProvider(dictionary: ["image": image, "widths": widths]))
            .featureValue(for: "logprobs")!.multiArrayValue!
        // Only the frames over the line, as the ONNX reader's lengths.
        let frames = min((inkWidth + 3) / 4, output.shape[1].intValue), classes = output.shape[2].intValue
        return ReaderFrames(frames: frames, classes: classes,
                            values: Self.values(output, rows: frames, columns: classes, rowAxis: 1, columnAxis: 2))
    }

    /// A 2-D slice of a Core ML output as row-major floats, whatever its element type.
    private static func values(_ array: MLMultiArray, rows: Int, columns: Int, rowAxis: Int, columnAxis: Int) -> [Float] {
        var out = [Float](repeating: 0, count: rows * columns)
        let rs = array.strides[rowAxis].intValue, cs = array.strides[columnAxis].intValue
        if array.dataType == .float16 {
            array.withUnsafeBufferPointer(ofType: Float16.self) { b in
                for r in 0..<rows { for c in 0..<columns { out[r * columns + c] = Float(b[r * rs + c * cs]) } }
            }
        } else {
            array.withUnsafeBufferPointer(ofType: Float.self) { b in
                for r in 0..<rows { for c in 0..<columns { out[r * columns + c] = b[r * rs + c * cs] } }
            }
        }
        return out
    }
}
