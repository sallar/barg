import CoreGraphics
import Foundation
import ImageIO
import UniformTypeIdentifiers

/// A rendered PDF page: interleaved 8-bit RGB plus its luma, the two views the OCR needs.
public struct PageImage: Sendable {
    public let width: Int
    public let height: Int
    let rgb: [UInt8]
    /// ITU-R 601 luma, rounded as Pillow's "L" conversion does.
    let gray: [UInt8]

    init(width: Int, height: Int, rgb: [UInt8], gray: [UInt8]) {
        (self.width, self.height, self.rgb, self.gray) = (width, height, rgb, gray)
    }

    init(width: Int, height: Int, rgb: [UInt8]) {
        self.width = width
        self.height = height
        self.rgb = rgb
        var gray = [UInt8](repeating: 0, count: width * height)
        for i in 0..<(width * height) {
            let r = UInt32(rgb[3 * i]), g = UInt32(rgb[3 * i + 1]), b = UInt32(rgb[3 * i + 2])
            gray[i] = UInt8((r * 19595 + g * 38470 + b * 7471 + 0x8000) >> 16)
        }
        self.gray = gray
    }
}

public enum PDFError: LocalizedError {
    case unreadable(URL)
    case encrypted(URL)
    case empty(URL)
    case changed(URL)  // since it was converted

    public var errorDescription: String? {
        switch self {
        case .unreadable(let url): "“\(url.lastPathComponent)” isn’t a PDF that can be opened."
        case .encrypted(let url): "“\(url.lastPathComponent)” is password-protected."
        case .empty(let url): "“\(url.lastPathComponent)” has no pages."
        case .changed(let url): "“\(url.lastPathComponent)” has changed since it was converted. Convert it again first."
        }
    }
}

/// A PDF opened for page rendering. CGPDFDocument is not documented as thread-safe,
/// so one instance renders one page at a time.
public final class PDFSource {
    private let document: CGPDFDocument
    public let pageCount: Int

    public init(url: URL) throws {
        guard let document = CGPDFDocument(url as CFURL) else { throw PDFError.unreadable(url) }
        guard document.isUnlocked else { throw PDFError.encrypted(url) }
        guard document.numberOfPages > 0 else { throw PDFError.empty(url) }
        self.document = document
        self.pageCount = document.numberOfPages
    }

    /// Renders page `index` (0-based) on white at `dpi`, honouring the page's rotation.
    public func render(page index: Int, dpi: Double) -> PageImage {
        let page = document.page(at: index + 1)!
        let box = page.getBoxRect(.cropBox)
        let rotation = ((Int(page.rotationAngle) % 360) + 360) % 360
        let scale = dpi / 72
        let (pw, ph) = rotation % 180 == 0 ? (box.width, box.height) : (box.height, box.width)
        // Sized up to whole pixels at the exact scale, as PDFium renders for the prototype.
        let width = max(1, Int((pw * scale).rounded(.up))), height = max(1, Int((ph * scale).rounded(.up)))

        let context = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: 0,
                                space: CGColorSpaceCreateDeviceRGB(),
                                bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)!
        context.setFillColor(CGColor(gray: 1, alpha: 1))
        context.fill(CGRect(x: 0, y: 0, width: width, height: height))
        context.interpolationQuality = .high
        context.translateBy(x: 0, y: CGFloat(height) - ph * scale)  // any extra pixel row goes at the bottom
        context.scaleBy(x: scale, y: scale)
        // Rotate the page box into an upright pw × ph frame (PDF rotation is clockwise).
        switch rotation {
        case 90: context.translateBy(x: 0, y: ph); context.rotate(by: -.pi / 2)
        case 180: context.translateBy(x: pw, y: ph); context.rotate(by: .pi)
        case 270: context.translateBy(x: pw, y: 0); context.rotate(by: .pi / 2)
        default: break
        }
        context.translateBy(x: -box.minX, y: -box.minY)
        context.clip(to: box)
        context.drawPDFPage(page)

        let stride = context.bytesPerRow
        let pixels = context.data!.assumingMemoryBound(to: UInt8.self)
        var rgb = [UInt8](repeating: 0, count: width * height * 3)
        for y in 0..<height {
            for x in 0..<width {
                let s = y * stride + 4 * x, d = 3 * (y * width + x)
                rgb[d] = pixels[s]; rgb[d + 1] = pixels[s + 1]; rgb[d + 2] = pixels[s + 2]
            }
        }
        return PageImage(width: width, height: height, rgb: rgb)
    }

    /// Page `index` as PNG data, for the book cover.
    public func png(page index: Int, dpi: Double) -> Data {
        let image = render(page: index, dpi: dpi)
        let provider = CGDataProvider(data: Data(image.rgb) as CFData)!
        let cgImage = CGImage(width: image.width, height: image.height, bitsPerComponent: 8, bitsPerPixel: 24,
                              bytesPerRow: 3 * image.width, space: CGColorSpaceCreateDeviceRGB(),
                              bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.none.rawValue),
                              provider: provider, decode: nil, shouldInterpolate: false, intent: .defaultIntent)!
        let data = NSMutableData()
        let destination = CGImageDestinationCreateWithData(data, UTType.png.identifier as CFString, 1, nil)!
        CGImageDestinationAddImage(destination, cgImage, nil)
        CGImageDestinationFinalize(destination)
        return data as Data
    }
}

extension PageImage {
    /// An image file as a page (the CLI uses this to compare with the Python pipeline on identical pixels).
    public init(contentsOf url: URL) throws {
        guard let source = CGImageSourceCreateWithURL(url as CFURL, nil),
              let image = CGImageSourceCreateImageAtIndex(source, 0, nil) else { throw PDFError.unreadable(url) }
        let width = image.width, height = image.height
        let context = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: 4 * width,
                                space: CGColorSpaceCreateDeviceRGB(),
                                bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)!
        context.draw(image, in: CGRect(x: 0, y: 0, width: width, height: height))
        let pixels = context.data!.assumingMemoryBound(to: UInt8.self)
        var rgb = [UInt8](repeating: 0, count: width * height * 3)
        for i in 0..<(width * height) {
            rgb[3 * i] = pixels[4 * i]; rgb[3 * i + 1] = pixels[4 * i + 1]; rgb[3 * i + 2] = pixels[4 * i + 2]
        }
        self.init(width: width, height: height, rgb: rgb)
    }
}
