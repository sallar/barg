using Microsoft.ML.OnnxRuntime;

namespace BargCore;

/// Ketab OCR on a page image (`KetabPages` in pdf2epub/ocr.py): its line detector, our reading
/// order, then its reader. No Bina files are used.
sealed class KetabRecognizer : IRecognizer
{
    const double MinimumConfidence = 0.5;  // as for Bina: weaker readings are noise, not text
    const int MaxMarks = 3;                // more marks on one line are pen marks or noise

    readonly InferenceSession linesSession, readerSession;
    readonly KetabReader reader;

    public KetabRecognizer(InstalledModels models, int threadsPerSession = 1)
    {
        OnnxRuntimeLibrary.EnsureLoaded();
        var options = new SessionOptions { IntraOpNumThreads = threadsPerSession, InterOpNumThreads = 1, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        linesSession = new InferenceSession(models.KetabLines, options);
        readerSession = new InferenceSession(models.KetabReader, options);
        reader = new KetabReader(readerSession);
    }

    public ISpellingReader SpellingReader => reader;

    public OcrPage Recognize(PageImage page, CancellationToken cancellation = default)
    {
        var boxes = ReadingOrder.MergeRows(ReadingOrder.Order(KetabLines.Detect(page, linesSession)));
        var lines = new List<OcrLine>();
        static double Round1(double v) => Math.Round(v * 10, MidpointRounding.ToEven) / 10;
        foreach (var box in boxes)
        {
            cancellation.ThrowIfCancellationRequested();
            var (text, confidence) = reader.Recognize(page, box);
            if (text.Trim().Length == 0 || confidence < MinimumConfidence) continue;
            lines.Add(new OcrLine
            {
                Box = new Box(Round1(box.X0), Round1(box.Y0), Round1(box.X1), Round1(box.Y1)),
                Text = text,
                Confidence = Math.Round(confidence * 10_000, MidpointRounding.ToEven) / 10_000,
            });
        }
        var ocr = new OcrPage { Width = page.Width, Height = page.Height, Lines = lines };
        ReadMarkers(page, ocr, cancellation);
        return ocr;
    }

    /// Ketab never sees a raised note number (its line crops stop at the line). For each mark found
    /// on the image, the line is read again with room above it to read the number printed there; a
    /// mark with no number is dropped (a dot, a pen mark, a letter's tall stroke). The numbers are
    /// placed after the junk filter (`SpellingCheck.PlaceMarkers`), only on pages with a numbered
    /// note in their lower half; here, any numbered line is enough to look.
    public void ReadMarkers(PageImage page, OcrPage ocr, CancellationToken cancellation = default)
    {
        if (!ocr.Lines.Any(l => Layout.NoteStart.IsMatch(l.Text))) return;
        foreach (var line in ocr.Lines)
        {
            cancellation.ThrowIfCancellationRequested();
            var marks = NoteMarkers.Superscripts(page, line.Box);
            if (marks.Count == 0 || marks.Count > MaxMarks) continue;
            var numbers = reader.MarkNumbers(page, line.Box, marks);
            var kept = marks.Where((_, i) => numbers[i].Length > 0).ToList();
            if (kept.Count == 0) continue;
            line.NumberedReading = new NumberedReading(reader.ReadWithMarks(page, line.Box, kept), numbers.Where(n => n.Length > 0).ToList());
        }
    }

    public void Dispose()
    {
        linesSession.Dispose();
        readerSession.Dispose();
    }
}
