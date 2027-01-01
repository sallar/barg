// Adapted from Ketab OCR (https://github.com/iw4p/ketab-ocr, © 2026 iw4p, Apache License 2.0; full
// text in licenses/Apache-2.0.txt): book/text_lines.py, book/analyze.py (line_crop) and ocr.py, by way
// of pdf2epub/ketab.py. Modified: ported to C#; DBNet's unclip grows the minimum-area rectangle by the
// same distance on every side instead of offsetting a polygon. See NOTICE.md.

using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;

namespace BargCore;

/// Ketab OCR's line reader (port of `pdf2epub/ketab.py`, which adapts Ketab OCR's own pre- and
/// post-processing, © 2026 iw4p, Apache-2.0): 48-pixel-high line images, one line per run,
/// greedy CTC, then the as-printed reading order. Also scores candidate texts for the spelling check.
sealed class KetabReader : ISpellingReader
{
    const int MaxWidth = 1600;  // longer lines are squeezed to this width
    const int PadRight = 16;    // blank columns after each line, as the model saw in training
    const double CropX = 0.3, CropY = 0.0;  // margins around a line box, in line heights; none below (or above, unless asked)
    const double MarkSlack = 0.3;           // digits within this × line height of a mark belong to it
    static readonly HashSet<int> Digits = [.. Scalars.Of("۰۱۲۳۴۵۶۷۸۹0123456789")];

    readonly InferenceSession session;
    readonly int[] alphabet;
    readonly Dictionary<int, int> ids = [];
    readonly List<(int From, int To)> folds = [];
    readonly int lineHeight;

    /// Symbols of the reader that aren't text here, and what they count as: the marker it writes
    /// before a raised note number is nothing (notes are placed by where the number is), and the «ي»
    /// it writes for a final ye printed with two dots is the Persian «ی», as everywhere else in the book.
    static readonly (int Symbol, int? As)[] Folds = [(0xE0F1, null), ('ي', 'ی')];

    public KetabReader(InferenceSession session)
    {
        this.session = session;
        var metadata = session.ModelMetadata.CustomMetadataMap;
        alphabet = JsonSerializer.Deserialize<string[]>(metadata["alphabet"])!.Select(c => Scalars.Of(c)[0]).ToArray();
        for (int i = 0; i < alphabet.Length; i++) ids[alphabet[i]] = i + 1;  // as a Python dict comprehension: a later duplicate wins
        foreach (var (symbol, target) in Folds)
            if (ids.TryGetValue(symbol, out int from)) folds.Add((from, target is int c ? ids[c] : 0));  // 0: CTC's blank
        lineHeight = metadata.TryGetValue("line_height", out var h) ? int.Parse(h, System.Globalization.CultureInfo.InvariantCulture) : 48;
    }

    /// A line's logical text, as printed, and its confidence (the mean peak probability per letter).
    public (string Text, double Confidence) Recognize(PageImage page, Box box)
    {
        var frames = Read(page, box);
        var chars = new List<int>();
        var confidence = new List<double>();
        int previous = 0;
        for (int t = 0; t < frames.Count; t++)
        {
            var (k, value) = frames.Best(t);
            double p = MathF.Exp(value);
            if (k != 0 && k != previous)
            {
                chars.Add(alphabet[k - 1]);
                confidence.Add(p);
            }
            else if (k != 0)
            {
                confidence[^1] = Math.Max(confidence[^1], p);
            }
            previous = k;
        }
        return (Logical(chars), confidence.Count == 0 ? 0 : confidence.Average());
    }

    public LineReader.Frames Read(PageImage page, Box box) => LogProbabilities(Input(page, box, top: 0));

    /// log P(text | line image), with `text` in logical order.
    public double Score(LineReader.Frames frames, int[] text)
    {
        var labels = new List<int>();
        foreach (var s in Bidi.VisualLabel(text))  // the reader emits characters left to right, as displayed
        {
            if (!ids.TryGetValue(s, out int id)) return double.NegativeInfinity;
            labels.Add(id);
        }
        return Ctc.LogProbability(frames, labels);
    }

    /// The digits printed at each raised mark ("" where there are none). The line is read again with
    /// a margin of `top` line heights above it, so the raised numbers are in the crop, and the
    /// reader's frame positions show which digits sit over each mark.
    internal List<string> MarkNumbers(PageImage page, Box box, List<NoteMarkers.Mark> marks, double top = 0.15)
    {
        var read = Positions(Input(page, box, top));
        double h = box.Y1 - box.Y0;
        return marks.Select(m => Scalars.String(read.Where(r => Digits.Contains(r.Char) && m.X - MarkSlack * h <= r.X && r.X <= m.X + m.Width + MarkSlack * h)
                                                    .Select(r => r.Char))).ToList();
    }

    /// The line's reading with a placeholder where each mark sits: the first mark's is `holders[0]`, and so on.
    internal string ReadWithMarks(PageImage page, Box box, List<NoteMarkers.Mark> marks, string holders = NoteMarkers.Holders)
    {
        var visual = Positions(Input(page, box, top: 0));
        visual.AddRange(marks.Select((m, i) => (m.X + m.Width / 2.0, (int)holders[i])));
        return Logical(visual.OrderBy(v => v.X).Select(v => v.Char).ToList());  // stable, as Python's sort
    }

    /// Visual reading -> logical text as printed, tidied.
    static string Logical(List<int> visual) =>
        Tidy(Scalars.String(Bidi.LogicalFromVisual(Scalars.Of(Scalars.String(visual).Trim()))).Trim());

    /// Each kept letter of the greedy decoding, with its x on the page.
    List<(double X, int Char)> Positions(LineInput input)
    {
        var frames = LogProbabilities(input);
        var read = new List<(double, int)>();
        int previous = 0;
        for (int t = 0; t < frames.Count; t++)
        {
            int k = frames.Best(t).Class;
            if (k != 0 && k != previous) read.Add((input.FrameX(t), alphabet[k - 1]));
            previous = k;
        }
        return read;
    }

    sealed record LineInput(float[] Pixels, int Width, Func<int, double> FrameX);

    /// Ketab's line crop and preprocessing (margins, oversized blank margins cut, 48 px high,
    /// ink = 1), and a function from an output frame to its x on the page.
    LineInput Input(PageImage page, Box box, double top)
    {
        double h = Math.Max(4.0, box.Y1 - box.Y0);
        int x0 = (int)Math.Max(0, box.X0 - CropX * h);
        int y0 = (int)Math.Max(0, box.Y0 - top * h), y1 = (int)Math.Min(page.Height, box.Y1 + CropY * h);
        int x1 = (int)Math.Min(page.Width, box.X1 + CropX * h);
        int cw = Math.Max(0, x1 - x0), ch = Math.Max(0, y1 - y0);
        var crop = new byte[cw * ch];
        for (int y = 0; y < ch; y++) Array.Copy(page.Gray, (y0 + y) * page.Width + x0, crop, y * cw, cw);
        (crop, cw, ch, int left) = TrimMargins(crop, cw, ch);
        int width = Math.Max(8, Math.Min(MaxWidth, (int)Math.Round((double)cw * lineHeight / ch, MidpointRounding.ToEven)));
        var resized = OpenCvResize.Area(crop, cw, ch, width, lineHeight);
        var pixels = resized.Select(v => 1f - v / 255f).ToArray();
        int croppedWidth = cw;
        return new LineInput(pixels, width, t => x0 + left + (4.0 * t + 2) * croppedWidth / width);  // 4 input columns per output frame
    }

    /// Cuts blank margins larger than `vertical` / `horizontal` times the text height; also returns
    /// how many columns were cut on the left.
    static (byte[] Pixels, int Width, int Height, int Left) TrimMargins(byte[] gray, int width, int height, double vertical = 0.6, double horizontal = 1.5)
    {
        if (gray.Length == 0)
        {
            var blank = new byte[64];
            Array.Fill(blank, (byte)255);
            return (blank, 8, 8, 0);
        }
        int lo = gray.Min(), hi = gray.Max();
        if (hi - lo < 40) return (gray, width, height, 0);
        double threshold = (lo + hi) / 2.0;
        int top = -1, bottom = -1, left = width, right = -1;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (gray[y * width + x] >= threshold) continue;
                if (top < 0) top = y;
                bottom = y;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
            }
        }
        bottom++;
        right++;
        int th = bottom - top;
        int pv = Math.Max(2, (int)Math.Round(vertical * th, MidpointRounding.ToEven));
        int ph = Math.Max(2, (int)Math.Round(horizontal * th, MidpointRounding.ToEven));
        int cx0 = Math.Max(0, left - ph), cx1 = Math.Min(width, right + ph);
        int cy0 = Math.Max(0, top - pv), cy1 = Math.Min(height, bottom + pv);
        int w = cx1 - cx0, hh = cy1 - cy0;
        var output = new byte[w * hh];
        for (int y = 0; y < hh; y++) Array.Copy(gray, (cy0 + y) * width + cx0, output, y * w, w);
        return (output, w, hh, cx0);
    }

    /// One line per run: Ketab reads a line slightly differently depending on what shares its batch.
    LineReader.Frames LogProbabilities(LineInput input)
    {
        int padded = (input.Width + PadRight + 3) / 4 * 4;
        var x = new float[lineHeight * padded];
        for (int y = 0; y < lineHeight; y++) Array.Copy(input.Pixels, y * input.Width, x, y * padded, input.Width);
        using var image = OrtValue.CreateTensorValueFromMemory(x, [1, 1, lineHeight, padded]);
        using var widths = OrtValue.CreateTensorValueFromMemory(new long[] { input.Width }, [1]);
        using var outputs = session.Run(LineReader.Defaults, ["image", "widths"], [image, widths], ["logprobs", "lengths"]);
        var shape = outputs[0].GetTensorTypeAndShape().Shape;
        int classes = (int)shape[2];
        int count = (int)Math.Min(outputs[1].GetTensorDataAsSpan<long>()[0], shape[1]);
        var values = outputs[0].GetTensorDataAsSpan<float>()[..(count * classes)].ToArray();
        foreach (var (from, to) in folds) Fold(values, classes, from, to);
        return new LineReader.Frames(count, classes, values);
    }

    /// Adds class `from`'s probability to class `to`'s in every frame, and leaves `from` none.
    internal static void Fold(float[] values, int classes, int from, int to)
    {
        for (int i = 0; i < values.Length; i += classes)
        {
            float a = values[i + from], b = values[i + to], high = MathF.Max(a, b);
            if (!float.IsNegativeInfinity(high)) values[i + to] = high + MathF.Log(1 + MathF.Exp(MathF.Min(a, b) - high));
            values[i + from] = float.NegativeInfinity;
        }
    }

    // Ketab often reads the printed «هٔ» (he with a small hamza: «رسالهٔ», «ترجمهٔ») as the Arabic
    // «ة», «ةٔ» or «هة» at the end of a word; Arabic «ة» at the end of a word is rare in Persian text.
    static readonly Regex HeHamza = new(@"(?:هة|ةٔ|ة)(?=$|[\s.,،؛:!?؟»«)\]])", RegexOptions.CultureInvariant);
    static readonly Regex HeBeforeZwnj = new("(?:هة|ةٔ|ة)(?=‌)", RegexOptions.CultureInvariant);  // «ترجمة‌ای» is «ترجمه‌ای»
    // A footnote that opens with a Latin word comes out of the bidi step as «Euclid .۴ از…» for the printed «۴. Euclid از…».
    static readonly Regex LatinFirst = new(@"^\s*([A-Za-z][^\s]*(?:\s+[A-Za-z][^\s]*)*)\s+\.([0-9۰-۹]{1,2})\s+", RegexOptions.CultureInvariant);

    /// Ketab's reading as printed: «هٔ» for its «ة», and a note's number before a Latin first word.
    public static string Tidy(string text) =>
        LatinFirst.Replace(HeHamza.Replace(HeBeforeZwnj.Replace(text, "ه"), "هٔ"), "$2. $1 ", 1);
}

/// Ketab's line detector (PaddleOCR PP-OCRv5 mobile, DBNet) with PaddleX's defaults as Ketab uses
/// them. DBNet's "unclip" grows each line's minimum-area rectangle by the same distance on every
/// side, as the prototype does, instead of offsetting a polygon.
static class KetabLines
{
    const int LongSide = 960;
    const float Threshold = 0.3f;       // pixel probability that counts as text
    const double BoxThreshold = 0.6;    // mean probability inside a box to keep it
    const double UnclipRatio = 1.5;     // how far to grow the shrunk text kernel back
    const double MinimumSize = 3;
    static readonly float[] Mean = [0.485f, 0.456f, 0.406f], Deviation = [0.229f, 0.224f, 0.225f];

    /// Detector input size: long side at most 960, both sides multiples of 32 (at least 32).
    public static (int Width, int Height) InputSize(int width, int height)
    {
        double ratio = Math.Max(height, width) > LongSide ? (double)LongSide / Math.Max(height, width) : 1.0;
        static int Snap(double v) => Math.Max((int)Math.Round((int)v / 32.0, MidpointRounding.ToEven) * 32, 32);
        return (Snap(width * ratio), Snap(height * ratio));
    }

    /// Text lines on a page: axis-aligned boxes in page pixels.
    public static List<Box> Detect(PageImage page, InferenceSession session)
    {
        var (rw, rh) = InputSize(page.Width, page.Height);
        var gray = (rw, rh) == (page.Width, page.Height) ? page.Gray : OpenCvResize.Linear(page.Gray, page.Width, page.Height, rw, rh);
        var x = new float[3 * rw * rh];
        for (int c = 0; c < 3; c++)
            for (int i = 0; i < rw * rh; i++) x[c * rw * rh + i] = (gray[i] / 255f - Mean[c]) / Deviation[c];
        using var input = OrtValue.CreateTensorValueFromMemory(x, [1, 3, rh, rw]);
        using var outputs = session.Run(LineReader.Defaults, [session.InputNames[0]], [input], [session.OutputNames[0]]);
        var shape = outputs[0].GetTensorTypeAndShape().Shape;
        int ph = (int)shape[2], pw = (int)shape[3];
        return Boxes(outputs[0].GetTensorDataAsSpan<float>()[..(ph * pw)].ToArray(), pw, ph, page.Width, page.Height);
    }

    internal static List<Box> Boxes(float[] probability, int mapWidth, int mapHeight, int width, int height)
    {
        var mask = probability.Select(p => p > Threshold).ToArray();
        double sx = (double)width / mapWidth, sy = (double)height / mapHeight;
        var boxes = new List<Box>();
        foreach (var points in LineDetection.Components(mask, mapWidth, mapHeight))
        {
            if (points.Count < 4) continue;
            var rect = new MinimumAreaRectangle(points);
            double w = rect.Length, h = rect.Thickness;
            if (Math.Min(w, h) < MinimumSize || MeanInside(probability, mapWidth, mapHeight, rect.Corners(w, h)) < BoxThreshold) continue;
            double d = w * h * UnclipRatio / (2 * (w + h));  // DBNet's unclip distance, area × ratio / perimeter
            (w, h) = (w + 2 * d, h + 2 * d);
            if (Math.Min(w, h) < MinimumSize + 2) continue;
            var corners = rect.Corners(w, h);
            static double Round(double v) => Math.Round(v, MidpointRounding.ToEven);
            boxes.Add(new Box(Round(Math.Clamp(corners.Min(c => c.X) * sx, 0, width)), Round(Math.Clamp(corners.Min(c => c.Y) * sy, 0, height)),
                              Round(Math.Clamp(corners.Max(c => c.X) * sx, 0, width)), Round(Math.Clamp(corners.Max(c => c.Y) * sy, 0, height))));
        }
        return boxes;
    }

    /// Mean text probability inside a (rotated) rectangle given by its corners, as OpenCV's
    /// `fillPoly` and `mean` find it: corners truncated to whole pixels, edges included.
    static double MeanInside(float[] probability, int width, int height, (double X, double Y)[] corners)
    {
        int x0 = Math.Max(0, Math.Min((int)Math.Floor(corners.Min(c => c.X)), width - 1));
        int x1 = Math.Max(0, Math.Min((int)Math.Ceiling(corners.Max(c => c.X)), width - 1));
        int y0 = Math.Max(0, Math.Min((int)Math.Floor(corners.Min(c => c.Y)), height - 1));
        int y1 = Math.Max(0, Math.Min((int)Math.Ceiling(corners.Max(c => c.Y)), height - 1));
        var polygon = corners.Select(c => ((double)(int)(c.X - x0), (double)(int)(c.Y - y0))).ToArray();
        double sum = 0;
        int count = 0;
        for (int y = 0; y <= y1 - y0; y++)
        {
            // The polygon's span on this row, edges included.
            double lo = double.PositiveInfinity, hi = double.NegativeInfinity;
            for (int i = 0; i < polygon.Length; i++)
            {
                var (ax, ay) = polygon[i];
                var (bx, by) = polygon[(i + 1) % polygon.Length];
                if (y < Math.Min(ay, by) || y > Math.Max(ay, by)) continue;
                if (ay == by) { lo = Math.Min(lo, Math.Min(ax, bx)); hi = Math.Max(hi, Math.Max(ax, bx)); continue; }
                double xAt = ax + (y - ay) * (bx - ax) / (by - ay);
                lo = Math.Min(lo, xAt);
                hi = Math.Max(hi, xAt);
            }
            if (lo > hi) continue;
            for (int x = Math.Max(0, (int)Math.Ceiling(lo - 1e-9)); x <= Math.Min(x1 - x0, (int)Math.Floor(hi + 1e-9)); x++)
            {
                sum += probability[(y0 + y) * width + x0 + x];
                count++;
            }
        }
        return count == 0 ? 0 : sum / count;
    }
}

/// OpenCV's `resize` for 8-bit gray images, in the two modes Ketab's preprocessing uses:
/// bilinear (`INTER_LINEAR`, fixed point, also when shrinking) and `INTER_AREA`.
static class OpenCvResize
{
    const int Bits = 11, Scale = 1 << Bits;  // INTER_RESIZE_COEF_BITS

    public static byte[] Linear(byte[] source, int width, int height, int toWidth, int toHeight) =>
        Interpolate(source, width, height, toWidth, toHeight, area: false);

    /// `INTER_AREA`: pixel-area averaging when both sides shrink; otherwise OpenCV interpolates
    /// with its own "area" coefficients on both axes.
    public static byte[] Area(byte[] source, int width, int height, int toWidth, int toHeight)
    {
        if ((toWidth, toHeight) == (width, height)) return source;
        if (toWidth <= width && toHeight <= height) return Resample.Resize(source, width, height, 1, toWidth, toHeight);
        return Interpolate(source, width, height, toWidth, toHeight, area: true);
    }

    static (int[] Offsets, int[] Alpha) Coefficients(int source, int target, bool area)
    {
        double inverse = (double)target / source, scale = 1 / inverse;
        var offsets = new int[target];
        var alpha = new int[2 * target];
        for (int d = 0; d < target; d++)
        {
            float f;
            int s;
            if (!area)
            {
                f = (float)((d + 0.5) * scale - 0.5);
                s = (int)Math.Floor(f);
                f -= s;
            }
            else
            {
                s = (int)Math.Floor(d * scale);
                f = (float)((d + 1) - (s + 1) * inverse);
                f = f <= 0 ? 0f : f - MathF.Floor(f);
            }
            if (s < 0) (f, s) = (0, 0);
            if (s >= source - 1) (f, s) = (0, source - 1);
            offsets[d] = s;
            alpha[2 * d] = (int)Math.Round((1f - f) * Scale, MidpointRounding.ToEven);
            alpha[2 * d + 1] = (int)Math.Round(f * Scale, MidpointRounding.ToEven);
        }
        return (offsets, alpha);
    }

    static byte[] Interpolate(byte[] source, int width, int height, int toWidth, int toHeight, bool area)
    {
        var (xs, xa) = Coefficients(width, toWidth, area);
        var (ys, ya) = Coefficients(height, toHeight, area);
        int Row(int y, int x)
        {
            int s = xs[x], i = y * width;
            return source[i + s] * xa[2 * x] + (s + 1 < width ? source[i + s + 1] * xa[2 * x + 1] : 0);
        }
        var output = new byte[toWidth * toHeight];
        for (int y = 0; y < toHeight; y++)
        {
            int s = ys[y];
            int b0 = ya[2 * y], b1 = ya[2 * y + 1];
            for (int x = 0; x < toWidth; x++)
            {
                long value = (long)Row(s, x) * b0 + (b1 != 0 && s + 1 < height ? (long)Row(s + 1, x) * b1 : 0);
                output[y * toWidth + x] = (byte)Math.Clamp((value + (1L << (2 * Bits - 1))) >> (2 * Bits), 0, 255);
            }
        }
        return output;
    }
}
