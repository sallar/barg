using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BargCore;

/// What a page's text looks like to an AI model, and where its answer fits in the line again.
/// Matching follows the test of the feature (docs/DEVELOPMENT.md), so its results still apply.
static class AIText
{
    /// One numbered line per line of the page; empty when there's nothing to read.
    public static string Prompt(OcrPage page) =>
        page.Lines.Any(l => !string.IsNullOrWhiteSpace(l.Text))
            ? string.Join('\n', page.Lines.Select((line, i) => $"{i + 1}: {Visible(line.Text)}"))
            : "";

    /// The line without the private character that stands where a raised note number was. Models would
    /// trip over it, and the line readers can't score it.
    public static string Visible(string text) => text.Replace(Layout.Superscript.ToString(), "");

    /// Digits and letters that look the same are the same when looking for a word.
    static int Folded(int s) => s switch
    {
        >= '0' and <= '9' => s - '0' + 0x6F0,
        >= 0x660 and <= 0x669 => s - 0x660 + 0x6F0,
        'ي' => 'ی',
        'ك' => 'ک',
        _ => s,
    };

    /// The text to look in, with each character's place in `text`: runs of spaces are one space, note
    /// marks are left out.
    static (List<int> Scalars, List<int> Places) Searchable(int[] text)
    {
        List<int> scalars = [], places = [];
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == Layout.Superscript) continue;
            bool isSpace = Scalars.IsWhiteSpace(text[i]);
            if (isSpace && (scalars.Count == 0 || scalars[^1] == ' ')) continue;
            scalars.Add(isSpace ? ' ' : Folded(text[i]));
            places.Add(i);
        }
        if (scalars.Count > 0 && scalars[^1] == ' ') { scalars.RemoveAt(scalars.Count - 1); places.RemoveAt(places.Count - 1); }
        return (scalars, places);
    }

    static bool IsInsideWord(int s) =>
        s == '_' || s == SpellingCheck.Zwnj || s is >= 0x64B and <= 0x655 or 0x670
        || Rune.IsLetter(new Rune(s)) || Rune.IsNumber(new Rune(s));

    /// Not control, private or invisible formatting characters (but the joiners are Persian spelling).
    static bool BelongsInBook(int s) => Rune.GetUnicodeCategory(new Rune(s)) switch
    {
        UnicodeCategory.Control or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.Surrogate => false,
        UnicodeCategory.Format => s is SpellingCheck.Zwnj or 0x200D,
        _ => true,
    };

    /// Where a proposed change goes in `line` (offsets of Unicode scalars), and its new text. null when it
    /// changes nothing, holds characters that don't belong in a book, or names anything but whole words
    /// that are in the line exactly once.
    public static (int Start, int End, string New)? Place(AIProposal proposal, string line)
    {
        var old = Searchable(Scalars.Of(proposal.Old)).Scalars;
        string replacement = Layout.CollapseWhitespace(proposal.New);
        var scalars = Scalars.Of(replacement);
        if (old.Count == 0 || scalars.Length == 0 || Searchable(scalars).Scalars.SequenceEqual(old) || !scalars.All(BelongsInBook)) return null;
        var (text, places) = Searchable(Scalars.Of(line));
        int? found = null;
        for (int start = 0; start + old.Count <= text.Count; start++)
        {
            int end = start + old.Count;
            if (!text.Skip(start).Take(old.Count).SequenceEqual(old)) continue;
            if (start > 0 && IsInsideWord(text[start - 1]) || end < text.Count && IsInsideWord(text[end])) continue;
            if (found is not null) return null;
            found = start;
        }
        return found is { } at ? (places[at], places[at + old.Count - 1] + 1, replacement) : null;
    }

    /// `line` with `replacement` in place of `start`..`end`. Note marks inside the range stay, after the new text.
    public static int[] Replacing(int start, int end, int[] line, string replacement) =>
        [.. line[..start], .. Scalars.Of(replacement), .. line[start..end].Where(s => s == Layout.Superscript), .. line[end..]];
}

/// A change as the AI model wrote it: nothing about it can be trusted yet. `Line` is 1-based, as in the prompt.
sealed record AIProposal(int Line, string Old, string New)
{
    /// The changes in a model's answer. Entries that aren't a line number and two texts are left out;
    /// null when the answer isn't a list of changes at all.
    public static List<AIProposal>? List(string answer)
    {
        try
        {
            using var json = JsonDocument.Parse(answer);
            if (json.RootElement.Get("changes") is not { ValueKind: JsonValueKind.Array } changes) return null;
            var proposals = new List<AIProposal>();
            foreach (var change in changes.EnumerateArray())
                if (change.Get("line") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out int line)
                    && change.Text("old") is { } old && change.Text("new") is { } replacement)
                    proposals.Add(new AIProposal(line, old, replacement));
            return proposals;
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }  // half of a surrogate pair
    }
}

/// A change to one line of the book that the AI proposed and the page image was asked about.
/// `Start`..`End` are Unicode scalars of the line as it was before any change. `ImageDelta` is how much less
/// likely the line image finds the new text (log-probability, nats), null when the reading model can't tell.
/// `IsSupported`: the page image supports it; the others are only suggestions.
public sealed record AIChange(int Page, int Line, int Start, int End, string Old, string New, double? ImageDelta, bool IsSupported)
{
    public int Id { get; init; }
    /// In the book now.
    public bool IsApplied { get; init; }

    internal bool Overlaps(AIChange other) => Page == other.Page && Line == other.Line && Start < other.End && other.Start < End;

    /// Checks a page's proposals against the page: each on its own, against the line as it was read.
    internal static List<AIChange> Checked(List<AIProposal> proposals, OcrPage page, int index, Func<PageImage> image, ISpellingReader reader, double margin)
    {
        var lines = new Dictionary<int, (LineReader.Frames Frames, double Score)>();
        var changes = new List<AIChange>();
        PageImage? rendered = null;
        foreach (var proposal in proposals)
        {
            int li = proposal.Line - 1;
            if (li < 0 || li >= page.Lines.Count || AIText.Place(proposal, page.Lines[li].Text) is not var (start, end, replacement)) continue;
            if (changes.Any(c => c.Line == li && c.Start == start && c.End == end && c.New == replacement)) continue;
            var text = Scalars.Of(page.Lines[li].Text);
            double Score(int[] scalars, LineReader.Frames frames) => reader.Score(frames, scalars.Where(s => s != Layout.Superscript).ToArray());
            if (!lines.TryGetValue(li, out var line))
            {
                var frames = reader.Read(rendered ??= image(), page.Lines[li].Box);
                lines[li] = line = (frames, Score(text, frames));
            }
            double delta = Score(AIText.Replacing(start, end, text, replacement), line.Frames) - line.Score;
            double? imageDelta = double.IsFinite(delta) ? delta : null;  // one of the texts has a character the reader doesn't know
            changes.Add(new AIChange(index, li, start, end, AIText.Visible(Scalars.String(text[start..end])), replacement, imageDelta, imageDelta >= -margin));
        }
        return changes;
    }
}

/// A book's text as it was read, the changes the AI proposed, and which of them are in the book.
/// The text with changes is always worked out from the original, so each can be undone on its own.
public sealed class AIReview(List<OcrPage> original, IReadOnlyList<AIChange>? changes = null)
{
    public List<OcrPage> Original { get; } = original;
    public IReadOnlyList<AIChange> Changes { get; } = changes ?? [];

    public int Applied => Changes.Count(c => c.IsApplied);

    /// With more checked changes, in page order. Those the page supports go into the book, the others wait.
    internal AIReview Adding(IEnumerable<AIChange> more)
    {
        var all = Changes.ToList();
        foreach (var change in more)
            all.Add(change with { Id = all.Count, IsApplied = change.IsSupported && !all.Any(c => c.IsApplied && c.Overlaps(change)) });
        return new AIReview(Original, all);
    }

    /// Two answers for the same words: the one just chosen replaces the other.
    public AIReview SetApplied(bool isApplied, int id) => new(Original, Changes.Select(c =>
        c.Id == id ? c with { IsApplied = isApplied } : isApplied && c.Overlaps(Changes[id]) ? c with { IsApplied = false } : c).ToList());

    /// Exactly these are in the book, as it was saved.
    internal AIReview SetApplied(HashSet<int> ids) => new(Original, Changes.Select(c => c with { IsApplied = ids.Contains(c.Id) }).ToList());

    public AIReview UndoAll() => new(Original, Changes.Select(c => c with { IsApplied = false }).ToList());

    /// Back to how the run left the book: the changes the page supports, and no suggestions.
    public AIReview ApplySupported() => new AIReview(Original).Adding(Changes);

    /// The pages with the applied changes.
    public List<OcrPage> Pages
    {
        get
        {
            var applied = Changes.Where(c => c.IsApplied).ToLookup(c => (c.Page, c.Line));
            return Original.Select((page, p) => new OcrPage
            {
                Width = page.Width,
                Height = page.Height,
                Lines = page.Lines.Select((line, l) => new OcrLine { Box = line.Box, Confidence = line.Confidence, Text = Text(line.Text, applied[(p, l)]) }).ToList(),
            }).ToList();
        }
    }

    /// The line around a change, with the other changes that are in the book.
    public (string Before, string After) Context(AIChange change)
    {
        var text = Scalars.Of(Original[change.Page].Lines[change.Line].Text);
        var others = Changes.Where(c => c.IsApplied && c.Page == change.Page && c.Line == change.Line && !c.Overlaps(change)).ToList();
        return (AIText.Visible(Text(Scalars.String(text[..change.Start]), others.Where(c => c.End <= change.Start))),
                AIText.Visible(Text(Scalars.String(text[change.End..]), others.Where(c => c.Start >= change.End), change.End)));
    }

    /// `text`, which starts at scalar `start` of its line, with `changes`. Last first, so the earlier ranges stay right.
    static string Text(string text, IEnumerable<AIChange> changes, int start = 0) =>
        Scalars.String(changes.OrderByDescending(c => c.Start).Aggregate(Scalars.Of(text), (line, c) => AIText.Replacing(c.Start - start, c.End - start, line, c.New)));
}

/// Reading JSON from a service: what isn't there, or isn't an object, is null.
static class JsonReading
{
    public static JsonElement? Get(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    public static JsonElement? Get(this JsonElement? element, string name) => element?.Get(name);

    public static string? Text(this JsonElement element, string name) =>
        element.Get(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public static IEnumerable<JsonElement> Items(this JsonElement? element, string name) =>
        element.Get(name) is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray() : [];

    public static long Count(this JsonElement? element, string name) =>
        element.Get(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out long count) ? count : 0;
}
