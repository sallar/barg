using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BargCore;

// "Fix with AI" reviews are kept on this PC, so closing the app or a crash doesn't cost another run.
// Port of the Mac app's `SavedReview.swift`, with the same file format.
//
// One file per book with a JSON object on each line. Lines are only ever added: a crash can spoil the last
// one at most, and a line that can't be read is skipped. The first two hold the book and its text as it was
// read; then each checked page, each decision. The user's key is never there.

/// One line of the file, except for the book's text.
sealed record ReviewEntry
{
    public static readonly JsonSerializerOptions Options = new(BargJson.Options) { WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public SavedBook? Book { get; init; }
    public RunStart? Run { get; init; }
    public int? Page { get; init; }
    public List<Change>? Changes { get; init; }
    /// What the run has cost so far, in US dollars; missing when the model's prices aren't known.
    public double? Cost { get; init; }
    /// Every change the user wants in the book now, by its number in the review.
    public List<int>? Applied { get; init; }
    /// The EPUB has everything up to here.
    public bool? IsInBook { get; init; }
    /// Where the files are, when that isn't where the first line says.
    public string? Pdf { get; init; }
    public string? Epub { get; init; }

    /// `StartsOver`: from the text as it was read, without the changes of earlier runs.
    public sealed record RunStart(string Model, bool StartsOver);

    public sealed record Change(int Line, int Start, int End, string Old, string New, double? ImageDelta, bool IsSupported);

    public sealed record BookText(List<OcrPage> Pages, List<Correction> Corrections);

    /// What a line says; null when it was cut off.
    public static T? Read<T>(string line) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(line, Options); }
        catch (JsonException) { return null; }
    }
}

/// What a saved review is about. The size and the hash find the book again when its PDF was moved or renamed.
public sealed record SavedBook(int Version, string Title, string Pdf, string Epub, long PdfSize, string PdfHash, string Reader, int PagesToSend, double Seconds)
{
    internal const int CurrentVersion = 1;

    internal static SavedBook Of(ConversionResult result, string pdf, ReadingModel reader, TimeSpan duration) =>
        new(CurrentVersion, result.Title, Path.GetFullPath(pdf), Path.GetFullPath(result.Output), new FileInfo(pdf).Length, Hash(pdf),
            BargJson.ReaderName(reader), AIModels.PagesToSend(result.Pages), duration.TotalSeconds);

    internal static string Hash(string pdf)
    {
        using var file = File.OpenRead(pdf);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }
}

/// Writes one book's review as it happens.
public sealed class ReviewFile
{
    readonly Lock gate = new();
    string unwritten;  // starts with the book and its text; what couldn't be written goes with the next line
    string? run;       // until its first page is checked: a run that gets nowhere leaves no trace
    string? failure;
    bool hasFailed;

    internal ReviewFile(string path, string start = "") => (Path, unwritten) = (path, start);

    public string Path { get; }

    /// Why the review couldn't be saved, told once.
    public string? TakeFailure()
    {
        lock (gate)
        {
            string? told = failure;
            failure = null;
            return told;
        }
    }

    internal void Begin(string model, bool startsOver)
    {
        lock (gate) run = Line(new ReviewEntry { Run = new(model, startsOver) });
    }

    internal void Add(List<AIChange> changes, int page, double? cost)
    {
        lock (gate)
        {
            unwritten += run;
            run = null;
            Write(new ReviewEntry
            {
                Page = page,
                Changes = changes.Select(c => new ReviewEntry.Change(c.Line, c.Start, c.End, c.Old, c.New, c.ImageDelta, c.IsSupported)).ToList(),
                Cost = cost,
            });
        }
    }

    /// Pages that failed can cost something too.
    internal void End(double? cost)
    {
        lock (gate)
        {
            if (run is null && cost is not null) Write(new ReviewEntry { Cost = cost });
            run = null;
        }
    }

    public void Decide(AIReview review) => Write(new ReviewEntry { Applied = review.Changes.Where(c => c.IsApplied).Select(c => c.Id).ToList() });
    public void SavedBook() => Write(new ReviewEntry { IsInBook = true });
    internal void Move(string pdf, string epub) => Write(new ReviewEntry { Pdf = pdf, Epub = epub });

    void Write(ReviewEntry entry)
    {
        lock (gate)
        {
            unwritten += Line(entry);
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                using var file = new FileStream(Path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, bufferSize: 0);
                long end = file.Length;
                file.Position = end;
                try
                {
                    file.Write(System.Text.Encoding.UTF8.GetBytes(unwritten));
                    file.Flush(flushToDisk: true);
                }
                catch
                {
                    file.SetLength(end);
                    throw;
                }
                unwritten = "";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (!hasFailed) failure = e.Message;
                hasFailed = true;
            }
        }
    }

    /// Starts on a new line, so a line that was cut off spoils only itself.
    internal static string Line<T>(T value) => "\n" + JsonSerializer.Serialize(value, ReviewEntry.Options);
}

/// A review as it was when Barg last had it open. A run that was cut short is like one the user stopped.
/// `Model` checked the book last. `IsInBook`: the EPUB has every page and decision.
public sealed record SavedReview(string Path, SavedBook Book, AIReview Review, List<int> Unchecked, string Model, double? Cost,
                                 bool IsInBook, string Pdf, string Epub, List<Correction> Corrections)
{
    public ReadingModel Reader => Book.Reader == "ketab" ? ReadingModel.Ketab : ReadingModel.Bina;

    /// null when the file isn't a whole review.
    internal static SavedReview? Read(string path)
    {
        string[] lines;
        try { lines = File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        if (lines.Length < 3 || ReviewEntry.Read<ReviewEntry>(lines[0])?.Book is not { Version: SavedBook.CurrentVersion, Reader: "bina" or "ketab" } book
            || ReviewEntry.Read<ReviewEntry.BookText>(lines[1]) is not { Pages: { } pages, Corrections: { } corrections }) return null;
        var review = new AIReview(pages);
        var read = new HashSet<int>();
        var found = new SortedDictionary<int, List<AIChange>>();
        var costs = new List<double?>();
        string model = "", pdf = book.Pdf, epub = book.Epub;
        bool isInBook = true;
        // A run adds its changes in page order when it ends, whatever order the pages were done in.
        void EndRun()
        {
            review = review.Adding(found.Values.SelectMany(c => c));
            found.Clear();
        }
        foreach (string line in lines.Skip(2))
        {
            if (ReviewEntry.Read<ReviewEntry>(line) is not { } entry) continue;
            if (entry.Run is { } run)
            {
                EndRun();
                if (run.StartsOver)
                {
                    review = new AIReview(pages);
                    read.Clear();
                    costs.Clear();
                }
                model = run.Model;
                costs.Add(null);
            }
            if (entry.Cost is { } cost && costs.Count > 0) costs[^1] = cost;
            if (entry.Page is { } page && page >= 0 && page < pages.Count)
            {
                var changes = entry.Changes ?? [];
                if (!changes.All(c => c.Line >= 0 && c.Line < pages[page].Lines.Count && c.Start >= 0 && c.Start < c.End
                                      && c.End <= Scalars.Of(pages[page].Lines[c.Line].Text).Length)) return null;  // not this book's
                isInBook = false;
                read.Add(page);
                found[page] = changes.Select(c => new AIChange(page, c.Line, c.Start, c.End, c.Old, c.New, c.ImageDelta, c.IsSupported)).ToList();
            }
            if (entry.Applied is { } applied)
            {
                EndRun();
                isInBook = false;
                review = review.SetApplied(applied.ToHashSet());
            }
            if (entry.IsInBook == true) isInBook = true;
            (pdf, epub) = (entry.Pdf ?? pdf, entry.Epub ?? epub);
        }
        EndRun();
        if (read.Count == 0) return null;
        var missed = Enumerable.Range(0, pages.Count).Where(p => !read.Contains(p) && AIText.Prompt(pages[p]).Length > 0).ToList();
        return new SavedReview(path, book, review, missed, model, costs.Contains(null) ? null : costs.Sum(), isInBook, pdf, epub, corrections);
    }

    /// What a list of reviews shows, without the book's text.
    public sealed record Summary(string Path, SavedBook Book, int Fixes, int Suggestions, int Unchecked)
    {
        public string Title => Book.Title;
        public int PageCount => Book.PagesToSend;
    }

    internal Summary Summarized()
    {
        int fixes = Review.Changes.Count(c => c.IsSupported);
        return new(Path, Book, fixes, Review.Changes.Count - fixes, Unchecked.Count);
    }
}

public sealed class ReviewException(string message) : Exception(message);

/// A saved review with its book, ready to go on.
public sealed record OpenReview(SavedReview Saved, ConversionResult Result, string Pdf, ReviewFile File, bool IsInBook);

/// The folder with the saved reviews. They stay until the user removes them: a run was paid for.
public sealed class ReviewStore(string folder)
{
    public static string DefaultFolder => Path.Combine(Path.GetDirectoryName(ModelStore.DefaultRoot)!, "Reviews");

    /// A file for a book that was just converted. It's on disk once the first page is checked.
    public ReviewFile Start(ConversionResult result, string pdf, ReadingModel reader, TimeSpan duration) =>
        new(Path.Combine(folder, $"{Guid.NewGuid()}.jsonl"),
            ReviewFile.Line(new ReviewEntry { Book = SavedBook.Of(result, pdf, reader, duration) }) + ReviewFile.Line(new ReviewEntry.BookText(result.Pages, result.Corrections)));

    /// The last one worked on first.
    public List<SavedReview.Summary> List()
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateFiles("*.jsonl").OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => SavedReview.Read(f.FullName)?.Summarized()).OfType<SavedReview.Summary>().ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// The review of this very PDF, wherever it is now and whatever it's called.
    public static SavedReview.Summary? Find(string pdf, IReadOnlyList<SavedReview.Summary> reviews)
    {
        try
        {
            long size = new FileInfo(pdf).Length;
            var candidates = reviews.Where(r => r.Book.PdfSize == size).ToList();
            if (candidates.Count == 0) return null;
            string hash = SavedBook.Hash(pdf);
            return candidates.FirstOrDefault(r => r.Book.PdfHash == hash);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// `pdf` is where the PDF is now, if that's known. An EPUB that's gone will be written again beside the PDF.
    public static OpenReview Open(string path, string? pdf = null)
    {
        var saved = SavedReview.Read(path) ?? throw new ReviewException("The saved review can’t be read.");
        string source = Path.GetFullPath(pdf ?? saved.Pdf);
        if (!File.Exists(source))
            throw new ReviewException($"Barg can’t find “{Path.GetFileName(source)}”. If you moved or renamed the PDF, open it with Barg to continue its review.");
        if (SavedBook.Hash(source) != saved.Book.PdfHash) throw PdfException.Changed(source);
        bool hasEpub = File.Exists(saved.Epub);
        string epub = hasEpub ? saved.Epub : Conversion.AvailableOutput(source);
        var file = new ReviewFile(path);
        if (source != saved.Pdf || epub != saved.Epub) file.Move(source, epub);
        var pages = saved.Review.Pages;
        var blocks = Layout.Analyze(pages);
        string title = blocks.FirstOrDefault(b => b.Kind == BlockKind.Title)?.PlainText ?? saved.Book.Title;
        var result = new ConversionResult(epub, title, pages, blocks, new Cleanup { Corrections = saved.Corrections }, 0, 0);
        return new OpenReview(saved, result, source, file, hasEpub && saved.IsInBook);
    }

    public static void Remove(string path) => File.Delete(path);
}
