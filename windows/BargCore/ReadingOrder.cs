namespace BargCore;

/// Right-to-left reading order for line boxes, plus two repairs for justified Persian text.
static class ReadingOrder
{
    const double ColumnGap = 0.4;      // line heights: a wider empty gap separates columns (model card)
    const double RowTolerance = 0.55;  // line heights: centres closer than this share a row
    const double MergeGap = 4.0;       // join boxes on one row separated by less than this × line height
    const double InkGap = 0.6;         // follow ink to the left across gaps up to this × line height

    /// Columns right to left (split at gaps wider than `ColumnGap` line heights), then rows top to
    /// bottom, then boxes in a row right to left.
    public static List<Box> Order(List<Box> boxes)
    {
        if (boxes.Count <= 1) return boxes;
        double lineHeight = Statistics.Median(boxes.Select(b => b.Height));
        var columns = new List<(double Start, double End)>();
        foreach (var (start, end) in boxes.Select(b => (b.X0, b.X1)).OrderBy(c => c.X0).ThenBy(c => c.X1))
        {
            if (columns.Count > 0 && start <= columns[^1].End + ColumnGap * lineHeight)
                columns[^1] = (columns[^1].Start, Math.Max(columns[^1].End, end));
            else
                columns.Add((start, end));
        }
        if (columns.Count > 1)
        {
            return columns.OrderByDescending(c => c.Start)
                .SelectMany(c => Order(boxes.Where(b => b.X0 >= c.Start - 1 && b.X1 <= c.End + 1).ToList()))
                .ToList();
        }
        var rows = new List<(double Center, List<Box> Boxes)>();
        foreach (var box in boxes.OrderBy(b => b.CenterY))  // OrderBy is stable, as the oracle's sort is
        {
            if (rows.Count > 0 && box.CenterY - rows[^1].Center < RowTolerance * lineHeight)
            {
                var row = rows[^1].Boxes;
                row.Add(box);
                rows[^1] = (row.Sum(b => b.CenterY) / row.Count, row);
            }
            else
            {
                rows.Add((box.CenterY, [box]));
            }
        }
        return rows.SelectMany(r => r.Boxes.OrderBy(b => -b.X1)).ToList();
    }

    /// The detector sometimes cuts a justified line at a long kashida (ـــــ). Boxes are in reading
    /// order, so a cut line is two consecutive boxes on one row, the second to the left of the
    /// first: join them so the reader sees the whole line.
    public static List<Box> MergeRows(List<Box> boxes)
    {
        var output = new List<Box>();
        foreach (var b in boxes)
        {
            if (output.Count > 0)
            {
                var a = output[^1];
                double h = Math.Min(a.Height, b.Height);
                double overlap = Math.Min(a.Y1, b.Y1) - Math.Max(a.Y0, b.Y0);
                if (overlap > 0.5 * h && b.X1 <= a.X1 - h && a.X0 - b.X1 < MergeGap * h)
                {
                    output[^1] = new Box(Math.Min(a.X0, b.X0), Math.Min(a.Y0, b.Y0), a.X1, Math.Max(a.Y1, b.Y1));
                    continue;
                }
            }
            output.Add(b);
        }
        return output;
    }

    /// The detector can also stop partway along a long kashida and miss the letter at its end.
    /// Lines end on the left, so follow the ink in the middle of each line leftwards until a real gap.
    public static List<Box> ExtendLeft(List<Box> boxes, PageImage page) => boxes.Select(box =>
    {
        double h = box.Height;
        int top = (int)(box.Y0 + 0.3 * h), bottom = Math.Min(page.Height, (int)(box.Y1 - 0.3 * h) + 1);
        int right = Math.Min(page.Width, Math.Max(0, (int)box.X0));
        if (top >= bottom || right <= 0) return box;
        int x = right - 1;
        double gap = 0, last = box.X0;
        while (x >= 0 && gap <= InkGap * h)
        {
            bool ink = false;
            for (int y = top; y < bottom; y++)
            {
                if (page.Gray[y * page.Width + x] < 128) { ink = true; break; }
            }
            if (ink) { last = x; gap = 0; } else { gap += 1; }
            x--;
        }
        return last < box.X0 ? box with { X0 = Math.Max(0, last - 0.15 * h) } : box;
    }).ToList();
}
