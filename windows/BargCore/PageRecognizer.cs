using System.Text.Json.Serialization;
using Microsoft.ML.OnnxRuntime;

namespace BargCore;

/// One read line. Same shape as the prototype's OCR JSON.
public sealed class OcrLine
{
    public Box Box { get; set; }
    public string Text { get; set; } = "";
    public double Confidence { get; set; }
    /// The line read again with its superscript note markers erased (`NoteMarkers`), made while the
    /// page image is at hand; merged into `Text` after the junk filter. Not part of the JSON.
    [JsonIgnore] internal string? MarkedReading { get; set; }
    /// Ketab's equivalent: the line re-read with `NoteMarkers.Holders` where its marks sit, and the
    /// digits read over each mark; placed after the junk filter. Not part of the JSON.
    [JsonIgnore] internal NumberedReading? NumberedReading { get; set; }
}

internal sealed record NumberedReading(string Text, List<string> Numbers);

/// A reading model's page OCR, its note-marker re-reads, and the reader the spelling check scores with.
internal interface IRecognizer : IDisposable
{
    OcrPage Recognize(PageImage page, CancellationToken cancellation = default);
    /// Re-reads `page`'s lines for note markers (OCR that came from elsewhere, such as the prototype's JSON).
    void ReadMarkers(PageImage page, OcrPage ocr, CancellationToken cancellation = default);
    ISpellingReader SpellingReader { get; }
}

/// One page of OCR. `Width` × `Height` are the rendered page's pixels.
public sealed class OcrPage
{
    public int Width { get; set; }
    public int Height { get; set; }
    public List<OcrLine> Lines { get; set; } = [];
}

/// Bina 0.4 Microscopy on ONNX Runtime: both detectors, each with its reading, and the reading
/// with more confident text wins (the model card's router).
public sealed class PageRecognizer : IRecognizer
{
    const double MinimumConfidence = 0.5;  // lines read less confidently are dropped
    const double ConfidentLine = 0.8;      // lines that count towards a branch's score

    readonly (Detector Detector, InferenceSession Session)[] detectors;
    readonly InferenceSession readerSession;
    internal LineReader Reader { get; }  // also scores the spelling check's candidates

    public PageRecognizer(InstalledModels models, bool fastReader = false, int threadsPerSession = 1)
    {
        OnnxRuntimeLibrary.EnsureLoaded();
        // Sessions run several pages at once; each keeps to its own threads instead of the whole machine.
        var options = new SessionOptions { IntraOpNumThreads = threadsPerSession, InterOpNumThreads = 1 };
        detectors = [(Detector.Main, new InferenceSession(models.Detector(Detector.Main), options)),
                     (Detector.Print, new InferenceSession(models.Detector(Detector.Print), options))];
        readerSession = new InferenceSession(fastReader ? models.FastReader : models.Reader, options);
        Reader = new LineReader(readerSession, new Vocabulary(models.Vocabulary));
    }

    public OcrPage Recognize(PageImage page, CancellationToken cancellation = default)
    {
        var readings = new List<OcrLine>[detectors.Length];
        Parallel.For(0, detectors.Length, new ParallelOptions { CancellationToken = cancellation },
                     i => readings[i] = Read(page, detectors[i].Detector, detectors[i].Session, cancellation));
        static double Score(List<OcrLine> lines) =>
            lines.Where(l => l.Confidence >= ConfidentLine).Sum(l => Scalars.Of(l.Text).Length * l.Confidence);
        var best = readings[0];
        foreach (var lines in readings.Skip(1))
        {
            if (Score(lines) > Score(best)) best = lines;
        }
        var ocr = new OcrPage { Width = page.Width, Height = page.Height, Lines = best };
        ReadMarkers(page, ocr, cancellation);
        return ocr;
    }

    public void ReadMarkers(PageImage page, OcrPage ocr, CancellationToken cancellation = default)
    {
        foreach (var line in ocr.Lines)
        {
            cancellation.ThrowIfCancellationRequested();
            line.MarkedReading = NoteMarkers.MarkedReading(page, line.Box, Reader);
        }
    }

    ISpellingReader IRecognizer.SpellingReader => Reader;

    List<OcrLine> Read(PageImage page, Detector detector, InferenceSession session, CancellationToken cancellation)
    {
        var detected = Detect(page, detector, session);
        var boxes = ReadingOrder.MergeRows(ReadingOrder.Order(ReadingOrder.ExtendLeft(detected, page)));
        var lines = new List<OcrLine>();
        static double Round1(double v) => Math.Round(v * 10, MidpointRounding.ToEven) / 10;
        foreach (var box in boxes)
        {
            cancellation.ThrowIfCancellationRequested();
            var (text, confidence) = Reader.Recognize(new LineCrop(page, box));
            if (confidence < MinimumConfidence || text.All(char.IsWhiteSpace)) continue;
            lines.Add(new OcrLine
            {
                Box = new Box(Round1(box.X0), Round1(box.Y0), Round1(box.X1), Round1(box.Y1)),
                Text = text,
                Confidence = Math.Round(confidence * 10_000, MidpointRounding.ToEven) / 10_000,
            });
        }
        return RemoveNoise(lines);
    }

    static List<Box> Detect(PageImage page, Detector detector, InferenceSession session)
    {
        var (w, h) = LineDetection.InputSize(page.Width, page.Height);
        var small = Resample.Resize(page.Rgb, page.Width, page.Height, 3, w, h);
        var x = new float[3 * h * w];
        for (int c = 0; c < 3; c++)
            for (int i = 0; i < w * h; i++) x[c * w * h + i] = small[3 * i + c] / 127.5f - 1;
        using var input = OrtValue.CreateTensorValueFromMemory(x, [1, 3, h, w]);
        using var outputs = session.Run(LineReader.Defaults, ["x"], [input], ["prob"]);
        var shape = outputs[0].GetTensorTypeAndShape().Shape;
        int mh = (int)shape[2], mw = (int)shape[3];
        return LineDetection.Boxes(outputs[0].GetTensorDataAsSpan<float>(), mw, mh, detector, page.Width, page.Height);
    }

    /// Drops tiny noise boxes and duplicate reads of the same text (the model card's clean-up):
    /// a line overlapping a longer one by more than half and reading nearly the same goes.
    internal static List<OcrLine> RemoveNoise(List<OcrLine> lines)
    {
        if (lines.Count == 0) return lines;
        double typical = Statistics.Median(lines.Select(l => l.Box.Height));
        var kept = lines.Where(l => l.Box.Height >= 0.4 * typical).ToList();
        var texts = kept.Select(l => Scalars.Of(l.Text)).ToList();
        var compact = texts.Select(t => t.Where(s => s != ' ').ToArray()).ToList();

        static double OverlapOfSmaller(Box a, Box b)
        {
            double iw = Math.Min(a.X1, b.X1) - Math.Max(a.X0, b.X0), ih = Math.Min(a.Y1, b.Y1) - Math.Max(a.Y0, b.Y0);
            if (iw <= 0 || ih <= 0) return 0;
            return iw * ih / Math.Max(1e-6, Math.Min(a.Width * a.Height, b.Width * b.Height));
        }
        var dropped = new HashSet<int>();
        for (int i = 0; i < kept.Count; i++)
        {
            for (int j = 0; j < kept.Count; j++)
            {
                if (i == j || dropped.Contains(j) || texts[i].Length > texts[j].Length || (texts[i].Length == texts[j].Length && i > j))
                    continue;
                if (OverlapOfSmaller(kept[i].Box, kept[j].Box) > 0.5 && Fuzzy.PartialRatio(compact[i], compact[j]) >= 80)
                {
                    dropped.Add(i);
                    break;
                }
            }
        }
        return kept.Where((_, i) => !dropped.Contains(i)).ToList();
    }

    public void Dispose()
    {
        foreach (var (_, session) in detectors) session.Dispose();
        readerSession.Dispose();
    }
}
