using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

namespace BargCore;

/// A 64-pixel-high line image for the reader: ink = 1, paper = 0, row-major.
sealed class LineCrop
{
    public const int Height = 64;
    public int Width { get; }
    public float[] Ink { get; }

    /// Crops `box` with 20% vertical and 30% horizontal margins (of the line height), scales it to
    /// 64 px high and maps ink to 1. Light text on a dark ground is detected and read inverted.
    public LineCrop(PageImage page, Box box)
    {
        double h = box.Height;
        int ix0 = (int)Math.Floor(box.X0 - 0.3 * h), ix1 = (int)Math.Ceiling(box.X1 + 0.3 * h);
        int iy0 = (int)Math.Floor(box.Y0 - 0.2 * h), iy1 = (int)Math.Ceiling(box.Y1 + 0.2 * h);
        int cw = ix1 - ix0, ch = iy1 - iy0;
        bool dark = IsDark(page, box);
        var canvas = new byte[cw * ch];
        Array.Fill(canvas, dark ? (byte)0 : (byte)255);
        int sx0 = Math.Max(0, ix0), sy0 = Math.Max(0, iy0), sx1 = Math.Min(page.Width, ix1), sy1 = Math.Min(page.Height, iy1);
        if (sx1 > sx0 && sy1 > sy0)
        {
            for (int y = sy0; y < sy1; y++)
                Array.Copy(page.Gray, y * page.Width + sx0, canvas, (y - iy0) * cw + sx0 - ix0, sx1 - sx0);
        }
        int width = Math.Max(1, (int)Math.Round(cw * 64.0 / ch, MidpointRounding.ToEven));
        var scaled = Resample.Resize(canvas, cw, ch, 1, width, Height);
        Width = width;
        Ink = scaled.Select(v => dark ? v / 255f : 1 - v / 255f).ToArray();
    }

    /// Light-on-dark when the bright tail of the box's histogram is far longer than the dark tail.
    static bool IsDark(PageImage page, Box box)
    {
        int x0 = Math.Max(0, (int)box.X0), x1 = Math.Min(page.Width, (int)box.X1 + 1);
        int y0 = Math.Max(0, (int)box.Y0), y1 = Math.Min(page.Height, (int)box.Y1 + 1);
        if (x1 <= x0 || y1 <= y0) return false;
        var cumulative = new int[256];
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++) cumulative[page.Gray[y * page.Width + x]]++;
        int n = (x1 - x0) * (y1 - y0);
        for (int v = 1; v < 256; v++) cumulative[v] += cumulative[v - 1];
        // The k-th smallest value (0-based): the first level whose cumulative count exceeds k.
        double Value(int k) { int i = Array.FindIndex(cumulative, c => c > k); return i < 0 ? 255 : i; }
        double Percentile(double q)
        {
            double x = q * (n - 1);
            int i = (int)Math.Floor(x);
            double g = x - i, lo = Value(i), hi = Value(Math.Min(i + 1, n - 1));
            return lo + g * (hi - lo);
        }
        double low = Percentile(0.02), mid = Percentile(0.5), high = Percentile(0.98);
        return high - mid > 2 * (mid - low) + 8;
    }
}

/// The CTC line reader: line image → per-frame log-probabilities over the vocabulary (blank = 0).
/// ONNX Runtime sessions are safe to run from several threads at once.
sealed class LineReader(InferenceSession session, Vocabulary vocabulary) : ISpellingReader
{
    internal static readonly RunOptions Defaults = new();
    public Vocabulary Vocabulary { get; } = vocabulary;

    /// Log-probabilities, `Count` rows of `Classes` values.
    public sealed class Frames(int count, int classes, float[] values)
    {
        public int Count { get; } = count;
        public int Classes { get; } = classes;
        public float this[int t, int k] => values[t * Classes + k];

        /// The best class of frame `t` (the first one on a tie) and its log-probability.
        public (int Class, float Value) Best(int t)
        {
            int best = 0;
            float bestValue = this[t, 0];
            for (int k = 1; k < Classes; k++)
            {
                if (this[t, k] > bestValue) (best, bestValue) = (k, this[t, k]);
            }
            return (best, bestValue);
        }
    }

    public Frames Read(PageImage page, Box box) => Read(new LineCrop(page, box));

    public Frames Read(LineCrop crop)
    {
        // Padded to a multiple of 8, as the Core ML reader needs; `widths` tells the model where the line ends.
        int padded = (crop.Width + 7) / 8 * 8;
        var x = new float[LineCrop.Height * padded];
        for (int y = 0; y < LineCrop.Height; y++) Array.Copy(crop.Ink, y * crop.Width, x, y * padded, crop.Width);
        using var input = OrtValue.CreateTensorValueFromMemory(x, [1, 1, LineCrop.Height, padded]);
        using var widths = OrtValue.CreateTensorValueFromMemory(new long[] { crop.Width }, [1]);
        using var outputs = session.Run(Defaults, ["x", "widths"], [input, widths], ["logprobs", "lengths"]);
        var shape = outputs[0].GetTensorTypeAndShape().Shape;
        int classes = (int)shape[2];
        // One frame per 4 pixels of the line; frames past `lengths` are padding.
        int count = (int)Math.Min(outputs[1].GetTensorDataAsSpan<long>()[0], shape[1]);
        return new Frames(count, classes, outputs[0].GetTensorDataAsSpan<float>()[..(count * classes)].ToArray());
    }

    /// Greedy CTC decoding: the best symbol per frame, repeats collapsed, blanks dropped; the
    /// confidence is the mean probability of the kept frames. Text comes back in logical order, as printed.
    public (string Text, double Confidence) Recognize(LineCrop crop)
    {
        var frames = Read(crop);
        var symbols = new List<int>();
        double probabilitySum = 0;
        int previous = -1;
        for (int t = 0; t < frames.Count; t++)
        {
            var (best, value) = frames.Best(t);
            if (best != 0 && best != previous)
            {
                symbols.Add(Vocabulary.Symbols[best - 1]);
                probabilitySum += Math.Exp(value);
            }
            previous = best;
        }
        double confidence = symbols.Count == 0 ? 0 : probabilitySum / symbols.Count;
        // The prototype keeps the model's own right-to-left step (`Flip`), then goes back to the
        // left-to-right reading and re-derives the order that displays exactly as printed, so a
        // number range keeps its printed order. Composed literally, as the prototype does.
        return (Scalars.String(Bidi.AsPrinted(VisualOrder.Flip(VisualOrder.Flip([.. symbols])))), confidence);
    }

    /// log P(text | line image): the CTC forward score of `text` (logical order) on these frames.
    public double Score(Frames frames, int[] text)
    {
        var labels = new List<int>();
        foreach (var s in Bidi.VisualLabel(text))  // the reader emits characters left to right, as displayed
        {
            if (!Vocabulary.Ids.TryGetValue(s, out int id)) return double.NegativeInfinity;
            labels.Add(id);
        }
        return Ctc.LogProbability(frames, labels);
    }
}

/// The reader's 1,624 symbols (`vocab.json`); class k is symbol k − 1, class 0 is the CTC blank.
sealed class Vocabulary
{
    public int[] Symbols { get; }
    public Dictionary<int, int> Ids { get; } = [];

    public Vocabulary(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        Symbols = json.RootElement.GetProperty("chars").EnumerateArray().Select(c => Scalars.Of(c.GetString()!)[0]).ToArray();
        for (int i = 0; i < Symbols.Length; i++) Ids.TryAdd(Symbols[i], i + 1);
    }
}

static class Ctc
{
    /// log P(labels | frames) under CTC with blank 0 (the forward algorithm, in log space).
    public static double LogProbability(LineReader.Frames lp, IReadOnlyList<int> labels)
    {
        int T = lp.Count;
        var ext = new List<int> { 0 };
        foreach (var l in labels) { ext.Add(l); ext.Add(0); }
        int S = ext.Count;
        if (S > 2 * T + 1 || T <= 0) return double.NegativeInfinity;
        // A path may skip the blank between two different labels.
        var skip = new bool[S];
        for (int s = 0; s < S; s++) skip[s] = s >= 3 && s % 2 == 1 && ext[s] != ext[s - 2];
        var a = new double[S];
        Array.Fill(a, double.NegativeInfinity);
        a[0] = lp[0, ext[0]];
        if (S > 1) a[1] = lp[0, ext[1]];
        var next = (double[])a.Clone();
        for (int t = 1; t < T; t++)
        {
            for (int s = 0; s < S; s++)
            {
                double v = a[s];
                if (s >= 1) v = LogAddExp(v, a[s - 1]);
                if (skip[s]) v = LogAddExp(v, a[s - 2]);
                next[s] = v + lp[t, ext[s]];
            }
            (a, next) = (next, a);
        }
        return S > 1 ? LogAddExp(a[S - 1], a[S - 2]) : a[S - 1];
    }

    static double LogAddExp(double x, double y)
    {
        if (double.IsNegativeInfinity(x)) return y;
        if (double.IsNegativeInfinity(y)) return x;
        double m = Math.Max(x, y);
        return m + Math.Log(Math.Exp(x - m) + Math.Exp(y - m));
    }
}
