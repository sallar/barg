using System.Globalization;

namespace BargCore;

/// What the spelling check needs from a line reader: a line's frames, and how likely they are to say a text.
interface ISpellingReader
{
    LineReader.Frames Read(PageImage page, Box box);
    double Score(LineReader.Frames frames, int[] text);
}

/// One word the spelling check changed.
public sealed record Correction(int Page, int Line, string Old, string New, double ImageDelta);

/// Free, offline spelling correction that asks the OCR model, not a language model
/// (port of `pdf2epub/correct.py`).
///
/// Each word that isn't a known Persian word is compared with the known words one edit away.
/// Every candidate goes back to the line reader: how likely is the line image to say this? A
/// candidate wins only if the image supports it almost as well as the original reading, so the
/// dictionary proposes and the page decides.
static class SpellingCheck
{
    public const int Zwnj = 0x200C;
    static readonly HashSet<int> Letters = [.. Scalars.Of("ابپتثجچحخدذرزژسشصضطظعغفقکگلمنوهیآأئؤةءيك"), Zwnj];
    static readonly int[] Alphabet = [.. Scalars.Of("ابپتثجچحخدذرزژسشصضطظعغفقکگلمنوهیآئ"), Zwnj];
    const double MinimumZipf = 2.5;       // a candidate must be at least this common (Zipf scale)
    const double MinimumZipfShort = 4.0;  // ... and short candidates (3 letters or fewer) much more common
    const int MinimumLength = 3;          // shorter readings have too many neighbours to correct safely
    const double Margin = 4.0;            // how much less likely (nats) the image may find a candidate
    internal const int BookMinimumCount = 3;  // a word the book uses this often, read confidently, is known
    const double BookConfidence = 0.95;

    /// Corrects `pages` in place, re-rendering only pages that have suspect words, a few pages at once.
    public static async Task<List<Correction>> Run(List<OcrPage> pages, PdfSource pdf, double dpi, ISpellingReader reader,
                                                   int pagesInFlight, Action<int> progress, CancellationToken cancellation)
    {
        var lexicon = LexiconFor(BookWords(pages));
        var corrections = new List<Correction>[pages.Count];
        int done = 0;
        await Parallel.ForAsync(0, pages.Count, new ParallelOptions { MaxDegreeOfParallelism = pagesInFlight, CancellationToken = cancellation },
            (index, token) =>
            {
                var page = pages[index];
                var suspects = page.Lines.Select((line, li) =>
                {
                    var text = Scalars.Of(line.Text);
                    return (li, Words(text).Where(r => r.End - r.Start >= MinimumLength && !InsideMarks(text, r)
                                                       && !lexicon.IsKnown(text[r.Start..r.End])).ToList());
                }).Where(s => s.Item2.Count > 0).ToList();
                // Only pages with suspects are rendered at all.
                corrections[index] = suspects.Count == 0 ? [] : Correct(page, index, suspects, pdf.Render(index, dpi), reader, lexicon, token);
                progress(Interlocked.Increment(ref done));
                return ValueTask.CompletedTask;
            });
        return corrections.SelectMany(c => c).ToList();
    }

    static List<Correction> Correct(OcrPage page, int index, List<(int Line, List<(int Start, int End)> Ranges)> suspects, PageImage image,
                                    ISpellingReader reader, Lexicon lexicon, CancellationToken cancellation)
    {
        var corrections = new List<Correction>();
        foreach (var (li, ranges) in suspects)
        {
            cancellation.ThrowIfCancellationRequested();
            var frames = reader.Read(image, page.Lines[li].Box);
            var text = Scalars.Of(page.Lines[li].Text).ToList();
            double baseScore = reader.Score(frames, [.. text]);
            // Right to left in the string keeps the earlier ranges valid.
            foreach (var (start, end) in Enumerable.Reverse(ranges))
            {
                var word = text.GetRange(start, end - start).ToArray();
                int[]? best = null;
                double bestScore = double.NegativeInfinity;
                foreach (var candidate in Candidates(word, lexicon))
                {
                    var changed = new List<int>(text);
                    changed.RemoveRange(start, end - start);
                    changed.InsertRange(start, candidate);
                    double delta = reader.Score(frames, [.. changed]) - baseScore;
                    double score = delta + lexicon.Zipf(candidate);
                    if (delta >= -Margin && score > bestScore) (best, bestScore) = (candidate, score);
                }
                if (best is null) continue;
                text.RemoveRange(start, end - start);
                text.InsertRange(start, best);
                baseScore = reader.Score(frames, [.. text]);
                corrections.Add(new Correction(index, li, Scalars.String(word), Scalars.String(best),
                                               Math.Round((bestScore - lexicon.Zipf(best)) * 100, MidpointRounding.AwayFromZero) / 100));
            }
            page.Lines[li].Text = Scalars.String(text);
        }
        return corrections;
    }

    const double JunkConfidence = 0.85;  // stamps, seals, handwriting: read with low confidence ...
    const double JunkKnownShare = 0.5;   // ... and mostly not words

    /// Vowel marks, shadda, hamza above and below: part of a word, but word lists are written without them.
    internal static bool IsVowelMark(int s) => s is >= 0x64B and <= 0x652 or 0x654 or 0x655 or 0x670;

    internal static int[] WithoutMarks(int[] word) => word.Any(IsVowelMark) ? word.Where(s => !IsVowelMark(s)).ToArray() : word;

    /// A fragment of a word with a vowel mark inside it («بن» of «بنّایی»): not a word on its own,
    /// so not a spelling suspect. A mark at the end of a word («مثلاً») doesn't count.
    internal static bool InsideMarks(int[] text, (int Start, int End) word)
    {
        int after = word.End;
        while (after < text.Length && IsVowelMark(text[after])) after++;
        if (after > word.End && after < text.Length && Letters.Contains(text[after])) return true;
        return word.Start > 0 && IsVowelMark(text[word.Start - 1]);
    }

    /// The words of confidently read lines, counted: the book's own vocabulary (without vowel
    /// marks when `bare`, as the junk filter counts them).
    internal static Dictionary<string, int> BookWords(List<OcrPage> pages, bool bare = false)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in pages.SelectMany(p => p.Lines).Where(l => l.Confidence >= BookConfidence))
        {
            var text = Scalars.Of(line.Text);
            foreach (var (start, end) in Words(text))
            {
                string word = Scalars.String(bare ? WithoutMarks(text[start..end]) : text[start..end]);
                counts[word] = counts.GetValueOrDefault(word) + 1;
            }
        }
        return counts;
    }

    internal static Lexicon LexiconFor(Dictionary<string, int> counts) =>
        new(counts.Where(c => c.Value >= BookMinimumCount).Select(c => c.Key).ToHashSet(StringComparer.Ordinal));

    /// Removes lines that are stamps, library seals or handwriting rather than printed text: low
    /// OCR confidence and mostly unknown words. Returns how many.
    public static int DropJunk(List<OcrPage> pages)
    {
        var lexicon = LexiconFor(BookWords(pages, bare: true));
        int dropped = 0;
        foreach (var page in pages)
        {
            dropped += page.Lines.RemoveAll(line =>
            {
                var text = Scalars.Of(line.Text);
                var words = Words(text).Where(r => r.End - r.Start > 1).ToList();
                double known = words.Count == 0 ? 0 : (double)words.Count(r => lexicon.IsKnown(text[r.Start..r.End])) / words.Count;
                return line.Confidence < JunkConfidence && known < JunkKnownShare;
            });
        }
        return dropped;
    }

    /// Merges each line's marker re-read into its text (Bina), or writes in the numbers read at its
    /// marks (Ketab). Returns how many markers were placed.
    public static int PlaceMarkers(List<OcrPage> pages)
    {
        var counts = BookWords(pages);
        var lexicon = LexiconFor(counts);
        bool IsRealWord(int[] w) => lexicon.Zipf(w) > 0 || counts.GetValueOrDefault(Scalars.String(w)) >= BookMinimumCount;
        int markers = 0;
        foreach (var page in pages)
        {
            // Ketab's numbers: only on a page with a numbered note at its foot (not an index page's «تهران ۱۴۶»).
            var lines = page.Lines;
            if (!lines.Skip(lines.Count / 2).Any(l => Layout.NoteStart.IsMatch(l.Text))) continue;
            foreach (var line in lines)
            {
                if (line.NumberedReading is not { } numbered) continue;
                if (NoteMarkers.PlaceNumbers(numbered.Text, line.Text, numbered.Numbers) is not { } placed) continue;
                line.Text = placed;
                markers += numbered.Numbers.Count;
            }
        }
        foreach (var line in pages.SelectMany(p => p.Lines))
        {
            if (line.MarkedReading is not { } reading) continue;
            var text = NoteMarkers.Merge(line.Text, reading, IsRealWord);
            if (text is null || text == line.Text) continue;
            line.Text = text;
            markers += text.Count(c => c == Layout.Superscript);
        }
        return markers;
    }

    /// Known words one edit away, in a fixed order so ties resolve the same way every run.
    internal static List<int[]> Candidates(int[] word, Lexicon lexicon)
    {
        var edits = new HashSet<int[]>(ScalarsComparer.Instance);
        for (int i = 0; i <= word.Length; i++)
        {
            var a = word[..i];
            var b = word[i..];
            if (b.Length > 0)
            {
                edits.Add([.. a, .. b[1..]]);  // delete (a kashida read as an extra س)
                foreach (var c in Alphabet)
                {
                    if (c != b[0]) edits.Add([.. a, c, .. b[1..]]);  // substitute (dots, ئ read as ن)
                }
            }
            foreach (var c in Alphabet) edits.Add([.. a, c, .. b]);  // insert (a letter lost in a kashida)
        }
        return edits.Where(c =>
            c.Length >= MinimumLength && c[0] != Zwnj && c[^1] != Zwnj
            && lexicon.Zipf(c) >= (c.Count(s => s != Zwnj) <= 3 ? MinimumZipfShort : MinimumZipf))
            .OrderBy(c => c, CodePointOrder.Instance).ToList();
    }

    /// Ranges of maximal runs of Persian letters and zero-width non-joiners.
    public static List<(int Start, int End)> Words(int[] text)
    {
        var ranges = new List<(int Start, int End)>();
        int? start = null;
        for (int i = 0; i < text.Length; i++)
        {
            if (Letters.Contains(text[i])) start ??= i;
            else if (start is { } s0) { ranges.Add((s0, i)); start = null; }
        }
        if (start is { } s1) ranges.Add((s1, text.Length));
        return ranges;
    }

    /// Lexicographic order by code point, as Python compares strings.
    sealed class CodePointOrder : IComparer<int[]>
    {
        public static readonly CodePointOrder Instance = new();
        public int Compare(int[]? x, int[]? y) => x.AsSpan().SequenceCompareTo(y);
    }
}

/// wordfreq's Persian word list (CC BY-SA 4.0), plus the words the book itself uses often.
sealed class Lexicon(HashSet<string> book)
{
    static readonly HashSet<string> Joined = ["و", "را", "به", "ب", "که", "از", "در", "با", "تا", "هم", "این", "آن"];  // older books join these to the next word
    static readonly int[][] Prefixes = new[] { "نمی", "می", "بی", "ن", "ب" }.Select(Scalars.Of).ToArray();
    static readonly int[][] Suffixes = new[] { "هایشان", "هایمان", "هایتان", "هایی", "های", "ها", "یشان", "یمان", "ترین", "تر", "شان", "مان", "تان",
                                               "ای", "ی", "ات", "ان", "ین", "ند", "ید", "یم", "م", "ت", "ش", "ه", "را" }.Select(Scalars.Of).ToArray();

    /// Loaded once, on first use; the file is embedded in the library.
    static readonly Lazy<Dictionary<string, double>> WordList = new(() =>
    {
        using var stream = typeof(Lexicon).Assembly.GetManifestResourceStream("wordfreq-fa.tsv")!;
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        var words = new Dictionary<string, double>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } row)
        {
            if (row.Length == 0) continue;
            var fields = row.Split('\t');
            words[fields[0]] = double.Parse(fields[1], CultureInfo.InvariantCulture);
        }
        return words;
    });

    public double Zipf(int[] word)
    {
        word = SpellingCheck.WithoutMarks(word);  // word lists are written without vowel marks
        var words = WordList.Value;
        return Math.Max(words.GetValueOrDefault(Scalars.String(word)),
                        words.GetValueOrDefault(Scalars.String(word.Where(s => s != SpellingCheck.Zwnj))));
    }

    bool IsCommon(int[] word, double zipf) => Zipf(word) >= zipf || book.Contains(Scalars.String(word));

    public bool IsKnown(int[] word)
    {
        word = SpellingCheck.WithoutMarks(word);
        if (book.Contains(Scalars.String(word)) || Zipf(word) > 0) return true;
        var bare = word.Where(s => s != SpellingCheck.Zwnj).ToArray();
        // Two words printed without a space, as older typesetting often does: «وانتقام», «راکشت», «ازسه».
        for (int i = 1; i < Math.Max(1, bare.Length); i++)
        {
            int[] a = bare[..i], b = bare[i..];
            if ((Joined.Contains(Scalars.String(a)) || Zipf(a) >= 3.5) && b.Length >= 2 && IsCommon(b, 3)) return true;
        }
        // A known stem with common prefixes and suffixes.
        foreach (var prefix in Prefixes.Prepend([]))
        {
            if (!bare.AsSpan().StartsWith(prefix)) continue;
            var stem = bare[prefix.Length..];
            foreach (var suffix in Suffixes.Prepend([]))
            {
                if (!stem.AsSpan().EndsWith(suffix) || stem.Length - suffix.Length < 2) continue;
                if (!(prefix.Length == 0 && suffix.Length == 0) && IsCommon(stem[..^suffix.Length], 3)) return true;
            }
        }
        return false;
    }
}
