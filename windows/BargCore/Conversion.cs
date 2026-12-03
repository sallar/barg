using System.Diagnostics;

namespace BargCore;

/// One PDF → EPUB conversion at a time, for the app's window; the EPUB is saved next to the PDF.
/// Port of the Mac app's `Conversion`. `Changed` is raised on the thread that made this object
/// (the window's UI thread in the app).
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

    public Phase Current { get; private set; } = new Phase.Idle();
    public bool IsRunning => Current is Phase.Running;
    public event Action? Changed;

    public void Convert(string pdf, InstalledModels models, bool checkSpelling, bool fastReader)
    {
        if (IsRunning) return;
        int run = ++generation;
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

    public void Cancel() => cancellation?.Cancel();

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
