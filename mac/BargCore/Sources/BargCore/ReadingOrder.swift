import Foundation

/// Right-to-left reading order for line boxes, plus two repairs for justified Persian text.
enum ReadingOrder {
    static let columnGap = 0.4       // line heights: a wider empty gap separates columns (model card)
    static let rowTolerance = 0.55   // line heights: centres closer than this share a row
    static let mergeGap = 4.0        // join boxes on one row separated by less than this × line height
    static let inkGap = 0.6          // follow ink to the left across gaps up to this × line height

    /// Columns right to left (split at gaps wider than `columnGap` line heights), then rows top to
    /// bottom, then boxes in a row right to left.
    static func order(_ boxes: [Box]) -> [Box] {
        guard boxes.count > 1 else { return boxes }
        let lineHeight = median(boxes.map(\.height))
        var columns: [(start: Double, end: Double)] = []
        for (start, end) in boxes.map({ ($0.x0, $0.x1) }).sorted(by: { $0 < $1 }) {
            if let last = columns.last, start <= last.end + columnGap * lineHeight {
                columns[columns.count - 1].end = max(last.end, end)
            } else {
                columns.append((start, end))
            }
        }
        if columns.count > 1 {
            return columns.sorted { $0.start > $1.start }.flatMap { column in
                order(boxes.filter { $0.x0 >= column.start - 1 && $0.x1 <= column.end + 1 })
            }
        }
        var rows: [(center: Double, boxes: [Box])] = []
        for box in stableSorted(boxes, by: \.centerY) {
            if let last = rows.last, box.centerY - last.center < rowTolerance * lineHeight {
                rows[rows.count - 1].boxes.append(box)
                let row = rows[rows.count - 1].boxes
                rows[rows.count - 1].center = row.map(\.centerY).reduce(0, +) / Double(row.count)
            } else {
                rows.append((box.centerY, [box]))
            }
        }
        return rows.flatMap { stableSorted($0.boxes, by: { -$0.x1 }) }
    }

    /// The detector sometimes cuts a justified line at a long kashida (ـــــ). Boxes are in reading
    /// order, so a cut line is two consecutive boxes on one row, the second to the left of the
    /// first: join them so the reader sees the whole line.
    static func mergeRows(_ boxes: [Box]) -> [Box] {
        var out: [Box] = []
        for b in boxes {
            if let a = out.last {
                let h = min(a.height, b.height)
                let overlap = min(a.y1, b.y1) - max(a.y0, b.y0)
                if overlap > 0.5 * h && b.x1 <= a.x1 - h && a.x0 - b.x1 < mergeGap * h {
                    out[out.count - 1] = Box(min(a.x0, b.x0), min(a.y0, b.y0), a.x1, max(a.y1, b.y1))
                    continue
                }
            }
            out.append(b)
        }
        return out
    }

    /// The detector can also stop partway along a long kashida and miss the letter at its end.
    /// Lines end on the left, so follow the ink in the middle of each line leftwards until a real gap.
    static func extendLeft(_ boxes: [Box], page: PageImage) -> [Box] {
        boxes.map { box in
            let h = box.height
            let top = Int(box.y0 + 0.3 * h), bottom = min(page.height, Int(box.y1 - 0.3 * h) + 1)
            let right = min(page.width, max(0, Int(box.x0)))
            guard top < bottom, right > 0 else { return box }
            var x = right - 1, gap = 0.0, last = box.x0
            while x >= 0 && gap <= inkGap * h {
                var ink = false
                for y in top..<bottom where page.gray[y * page.width + x] < 128 { ink = true; break }
                if ink { last = Double(x); gap = 0 } else { gap += 1 }
                x -= 1
            }
            guard last < box.x0 else { return box }
            return Box(max(0, last - 0.15 * h), box.y0, box.x1, box.y1)
        }
    }

    private static func stableSorted(_ boxes: [Box], by key: (Box) -> Double) -> [Box] {
        boxes.enumerated().sorted { key($0.element) != key($1.element) ? key($0.element) < key($1.element) : $0.offset < $1.offset }
            .map(\.element)
    }
}

/// The median as NumPy and Python's `statistics` define it: the mean of the middle two for an even count.
func median(_ values: [Double]) -> Double {
    let s = values.sorted(), n = s.count
    guard n > 0 else { return 0 }
    return n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2
}
