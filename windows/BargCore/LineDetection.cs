using System.Text.Json;
using System.Text.Json.Serialization;

namespace BargCore;

/// An axis-aligned line box in pixels of the rendered page. Encoded as `[x0, y0, x1, y1]`,
/// the prototype's JSON shape.
[JsonConverter(typeof(BoxConverter))]
public readonly record struct Box(double X0, double Y0, double X1, double Y1)
{
    public double Width => X1 - X0;
    public double Height => Y1 - Y0;
    public double CenterY => (Y0 + Y1) / 2;
}

sealed class BoxConverter : JsonConverter<Box>
{
    public override Box Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        var v = JsonSerializer.Deserialize<double[]>(ref reader, options)!;
        return new Box(v[0], v[1], v[2], v[3]);
    }

    public override void Write(Utf8JsonWriter writer, Box box, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(box.X0); writer.WriteNumberValue(box.Y0);
        writer.WriteNumberValue(box.X1); writer.WriteNumberValue(box.Y1);
        writer.WriteEndArray();
    }
}

/// The two line detectors and their settings from the model card: probability threshold,
/// and how much taller than its kernel a text line is.
enum Detector { Main, Print }

static class DetectorSettings
{
    public static float Threshold(this Detector d) => d == Detector.Main ? 0.3f : 0.2f;
    public static double HeightFactor(this Detector d) => d == Detector.Main ? 1.6 : 1.9;
}

static class LineDetection
{
    const double LongSide = 1024;
    const double WidthFactor = 0.6;  // line heights added to the kernel's width
    const int MinimumArea = 4;

    /// Detector input size: the page scaled to a long side of at most 1024 px, both sides multiples of 32.
    public static (int Width, int Height) InputSize(int width, int height)
    {
        double scale = Math.Min(1, LongSide / Math.Max(width, height));
        int Snap(int v) => Math.Max(32, (int)Math.Round(v * scale / 32, MidpointRounding.ToEven) * 32);
        return (Snap(width), Snap(height));
    }

    /// Line boxes from a detector's probability map (`mapWidth` × `mapHeight`, row-major),
    /// scaled to a page of `pageWidth` × `pageHeight`.
    public static List<Box> Boxes(ReadOnlySpan<float> probability, int mapWidth, int mapHeight, Detector detector,
                                  int pageWidth, int pageHeight)
    {
        double fx = (double)pageWidth / mapWidth, fy = (double)pageHeight / mapHeight;
        double ow = pageWidth, oh = pageHeight;
        var mask = new bool[probability.Length];
        float threshold = detector.Threshold();
        for (int i = 0; i < mask.Length; i++) mask[i] = probability[i] > threshold;
        var boxes = new List<Box>();
        foreach (var points in Components(mask, mapWidth, mapHeight))
        {
            if (points.Count < MinimumArea) continue;
            var rect = new MinimumAreaRectangle(points);
            double lineHeight = rect.Thickness * detector.HeightFactor();
            double lineWidth = rect.Length + WidthFactor * lineHeight;
            var box = new Box(Math.Max(0, (rect.CenterX - lineWidth / 2) * fx), Math.Max(0, (rect.CenterY - lineHeight / 2) * fy),
                              Math.Min(ow, (rect.CenterX + lineWidth / 2) * fx), Math.Min(oh, (rect.CenterY + lineHeight / 2) * fy));
            if (box.Width >= 2 && box.Height >= 2) boxes.Add(box);
        }
        return boxes;
    }

    /// 8-connected components of a mask, each as its pixel coordinates, in raster order of first pixel.
    public static List<List<(int X, int Y)>> Components(bool[] mask, int width, int height)
    {
        var label = new int[mask.Length];
        Array.Fill(label, -1);
        var result = new List<List<(int X, int Y)>>();
        var stack = new Stack<int>();
        for (int start = 0; start < mask.Length; start++)
        {
            if (!mask[start] || label[start] >= 0) continue;
            int id = result.Count;
            var points = new List<(int X, int Y)>();
            label[start] = id;
            stack.Push(start);
            while (stack.TryPop(out int p))
            {
                int x = p % width, y = p / width;
                points.Add((x, y));
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = y + dy;
                    if (ny < 0 || ny >= height) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx;
                        if (nx < 0 || nx >= width) continue;
                        int q = ny * width + nx;
                        if (mask[q] && label[q] < 0) { label[q] = id; stack.Push(q); }
                    }
                }
            }
            result.Add(points);
        }
        return result;
    }
}

/// The smallest rotated rectangle around a set of points (rotating calipers over the convex hull),
/// described as a text line: `Length` along its more horizontal side, `Thickness` across it.
readonly struct MinimumAreaRectangle
{
    public double CenterX { get; }
    public double CenterY { get; }
    public double Length { get; }
    public double Thickness { get; }
    /// Unit vector along `Length`.
    public double AxisX { get; }
    public double AxisY { get; }

    public MinimumAreaRectangle(List<(int X, int Y)> points)
    {
        var hull = ConvexHull(points);
        if (hull.Count <= 1)
        {
            (CenterX, CenterY) = hull[0];
            return;
        }
        double bestArea = double.PositiveInfinity;
        for (int i = 0; i < hull.Count; i++)
        {
            var (ax, ay) = hull[i];
            var (bx, by) = hull[(i + 1) % hull.Count];
            double dx = bx - ax, dy = by - ay, norm = Math.Sqrt(dx * dx + dy * dy);
            if (norm <= 0) continue;
            double ux = dx / norm, uy = dy / norm;  // along the edge
            double minU = double.PositiveInfinity, maxU = double.NegativeInfinity, minV = double.PositiveInfinity, maxV = double.NegativeInfinity;
            foreach (var (px, py) in hull)
            {
                double u = px * ux + py * uy, v = -px * uy + py * ux;
                (minU, maxU, minV, maxV) = (Math.Min(minU, u), Math.Max(maxU, u), Math.Min(minV, v), Math.Max(maxV, v));
            }
            double area = (maxU - minU) * (maxV - minV);
            if (!(area < bestArea - 1e-9)) continue;
            bestArea = area;
            double cu = (minU + maxU) / 2, cv = (minV + maxV) / 2;
            CenterX = cu * ux - cv * uy;
            CenterY = cu * uy + cv * ux;
            double alongEdge = maxU - minU, acrossEdge = maxV - minV;
            // The edge direction closer to horizontal gives the line's length.
            (Length, Thickness) = Math.Abs(ux) >= Math.Abs(uy) ? (alongEdge, acrossEdge) : (acrossEdge, alongEdge);
            (AxisX, AxisY) = Math.Abs(ux) >= Math.Abs(uy) ? (ux, uy) : (-uy, ux);
        }
    }

    /// The corners of a rectangle with this centre and direction, `length` along the axis and
    /// `thickness` across it (OpenCV's `boxPoints`, in another order).
    public (double X, double Y)[] Corners(double length, double thickness)
    {
        double lx = AxisX * length / 2, ly = AxisY * length / 2, tx = -AxisY * thickness / 2, ty = AxisX * thickness / 2;
        return [(CenterX - lx - tx, CenterY - ly - ty), (CenterX + lx - tx, CenterY + ly - ty),
                (CenterX + lx + tx, CenterY + ly + ty), (CenterX - lx + tx, CenterY - ly + ty)];
    }

    /// Andrew's monotone chain; collinear points are dropped.
    static List<(double X, double Y)> ConvexHull(List<(int X, int Y)> points)
    {
        var sorted = points.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        static long Cross((int X, int Y) o, (int X, int Y) a, (int X, int Y) b) => (long)(a.X - o.X) * (b.Y - o.Y) - (long)(a.Y - o.Y) * (b.X - o.X);
        var lower = new List<(int X, int Y)>();
        var upper = new List<(int X, int Y)>();
        foreach (var p in sorted)
        {
            while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 0) lower.RemoveAt(lower.Count - 1);
            lower.Add(p);
        }
        for (int i = sorted.Count - 1; i >= 0; i--)
        {
            var p = sorted[i];
            while (upper.Count >= 2 && Cross(upper[^2], upper[^1], p) <= 0) upper.RemoveAt(upper.Count - 1);
            upper.Add(p);
        }
        var hull = lower.Take(lower.Count - 1).Concat(upper.Take(upper.Count - 1)).ToList();
        if (hull.Count == 0) hull = [sorted[0]];
        return hull.Select(p => ((double)p.X, (double)p.Y)).ToList();
    }
}
