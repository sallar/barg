import Compression
import Foundation

/// A minimal ZIP writer: what an EPUB container needs (stored or deflated entries, no extras).
struct ZipArchive {
    private var data = Data()
    private var centralDirectory = Data()
    private var count = 0

    mutating func add(_ name: String, _ contents: Data, compress: Bool = true) {
        let crc = CRC32.checksum(contents)
        let deflated = compress ? Self.deflate(contents) : nil
        let body = deflated ?? contents
        let method: UInt16 = deflated == nil ? 0 : 8
        let nameBytes = Data(name.utf8)
        let offset = UInt32(data.count)
        // 1980-01-01 00:00, as Python's ZipInfo defaults to.
        let (time, date): (UInt16, UInt16) = (0, (0 << 9) | (1 << 5) | 1)

        var local = Data()
        local.append(le32: 0x0403_4B50); local.append(le16: 20); local.append(le16: 0x0800); local.append(le16: method)
        local.append(le16: time); local.append(le16: date); local.append(le32: crc)
        local.append(le32: UInt32(body.count)); local.append(le32: UInt32(contents.count))
        local.append(le16: UInt16(nameBytes.count)); local.append(le16: 0)
        data.append(local); data.append(nameBytes); data.append(body)

        var central = Data()
        central.append(le32: 0x0201_4B50); central.append(le16: 20); central.append(le16: 20); central.append(le16: 0x0800)
        central.append(le16: method); central.append(le16: time); central.append(le16: date); central.append(le32: crc)
        central.append(le32: UInt32(body.count)); central.append(le32: UInt32(contents.count))
        central.append(le16: UInt16(nameBytes.count)); central.append(le16: 0); central.append(le16: 0)
        central.append(le16: 0); central.append(le16: 0); central.append(le32: 0); central.append(le32: offset)
        centralDirectory.append(central); centralDirectory.append(nameBytes)
        count += 1
    }

    func finished() -> Data {
        var end = Data()
        end.append(le32: 0x0605_4B50); end.append(le16: 0); end.append(le16: 0)
        end.append(le16: UInt16(count)); end.append(le16: UInt16(count))
        end.append(le32: UInt32(centralDirectory.count)); end.append(le32: UInt32(data.count)); end.append(le16: 0)
        return data + centralDirectory + end
    }

    /// Raw DEFLATE (Compression's ZLIB algorithm writes no zlib header), or nil if it doesn't shrink.
    private static func deflate(_ input: Data) -> Data? {
        guard !input.isEmpty else { return nil }
        let capacity = input.count + 1024
        var output = Data(count: capacity)
        let size = output.withUnsafeMutableBytes { out in
            input.withUnsafeBytes { src in
                compression_encode_buffer(out.bindMemory(to: UInt8.self).baseAddress!, capacity,
                                          src.bindMemory(to: UInt8.self).baseAddress!, input.count, nil, COMPRESSION_ZLIB)
            }
        }
        guard size > 0 && size < input.count else { return nil }
        return output.prefix(size)
    }
}

private enum CRC32 {
    static let table: [UInt32] = (0..<256).map { n in
        (0..<8).reduce(UInt32(n)) { c, _ in c & 1 == 1 ? 0xEDB8_8320 ^ (c >> 1) : c >> 1 }
    }

    static func checksum(_ data: Data) -> UInt32 {
        ~data.reduce(~UInt32(0)) { table[Int(($0 ^ UInt32($1)) & 0xFF)] ^ ($0 >> 8) }
    }
}

private extension Data {
    mutating func append(le16 value: UInt16) { Swift.withUnsafeBytes(of: value.littleEndian) { append(contentsOf: $0) } }
    mutating func append(le32 value: UInt32) { Swift.withUnsafeBytes(of: value.littleEndian) { append(contentsOf: $0) } }
}
