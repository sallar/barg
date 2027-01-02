using System.Diagnostics;

namespace BargCore;

/// Where a conversion is. Pages and lines are 1-based.
public abstract record ConversionStage
{
    public sealed record Recognizing(int Page, int Of) : ConversionStage;
    public sealed record ReadingLatin(int Line, int Of) : ConversionStage;  // Latin-script lines, read again with Windows OCR
    public sealed record CheckingSpelling(int Page, int Of) : ConversionStage;
    public sealed record WritingBook : ConversionStage;  // layout and EPUB
}

public sealed record ConversionOptions
{
    public bool CheckSpelling { get; init; } = true;
    public double Dpi { get; init; } = 200;
    public double CoverDpi { get; init; } = 110;
    public string Author { get; init; } = "";
}

/// What the text steps between OCR and layout changed.
public sealed class Cleanup
{
    public int JunkLines { get; set; }    // stamps, seals and handwriting dropped
    public int NoteMarkers { get; set; }  // superscript note markers found
    public int LatinLines { get; set; }   // lines re-read with Windows OCR
    public List<Correction> Corrections { get; set; } = [];
}

public sealed record ConversionResult(string Output, string Title, List<OcrPage> Pages, List<Block> Blocks, Cleanup Cleanup,
                                      double RecognitionSeconds, double CleanupSeconds)
{
    public List<Correction> Corrections => Cleanup.Corrections;
    public int HeadingCount => Blocks.Count(b => b.Kind == BlockKind.Heading);
    public int ParagraphCount => Blocks.Count(b => b.Kind == BlockKind.P);
    public int NoteCount => Blocks.Count(b => b.Kind == BlockKind.Note);

    /// Notes that a marker in the text links to.
    public int LinkedNoteCount
    {
        get
        {
            var linked = Blocks.Where(b => b.Kind != BlockKind.Note).SelectMany(b => EpubWriter.NoteIds(b.Text)).ToHashSet();
            return Blocks.Count(b => b.Kind == BlockKind.Note && linked.Contains(b.Note));
        }
    }

    /// The same book with other text in its pages: lays it out again and replaces the EPUB.
    public ConversionResult ReplacingText(List<OcrPage> pages, string pdf, string author = "")
    {
        using var source = new PdfSource(pdf);
        var (blocks, title) = Converter.WriteBook(pages, Output, Path.GetFileNameWithoutExtension(pdf), author, source.Png(0, new ConversionOptions().CoverDpi));
        return this with { Title = title, Pages = pages, Blocks = blocks };
    }
}

/// PDF → OCR → junk filter → note markers → Latin lines → spelling check → layout → EPUB.
public sealed class Converter : IDisposable
{
    readonly IRecognizer recognizer;

    /// `fastReader` applies to Bina only.
    public Converter(InstalledModels models, bool fastReader = false)
    {
        Model = models.Model;
        recognizer = models.Model == ReadingModel.Ketab ? new KetabRecognizer(models) : new PageRecognizer(models, fastReader);
    }

    public ReadingModel Model { get; }

    /// Runs on the thread pool; stops at the next page or line when `cancellation` fires.
    public async Task<ConversionResult> Convert(string pdf, string output, ConversionOptions options, Action<ConversionStage> progress,
                                                CancellationToken cancellation = default)
    {
        using var source = new PdfSource(pdf);
        int count = source.PageCount;
        // Each page has its own thread for each model, so the CPU stays busy without the sessions competing for cores.
        int pagesInFlight = PageConcurrency.Pages(Model);

        var clock = Stopwatch.StartNew();
        var recognized = new OcrPage[count];
        int done = 0;
        await Parallel.ForAsync(0, count, new ParallelOptions { MaxDegreeOfParallelism = pagesInFlight, CancellationToken = cancellation },
            (index, token) =>
            {
                recognized[index] = recognizer.Recognize(source.Render(index, options.Dpi), token);
                progress(new ConversionStage.Recognizing(Interlocked.Increment(ref done), count));
                return ValueTask.CompletedTask;
            });
        var pages = recognized.ToList();
        double recognitionSeconds = clock.Elapsed.TotalSeconds;

        clock.Restart();
        var cleanup = await Clean(pages, source, options.Dpi, options.CheckSpelling, progress, pagesInFlight, cancellation);
        double cleanupSeconds = clock.Elapsed.TotalSeconds;

        cancellation.ThrowIfCancellationRequested();
        progress(new ConversionStage.WritingBook());
        var (blocks, title) = WriteBook(pages, output, Path.GetFileNameWithoutExtension(pdf), options.Author,
                                        source.Png(0, options.CoverDpi));
        return new ConversionResult(output, title, pages, blocks, cleanup, recognitionSeconds, cleanupSeconds);
    }

    /// Corrects a converted book with an AI service, checked by the reading model that read it.
    /// Cancelling returns what was finished.
    public async Task<AIRun> Fix(AIReview review, IReadOnlyList<int>? only, string pdf, AIFixer fixer, Action<AIProgress> progress,
                                 CancellationToken cancellation = default)
    {
        using var source = new PdfSource(pdf);
        if (source.PageCount != review.Original.Count) throw new PdfException($"“{Path.GetFileName(pdf)}” has changed since it was converted. Convert it again first.");
        double dpi = new ConversionOptions().Dpi;
        return await fixer.Run(review, only, PageConcurrency.Pages(Model), page => source.Render(page, dpi), recognizer.SpellingReader, progress, cancellation);
    }

    /// The text steps between OCR and layout, in the prototype's order (`pdf2epub/pipeline.py`).
    public async Task<Cleanup> Clean(List<OcrPage> pages, PdfSource pdf, double dpi, bool checkSpelling,
                                     Action<ConversionStage>? progress = null, int? pagesInFlight = null, CancellationToken cancellation = default)
    {
        progress ??= _ => { };
        int atOnce = pagesInFlight ?? PageConcurrency.Pages(Model);
        var cleanup = new Cleanup
        {
            JunkLines = SpellingCheck.DropJunk(pages),
            NoteMarkers = SpellingCheck.PlaceMarkers(pages),
        };
        cleanup.LatinLines = await LatinLines.Reread(pages, pdf, dpi, atOnce,
                                                     (line, of) => progress(new ConversionStage.ReadingLatin(line, of)), cancellation);
        if (checkSpelling)
        {
            int count = pages.Count;
            progress(new ConversionStage.CheckingSpelling(0, count));
            cleanup.Corrections = await SpellingCheck.Run(pages, pdf, dpi, recognizer.SpellingReader, atOnce,
                                                          page => progress(new ConversionStage.CheckingSpelling(page, count)), cancellation);
        }
        return cleanup;
    }

    /// Marker re-reads for OCR that came from elsewhere (the prototype's JSON), from `pdf`'s pages.
    /// `Convert` makes them during OCR instead.
    public void ReadMarkers(List<OcrPage> pages, PdfSource pdf, double dpi)
    {
        for (int p = 0; p < pages.Count; p++) recognizer.ReadMarkers(pdf.Render(p, dpi), pages[p]);
    }

    /// Layout and EPUB from OCR pages. The book's title is its detected title page, else `title`.
    public static (List<Block> Blocks, string Title) WriteBook(List<OcrPage> pages, string output, string title, string author = "",
                                                              byte[]? coverPng = null)
    {
        var blocks = Layout.Analyze(pages);
        title = blocks.FirstOrDefault(b => b.Kind == BlockKind.Title)?.PlainText ?? title;
        EpubWriter.Write(blocks, output, title, author, coverPng);
        return (blocks, title);
    }

    /// OCR of one page image, for comparing with the Python pipeline on identical pixels.
    public OcrPage Recognize(PageImage page) => recognizer.Recognize(page);

    public void Dispose() => recognizer.Dispose();
}
