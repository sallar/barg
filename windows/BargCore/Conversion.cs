using System.Diagnostics;

namespace BargCore;

/// One PDF → EPUB conversion at a time, for the app's window; the EPUB is saved next to the PDF.
/// Port of the Mac app's `Conversion`. `Changed` is raised on the thread that made this object
/// (the window's UI thread in the app).
/// `installed` gives a reading model on this PC, and whether its fast reader is chosen.
public sealed class Conversion : IDisposable
{
    public abstract record Phase
    {
        public sealed record Idle : Phase;
        public sealed record Running(Run Run) : Phase;
        public sealed record Finished(ConversionResult Result, string Pdf, TimeSpan Duration) : Phase;
        public sealed record Failed(string Pdf, string Message) : Phase;
    }

    readonly SynchronizationContext? context = SynchronizationContext.Current;
    CancellationTokenSource? cancellation;
    int generation;  // stage updates from an earlier run are dropped
    (Converter Converter, string Models, bool FastReader)? loaded;  // touched only by the one running conversion

    readonly ReviewStore store;
    readonly Func<ReadingModel, (InstalledModels Models, bool FastReader)?> installed;
    ReadingModel reader;  // of the finished book
    ReviewFile? file;     // the finished book's review, once it has one
    Task loading;
    Task? saving;
    bool isSaving;

    public Conversion(ReviewStore store, Func<ReadingModel, (InstalledModels Models, bool FastReader)?> installed)
    {
        (this.store, this.installed) = (store, installed);
        loading = LoadReviews();
    }

    public Phase Current { get; private set; } = new Phase.Idle();
    /// "Fix with AI" at work on the finished book.
    public FixRun? FixRun { get; private set; }
    /// What "Fix with AI" did to the finished book, and what the user decided about it.
    public Fixes? Fixes { get; private set; }
    public bool IsReviewingFixes { get; private set; }
    public IReadOnlyList<SavedReview.Summary> Reviews { get; private set; } = [];
    /// Why "Fix with AI" couldn't start, or its book couldn't be saved; the window shows it once.
    public string? FixFailure { get; private set; }
    public bool IsRunning => Current is Phase.Running || FixRun is not null;
    public event Action? Changed;

    public void Convert(string pdf, InstalledModels models, bool checkSpelling, bool fastReader)
    {
        if (IsRunning) return;
        int run = ++generation;
        (Fixes, IsReviewingFixes, file, reader) = (null, false, null, models.Model);
        Set(new Phase.Running(new Run(pdf, checkSpelling)));
        cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        string output = AvailableOutput(pdf);
        var options = new ConversionOptions { CheckSpelling = checkSpelling };

        _ = Task.Run(async () =>
        {
            var clock = Stopwatch.StartNew();
            try
            {
                var converter = LoadConverter(models, fastReader);
                var result = await converter.Convert(pdf, output, options, stage => Post(() => Advance(run, stage)), token);
                Post(() => Set(new Phase.Finished(result, pdf, clock.Elapsed)));
            }
            catch (OperationCanceledException) { Post(() => Set(new Phase.Idle())); }
            catch (Exception e) { Post(() => Set(new Phase.Failed(pdf, e.Message))); }
        });
    }

    public void Cancel()
    {
        cancellation?.Cancel();
        if (FixRun is null) return;
        FixRun = FixRun with { IsStopping = true };
        Changed?.Invoke();
    }

    // MARK: Fix with AI

    /// The finished book as "Fix with AI" needs it: its text as it was read, or only the pages that weren't
    /// checked. null when there's none, or when the model that read it is gone: it checks the changes too.
    public FixableBook? FixableBook(bool onlyUnchecked)
    {
        if (Current is not Phase.Finished { Result: var result } || installed(reader) is null) return null;
        var pages = Fixes?.Review.Original ?? result.Pages;
        if (onlyUnchecked) pages = (Fixes?.Unchecked ?? []).Select(p => pages[p]).ToList();
        return new FixableBook(result.Title, pages, reader);
    }

    /// Sends the book's text to `service`: all of it as it was read, or only the pages an earlier run missed.
    public void Fix(AIService service, bool onlyUnchecked = false)
    {
        if (IsRunning || Current is not Phase.Finished finished) return;
        if (installed(reader) is not var (models, fastReader))
        {
            Fail(MissingModel);
            return;
        }
        var earlier = onlyUnchecked ? Fixes : null;
        _ = RunFix(service, models, fastReader, finished, earlier, earlier?.Review ?? new AIReview(Fixes?.Review.Original ?? finished.Result.Pages));
    }

    public const string MissingModel = "The reading model that read this book isn’t on this PC any more. Choose it in Settings and download it, then try again.";

    async Task RunFix(AIService service, InstalledModels models, bool fastReader, Phase.Finished finished, Fixes? earlier, AIReview review)
    {
        string pdf = finished.Pdf;
        FixRun = new FixRun(service, DateTime.UtcNow);
        cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        Changed?.Invoke();
        try
        {
            var run = await Task.Run(() =>
            {
                var converter = LoadConverter(models, fastReader);
                file ??= store.Start(finished.Result, pdf, reader, finished.Duration);
                return converter.Fix(review, earlier?.Unchecked, pdf, new AIFixer(service), file, progress => Post(() =>
                {
                    if (FixRun is null) return;
                    FixRun = FixRun with { Progress = progress };
                    Changed?.Invoke();
                }), token);
            });
            FixRun = null;
            // Nothing was checked: whatever was there before stays.
            if (run.Unchecked.Count > 0 && run.Unchecked.Count == (earlier?.Unchecked.Count ?? AIModels.PagesToSend(review.Original)))
            {
                FixFailure = run.Problem?.Message;
                Changed?.Invoke();
                return;
            }
            double? cost = service.Model.Cost(run.Usage);
            Fixes = new Fixes(run.Review, service.Model.Name, service, earlier is null ? cost : earlier.Cost + cost, run.Unchecked, run.Problem);
            IsReviewingFixes = true;
            Changed?.Invoke();
            Save();
            loading = LoadReviews();
        }
        catch (Exception e)
        {
            // The pages that were checked before it failed are saved.
            try { if (file is not null) await Show(file.Path, pdf); }
            catch (Exception) { }
            FixRun = null;
            Fail(e.Message);
            loading = LoadReviews();
        }
    }

    // MARK: Saved reviews

    async Task LoadReviews()
    {
        Reviews = await Task.Run(store.List);
        Changed?.Invoke();
    }

    /// The saved review of this PDF: nobody should pay twice by accident.
    public async Task<SavedReview.Summary?> FindReview(string pdf)
    {
        await loading;
        return await Task.Run(() => ReviewStore.Find(pdf, Reviews));
    }

    /// Goes on with a saved review. `pdf` is where its PDF is now, if the user opened that.
    public async Task Resume(SavedReview.Summary review, string? pdf = null)
    {
        if (IsRunning) return;
        if (saving is not null) await saving;
        try { await Show(review.Path, pdf); }
        catch (Exception e) { Fail(e.Message); }
    }

    async Task Show(string path, string? pdf)
    {
        var open = await Task.Run(() => ReviewStore.Open(path, pdf));
        var saved = open.Saved;
        if (Current is Phase.Running) return;
        Fixes = new Fixes(saved.Review, saved.Model, null, saved.Cost, saved.Unchecked, null);
        (reader, file, IsReviewingFixes) = (saved.Reader, open.File, true);
        Set(new Phase.Finished(open.Result, open.Pdf, TimeSpan.FromSeconds(saved.Book.Seconds)));
        if (!open.IsInBook) Save();
    }

    public void Remove(SavedReview.Summary review)
    {
        try
        {
            ReviewStore.Remove(review.Path);
            Reviews = Reviews.Where(r => r.Path != review.Path).ToList();
            Changed?.Invoke();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Fail(e.Message); }
    }

    // MARK: Decisions

    public void SetApplied(bool isApplied, int change) => Review(r => r.SetApplied(isApplied, change));
    public void UndoAllFixes() => Review(r => r.UndoAll());
    public void PutBackFixes() => Review(r => r.ApplySupported());

    void Review(Func<AIReview, AIReview> decide)
    {
        if (Fixes is null) return;
        Fixes = Fixes with { Review = decide(Fixes.Review) };
        file?.Decide(Fixes.Review);
        Changed?.Invoke();
        Save();
    }

    public void ReviewFixes(bool show)
    {
        IsReviewingFixes = show && Fixes is not null;
        Changed?.Invoke();
    }

    public void DismissFixFailure() => FixFailure = null;

    void Fail(string message)
    {
        FixFailure = message;
        Changed?.Invoke();
    }

    /// Writes the reviewed text into the book. Clicks made while one save runs share the next.
    void Save()
    {
        if (file?.TakeFailure() is { } failure) Fail($"Barg can’t save this review, so it’ll be lost when you close Barg. {failure}");
        if (!isSaving) saving = SaveReview();
    }

    async Task SaveReview()
    {
        isSaving = true;
        try
        {
            AIReview? saved = null;
            while (Fixes is { Review: var review } && review != saved && Current is Phase.Finished { Result: var result, Pdf: var pdf })
            {
                saved = review;
                try
                {
                    var corrected = await Task.Run(() => result.ReplacingText(review.Pages, pdf));
                    if (Current is not Phase.Finished current || current.Result.Output != corrected.Output) return;  // another book by now
                    Set(current with { Result = corrected });
                    if (Fixes?.Review == review) file?.SavedBook();
                }
                catch (Exception e) { Fail(e is UnauthorizedAccessException ? "The EPUB couldn’t be saved. It may be open in another app." : e.Message); }
            }
        }
        finally { isSaving = false; }
    }

    /// The finished book once the latest decisions about its changes are in it.
    public async Task<ConversionResult?> SavedResult()
    {
        if (saving is not null) await saving;
        return (Current as Phase.Finished)?.Result;
    }

    public void Reset()
    {
        if (!IsRunning) Set(new Phase.Idle());
    }

    /// Closes the loaded models, so their files can be deleted. Not while converting.
    public void ReleaseModels()
    {
        if (IsRunning) return;
        loaded?.Converter.Dispose();
        loaded = null;
    }

    public void Dispose()
    {
        cancellation?.Cancel();
        if (!IsRunning) ReleaseModels();
    }

    /// Loading the models takes a moment, so it happens once (again only if the reader changes),
    /// on the conversion's thread.
    Converter LoadConverter(InstalledModels models, bool fastReader)
    {
        if (loaded is { } l && l.Models == models.Directory && l.FastReader == fastReader) return l.Converter;
        loaded?.Converter.Dispose();
        var converter = new Converter(models, fastReader);
        loaded = (converter, models.Directory, fastReader);
        return converter;
    }

    void Advance(int run, ConversionStage stage)
    {
        if (run != generation || Current is not Phase.Running { Run: var current }) return;
        bool sameKind = current.Stage?.GetType() == stage.GetType();
        Set(new Phase.Running(current with { Stage = stage, StageStarted = sameKind ? current.StageStarted : DateTime.UtcNow }));
    }

    void Set(Phase phase)
    {
        Current = phase;
        Changed?.Invoke();
    }

    void Post(Action action)
    {
        if (context is null) action();
        else context.Post(_ => action(), null);
    }

    /// `book.epub` beside `book.pdf`, or `book 2.epub` and so on if that name is taken.
    public static string AvailableOutput(string pdf)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(pdf))!, name = Path.GetFileNameWithoutExtension(pdf);
        string candidate = Path.Combine(folder, $"{name}.epub");
        for (int n = 2; File.Exists(candidate); n++) candidate = Path.Combine(folder, $"{name} {n}.epub");
        return candidate;
    }
}

/// A run of "Fix with AI". `Progress` is null until the book's text is ready to send.
public sealed record FixRun(AIService Service, DateTime Started)
{
    public AIProgress? Progress { get; init; }
    public bool IsStopping { get; init; }
}

/// `Model` checked the book last. `Service` is asked for the rest; null for a review from before Barg was opened.
/// `Cost` is null when the model's prices aren't known.
public sealed record Fixes(AIReview Review, string Model, AIService? Service, double? Cost, List<int> Unchecked, AIError? Problem);

/// What the AI screens need to know about the open book.
public sealed record FixableBook(string Title, List<OcrPage> Pages, ReadingModel Reader)
{
    /// Pages with text: the others aren't sent.
    public int PageCount { get; } = AIModels.PagesToSend(Pages);
}

/// The steps the window shows while converting.
public enum RunStep { Reading, Spelling, Writing }

/// A conversion in progress: its latest stage and when that kind of stage began (for time estimates).
public sealed record Run(string Pdf, bool ChecksSpelling)
{
    public ConversionStage? Stage { get; init; }
    public DateTime StageStarted { get; init; } = DateTime.UtcNow;

    public IReadOnlyList<RunStep> Steps => ChecksSpelling ? [RunStep.Reading, RunStep.Spelling, RunStep.Writing] : [RunStep.Reading, RunStep.Writing];

    public RunStep Step => Stage switch
    {
        ConversionStage.CheckingSpelling => RunStep.Spelling,
        ConversionStage.WritingBook => RunStep.Writing,
        _ => RunStep.Reading,
    };

    /// What the current step is doing; `Fraction` is null when the stage has no count.
    public (string Text, double? Fraction, string? Remaining) Detail(DateTime now) => Stage switch
    {
        null => ("Loading the reading model…", null, null),
        // BargCore places footnote markers and finds Latin lines before it reports again.
        ConversionStage.Recognizing r when r.Page == r.Of => ("Finding footnotes and Latin text…", null, null),
        ConversionStage.Recognizing r => ($"Page {r.Page} of {r.Of}", (double)r.Page / r.Of, Remaining(r.Page, r.Of, now - StageStarted)),
        ConversionStage.ReadingLatin l => ($"Latin line {l.Line} of {l.Of}", (double)l.Line / l.Of, Remaining(l.Line, l.Of, now - StageStarted)),
        ConversionStage.CheckingSpelling s => ($"Page {s.Page} of {s.Of}", (double)s.Page / s.Of, Remaining(s.Page, s.Of, now - StageStarted)),
        _ => ("Laying out chapters and footnotes…", null, null),
    };

    /// Time left in this stage, from its pace so far. Hidden until there's enough to go on.
    public static string? Remaining(int done, int count, TimeSpan elapsed)
    {
        if (done < 3 || elapsed.TotalSeconds < 2 || done >= count) return null;
        double seconds = elapsed.TotalSeconds / done * (count - done);
        if (seconds < 5) return "Almost done";
        // Steps of five seconds, so the estimate doesn't flicker with every page.
        double rounded = Math.Ceiling(seconds / 5) * 5;
        static string Units(double value, string unit) => value == 1 ? $"1 {unit}" : $"{value} {unit}s";
        string left = rounded switch
        {
            < 60 => Units(rounded, "second"),
            < 3600 => Units(Math.Round(rounded / 60), "minute"),
            _ => Units(Math.Round(rounded / 3600), "hour"),
        };
        return $"About {left} left";
    }
}
