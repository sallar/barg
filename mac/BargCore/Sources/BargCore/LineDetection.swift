import Foundation

/// An axis-aligned line box in pixels of the rendered page. Encoded as `[x0, y0, x1, y1]`,
/// the prototype's JSON shape.
public struct Box: Sendable, Equatable, Codable {
    public var x0, y0, x1, y1: Double

    public init(_ x0: Double, _ y0: Double, _ x1: Double, _ y1: Double) {
        (self.x0, self.y0, self.x1, self.y1) = (x0, y0, x1, y1)
    }

    var width: Double { x1 - x0 }
    var height: Double { y1 - y0 }
    var centerY: Double { (y0 + y1) / 2 }

    public init(from decoder: Decoder) throws {
        var c = try decoder.unkeyedContainer()
        self.init(try c.decode(Double.self), try c.decode(Double.self), try c.decode(Double.self), try c.decode(Double.self))
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.unkeyedContainer()
        try c.encode(x0); try c.encode(y0); try c.encode(x1); try c.encode(y1)
    }
}

/// The two line detectors and their settings from the model card: probability threshold,
/// and how much taller than its kernel a text line is.
enum Detector: CaseIterable, Sendable {
    case main, print

    var threshold: Float { self == .main ? 0.3 : 0.2 }
    var heightFactor: Double { self == .main ? 1.6 : 1.9 }
}

enum LineDetection {
    static let longSide = 1024.0
    static let widthFactor = 0.6  // line heights added to the kernel's width
    static let minimumArea = 4

    /// Detector input size: the page scaled to a long side of at most 1024 px, both sides multiples of 32.
    static func inputSize(width: Int, height: Int) -> (width: Int, height: Int) {
        let scale = min(1, longSide / Double(max(width, height)))
        func snap(_ v: Int) -> Int { max(32, Int((Double(v) * scale / 32).rounded(.toNearestOrEven)) * 32) }
        return (snap(width), snap(height))
    }

    /// Line boxes from a detector's probability map (`mapWidth` × `mapHeight`, row-major),
    /// scaled to a page of `pageWidth` × `pageHeight`.
    static func boxes(probability: [Float], mapWidth: Int, mapHeight: Int, detector: Detector,
                      pageWidth: Int, pageHeight: Int) -> [Box] {
        let fx = Double(pageWidth) / Double(mapWidth), fy = Double(pageHeight) / Double(mapHeight)
        let ow = Double(pageWidth), oh = Double(pageHeight)
        var boxes: [Box] = []
        for points in components(of: probability.map { $0 > detector.threshold }, width: mapWidth, height: mapHeight)
        where points.count >= minimumArea {
            let rect = MinimumAreaRectangle(points: points)
            let lineHeight = rect.thickness * detector.heightFactor
            let lineWidth = rect.length + widthFactor * lineHeight
            let box = Box(max(0, (rect.centerX - lineWidth / 2) * fx), max(0, (rect.centerY - lineHeight / 2) * fy),
                          min(ow, (rect.centerX + lineWidth / 2) * fx), min(oh, (rect.centerY + lineHeight / 2) * fy))
            if box.width >= 2 && box.height >= 2 { boxes.append(box) }
        }
        return boxes
    }

    /// 8-connected components of a mask, each as its pixel coordinates, in raster order of first pixel.
    static func components(of mask: [Bool], width: Int, height: Int) -> [[(x: Int, y: Int)]] {
        var label = [Int32](repeating: -1, count: mask.count)
        var result: [[(x: Int, y: Int)]] = []
        var stack: [Int] = []
        for start in mask.indices where mask[start] && label[start] < 0 {
            let id = Int32(result.count)
            var points: [(x: Int, y: Int)] = []
            label[start] = id
            stack.append(start)
            while let p = stack.popLast() {
                let x = p % width, y = p / width
                points.append((x, y))
                for dy in -1...1 {
                    let ny = y + dy
                    guard ny >= 0 && ny < height else { continue }
                    for dx in -1...1 {
                        let nx = x + dx
                        guard nx >= 0 && nx < width else { continue }
                        let q = ny * width + nx
                        if mask[q] && label[q] < 0 { label[q] = id; stack.append(q) }
                    }
                }
            }
            result.append(points)
        }
        return result
    }
}

/// The smallest rotated rectangle around a set of points (rotating calipers over the convex hull),
/// described as a text line: `length` along its more horizontal side, `thickness` across it.
struct MinimumAreaRectangle {
    private(set) var centerX = 0.0, centerY = 0.0, length = 0.0, thickness = 0.0
    /// The rectangle as found: unit direction of one side, and the side lengths along and across it.
    private(set) var axis = (x: 1.0, y: 0.0), alongAxis = 0.0, acrossAxis = 0.0

    /// The corners of this rectangle grown (or shrunk) by `grow` on every side.
    func corners(growingBy grow: Double = 0) -> [(x: Double, y: Double)] {
        let a = alongAxis / 2 + grow, b = acrossAxis / 2 + grow
        return [(-a, -b), (a, -b), (a, b), (-a, b)].map { u, v in
            (centerX + u * axis.x - v * axis.y, centerY + u * axis.y + v * axis.x)
        }
    }

    init(points: [(x: Int, y: Int)]) {
        let hull = Self.convexHull(points)
        guard hull.count > 1 else {
            (centerX, centerY) = (Double(hull[0].x), Double(hull[0].y))
            return
        }
        var bestArea = Double.infinity
        for i in hull.indices {
            let a = hull[i], b = hull[(i + 1) % hull.count]
            let dx = b.x - a.x, dy = b.y - a.y, norm = (dx * dx + dy * dy).squareRoot()
            guard norm > 0 else { continue }
            let (ux, uy) = (dx / norm, dy / norm)  // along the edge
            var (minU, maxU, minV, maxV) = (Double.infinity, -Double.infinity, Double.infinity, -Double.infinity)
            for p in hull {
                let u = p.x * ux + p.y * uy, v = -p.x * uy + p.y * ux
                (minU, maxU, minV, maxV) = (min(minU, u), max(maxU, u), min(minV, v), max(maxV, v))
            }
            let area = (maxU - minU) * (maxV - minV)
            guard area < bestArea - 1e-9 else { continue }
            bestArea = area
            let (cu, cv) = ((minU + maxU) / 2, (minV + maxV) / 2)
            centerX = cu * ux - cv * uy
            centerY = cu * uy + cv * ux
            let alongEdge = maxU - minU, acrossEdge = maxV - minV
            (axis, alongAxis, acrossAxis) = ((ux, uy), alongEdge, acrossEdge)
            // The edge direction closer to horizontal gives the line's length.
            (length, thickness) = abs(ux) >= abs(uy) ? (alongEdge, acrossEdge) : (acrossEdge, alongEdge)
        }
    }

    /// Andrew's monotone chain; collinear points are dropped.
    private static func convexHull(_ points: [(x: Int, y: Int)]) -> [(x: Double, y: Double)] {
        let sorted = points.sorted { $0.x != $1.x ? $0.x < $1.x : $0.y < $1.y }
        func cross(_ o: (x: Int, y: Int), _ a: (x: Int, y: Int), _ b: (x: Int, y: Int)) -> Int {
            (a.x - o.x) * (b.y - o.y) - (a.y - o.y) * (b.x - o.x)
        }
        var lower: [(x: Int, y: Int)] = [], upper: [(x: Int, y: Int)] = []
        for p in sorted {
            while lower.count >= 2 && cross(lower[lower.count - 2], lower[lower.count - 1], p) <= 0 { lower.removeLast() }
            lower.append(p)
        }
        for p in sorted.reversed() {
            while upper.count >= 2 && cross(upper[upper.count - 2], upper[upper.count - 1], p) <= 0 { upper.removeLast() }
            upper.append(p)
        }
        var hull = Array(lower.dropLast()) + Array(upper.dropLast())
        if hull.isEmpty { hull = [sorted[0]] }
        return hull.map { (Double($0.x), Double($0.y)) }
    }
}
