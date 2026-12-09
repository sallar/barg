using System.Text.RegularExpressions;

namespace BargCore;

public enum BlockKind
{
    Title, Heading, P, Center,
    Ref,   // an index or table-of-contents line
    Note,  // a footnote; `Level` is its number
}

/// A piece of book structure (port of `pdf2epub/layout.py`).
public sealed class Block
{
    public BlockKind Kind { get; internal set; }
    public string Text { get; internal set; } = "";
    public int Page { get; init; }
    public int Level { get; internal set; }  // 1–3 for headings
    internal List<LayoutLine> Lines { get; set; } = [];
    internal string Note { get; init; } = "";  // a note's id, which the text's note references point to

    /// The kind as the prototype's layout JSON writes it.
    public string KindName => Kind.ToString().ToLowerInvariant();

    /// The text without note references, for labels (table of contents, titles, the app's contents list).
    public string PlainText => Layout.CollapseWhitespace(Layout.NoteRef.Replace(Text, ""));
}

sealed record LayoutLine(int Id, int Page, double X0, double Y0, double X1, double Y1, string Text)  // Id: position in the book
{
    public double H => Y1 - Y0;
    public double Cy => (Y0 + Y1) / 2;
}

/// Turns OCR lines (boxes and text, per page) into book structure. Every rule is relative to the
/// body text's line height, so it works at any resolution:
///
/// - Running headers and footers: lines near the top or bottom edge that repeat across pages
///   (ignoring digits), short numbered lines set apart there («مقدمه ۵»), and lone page numbers,
///   are dropped.
/// - Footnotes: numbered lines at the foot of a page, set smaller or apart from the text, become
///   notes; their markers in the text («است.۱», or the marker the OCR step leaves where it erased
///   a superscript) become links.
/// - Headings: lines clearly taller than body text, not full width.
/// - Title page: a first page with no body text; its tallest line is the title.
/// - Paragraphs (right to left): a new paragraph starts when a line is indented from the right
///   margin, when the previous line stopped well short of the left margin, or after a
///   larger-than-usual vertical gap. A paragraph that runs over a page break is joined back.
static partial class Layout
{
    const double Edge = 0.08;            // top/bottom fraction of the page where headers and footers live
    const double RepeatShare = 0.3;      // share of pages a header must appear on
    const double HeadingHeight = 1.25;   // heading if line height ≥ this × body line height
    const double TitleHeight = 2.0;      // top-level heading (h1) at or above this
    const double Indent = 0.8;           // first-line indent, in body line heights
    const double Short = 1.5;            // previous line ends this far before the left margin → paragraph end
    const double Gap = 1.7;              // vertical gap, in median line pitches, that breaks a block
    const double SubheadingHeight = 1.05;  // subheading: one line at least this × body height ...
    const double SubheadingGap = 2.0;      // ... with this × the normal space between lines above and below
    const int TitlePageLines = 12;       // a first page with a heading and at most this many lines is a title page
    const double ReferenceShare = 0.5;   // a page where this share of lines ends in a page number is a TOC or index
    static readonly HashSet<int> SentenceEnd = [.. Scalars.Of(".!?؟:؛،»\"…۰-–—)")];
    const double HeaderRepeat = 3.0;     // an edge line repeated on this many pages is a running header, whatever the book's length
    const double NoteHeight = 0.85;      // footnote lines are set at most this × the page's text line height ...
    /// Left by the OCR step where it erased a superscript note marker.
    public const char Superscript = '';
    /// A link to a note, as layout writes it into block text: U+E001, the note's id, U+E002.
    internal static readonly Regex NoteRef = new("([^]+)", RegexOptions.CultureInvariant);

    static readonly Regex Digits = new("[0-9۰-۹٠-٩]", RegexOptions.CultureInvariant);
    internal static readonly Regex NoteStart = new(@"^\s*([0-9۰-۹]{1,2})\s*[.\-)–]\s*", RegexOptions.CultureInvariant);  // ... or start with «۱.» / «1.»
    const double NotePitch = 0.88;       // ... or their letters are this × narrower than the page's (box heights vary with tall letters) ...
    static readonly Regex NoteInside = new(@"[.)»]\s+[0-9۰-۹]{1,2}\s*\.\s", RegexOptions.CultureInvariant);  // ... or start a note after one ends («است. ۲. نام»)
    static readonly Regex NoteOne = new(@"^\s*ا\s*\.\s", RegexOptions.CultureInvariant);  // «۱.» read as «ا.» at the start of a small line
    static readonly Regex HeadingEnd = new(@"[\s0-9۰-۹\uE000]+$", RegexOptions.CultureInvariant);  // trailing note digits and markers
    static readonly Regex NoteSplit = new(@"(?:^|(?<=\s)|(?<=[^\s0-9۰-۹]))([0-9۰-۹]{1,2})\s*[.,\-)–]\s+", RegexOptions.CultureInvariant);
    static readonly Regex Part = new("^\\s*(قسمت|بخش|دفتر|جلد)[\\s‌]", RegexOptions.CultureInvariant);
    static readonly Regex Chapter = new("^\\s*(فصل|باب|گفتار)[\\s‌]", RegexOptions.CultureInvariant);
    static readonly Regex Label = new("^\\s*(قسمت|بخش|دفتر|جلد|فصل|باب|گفتار)[\\s‌]", RegexOptions.CultureInvariant);
    // «فصل اول», «فصل‌سوم»
    static readonly Regex LabelOnly = new("^\\s*(قسمت|بخش|دفتر|جلد|فصل|باب|گفتار)[\\s‌]*\\S+(\\s+\\S+)?\\s*$", RegexOptions.CultureInvariant);
    static readonly Regex Kashida = new(@"(?<=\S)[_ـ]+(?=\S)|[_ـ]{2,}", RegexOptions.CultureInvariant);  // the reader marks long kashidas as "_"

    static readonly Dictionary<int, int> ArabicToPersian = BuildArabicToPersian();

    static Dictionary<int, int> BuildArabicToPersian()
    {
        var map = new Dictionary<int, int> { ['ي'] = 'ی', ['ى'] = 'ی', ['ك'] = 'ک' };
        for (int i = 0; i < 10; i++) map[0x660 + i] = 0x6F0 + i;
        return map;
    }

    internal static string CleanText(string text)
    {
        string translated = Scalars.String(Scalars.Of(text).Select(s => ArabicToPersian.GetValueOrDefault(s, s)));
        // One form for he with hamza (Bina writes «ۀٔ» or «ۀ»).
        string he = Kashida.Replace(translated, "").Replace("ۀٔ", "هٔ", StringComparison.Ordinal).Replace("ۀ", "هٔ", StringComparison.Ordinal);
        return CollapseWhitespace(he);
    }

    public static List<Block> Analyze(IReadOnlyList<OcrPage> pages)
    {
        var sizes = pages.Select(p => (Width: (double)p.Width, Height: (double)p.Height)).ToList();
        int nextId = 0;
        var read = pages.Select((page, i) => page.Lines.Select(line =>
        {
            string text = CleanText(line.Text);
            if (text.Length == 0) return null;
            nextId++;
            return new LayoutLine(nextId, i, line.Box.X0, line.Box.Y0, line.Box.X1, line.Box.Y1, text);
        }).OfType<LayoutLine>().ToList()).ToList();
        var (lines, notes) = SplitNotes(DropHeadersAndFooters(read, sizes));
        var allLines = lines.SelectMany(p => p).ToList();
        if (allLines.Count == 0) return [];
        double bodyHeight = Statistics.Median(allLines.Select(l => l.H));
        var pitches = lines.SelectMany(page => page.Zip(page.Skip(1), (a, b) => b.Y0 - a.Y0)).Where(p => p > 0 && p < 4 * bodyHeight).ToList();
        double pitch = pitches.Count == 0 ? 2 * bodyHeight : Statistics.Median(pitches);
        var margins = Margins(lines, bodyHeight);
        // The page's own text line height and line gap: scans vary from page to page.
        var pageHeight = lines.Select(p => p.Count == 0 ? bodyHeight : Statistics.Median(p.Select(l => l.H))).ToList();
        var pageGap = lines.Select(page =>
        {
            var gaps = page.Zip(page.Skip(1), (a, b) => b.Y0 - a.Y1).Where(g => g >= 0 && g < 2 * bodyHeight).ToList();
            return gaps.Count == 0 ? pitch - bodyHeight : Math.Max(Statistics.Median(gaps), 1);
        }).ToList();

        bool IsHeading(LayoutLine l)
        {
            var (left, right) = margins[l.Page];
            // A heading doesn't end a sentence: a short last line («نمی‌کردم.») can look tall when the
            // detector's box takes in its tall letters.
            return l.H >= HeadingHeight * bodyHeight && (l.X1 - l.X0) < 0.85 * (right - left)
                   && HeadingEnd.Replace(l.Text, "") is not [.., '.' or '،' or '؛'];
        }
        bool IsCentered(LayoutLine l)
        {
            var (left, right) = margins[l.Page];
            double gl = l.X0 - left, gr = right - l.X1;
            return gl > 2 * bodyHeight && gr > 2 * bodyHeight && Math.Abs(gl - gr) < 1.5 * bodyHeight;
        }
        // Index and table-of-contents pages: most lines end in a page number. Kept line by line
        // (page numbers mean nothing in a reflowed book, but the entries are worth having).
        bool EndsInNumber(LayoutLine l)
        {
            var trimmed = Scalars.Of(l.Text.TrimEnd(' ', '.', '،', ',', ')'));
            return trimmed.Length > 0 && Digits.IsMatch(Scalars.String([trimmed[^1]]));
        }
        var referencePages = Enumerable.Range(0, lines.Count)
            .Where(i => lines[i].Count >= 6 && lines[i].Count(EndsInNumber) >= ReferenceShare * lines[i].Count).ToHashSet();

        var blocks = new List<Block>();
        LayoutLine? previous = null;
        var wideBefore = new HashSet<int>();  // lines that start a block after a wide gap
        foreach (var l in allLines)
        {
            if (referencePages.Contains(l.Page))
            {
                blocks.Add(new Block { Kind = BlockKind.Ref, Text = l.Text, Page = l.Page, Lines = [l] });
                previous = null;
                continue;
            }
            double right = margins[l.Page].Right;
            if (IsHeading(l))
            {
                int level = l.H >= TitleHeight * bodyHeight ? 1 : 2;
                if (blocks.Count > 0 && blocks[^1] is { Kind: BlockKind.Heading } last && last.Page == l.Page)
                {
                    bool wrapped = l.Y0 - last.Lines[^1].Y1 < 0.8 * pitch;
                    // A heading wrapped over two lines, or a small label above a title ("فصل اول" / "...").
                    if (wrapped || l.H >= 0.9 * last.Lines[^1].H)
                    {
                        last.Text += (wrapped ? " " : ": ") + l.Text;
                        last.Lines.Add(l);
                        last.Level = Math.Min(last.Level, level);
                        previous = null;
                        continue;
                    }
                }
                blocks.Add(new Block { Kind = BlockKind.Heading, Text = l.Text, Page = l.Page, Level = level, Lines = [l] });
                previous = null;
                continue;
            }
            if (IsCentered(l) && (previous is null || previous.Page != l.Page || l.Y0 - previous.Y1 > 0.8 * pitch))
            {
                blocks.Add(new Block { Kind = BlockKind.Center, Text = l.Text, Page = l.Page, Lines = [l] });
                previous = null;
                continue;
            }
            bool startsParagraph;
            if (previous is { } prev)
            {
                bool prevIsShort = prev.X0 - margins[prev.Page].Left > Short * pageHeight[prev.Page];
                startsParagraph = right - l.X1 > Indent * pageHeight[l.Page]
                    // A short line ends a paragraph only if it also ends a sentence
                    // (a long kashida can make a mid-paragraph line look short).
                    || (prevIsShort && EndsSentence(prev.Text))
                    || (prev.Page == l.Page && l.Y0 - prev.Y0 > Gap * pitch)
                    // A short one-line block that began after a wide gap is probably a heading set
                    // at text size: don't run the next line into it.
                    || (blocks[^1].Kind == BlockKind.P && blocks[^1].Lines.Count == 1
                        && wideBefore.Contains(prev.Id) && prevIsShort && !EndsSentence(prev.Text));
            }
            else
            {
                startsParagraph = true;
            }
            if (startsParagraph)
            {
                blocks.Add(new Block { Kind = BlockKind.P, Text = l.Text, Page = l.Page, Lines = [l] });
                if (previous is { } p && p.Page == l.Page && l.Y0 - p.Y1 > 4 * pageGap[l.Page]) wideBefore.Add(l.Id);
            }
            else
            {
                blocks[^1].Text += " " + l.Text;
                blocks[^1].Lines.Add(l);
            }
            previous = l;
        }

        FindSubheadings(blocks, bodyHeight, pitch, pageGap);
        blocks = Structure(blocks);
        LinkNotes(blocks, notes);
        blocks = PlaceNotes(blocks, notes);

        // Title page: the first page has a heading and only a few lines; its tallest line is the
        // title, the rest (author, dedication) stay centred.
        var first = Enumerable.Range(0, blocks.Count).Where(i => blocks[i].Page == 0).ToList();
        if (first.Count > 0 && first.Any(i => blocks[i].Kind == BlockKind.Heading)
            && first.Sum(i => blocks[i].Lines.Count) <= TitlePageLines)
        {
            int tallest = first[0];
            foreach (var i in first)
            {
                if (blocks[i].Lines.Max(l => l.H) > blocks[tallest].Lines.Max(l => l.H)) tallest = i;
            }
            foreach (var i in first)
                (blocks[i].Kind, blocks[i].Level) = i == tallest ? (BlockKind.Title, 1) : (BlockKind.Center, 0);
        }
        return blocks;
    }

    static List<List<LayoutLine>> DropHeadersAndFooters(List<List<LayoutLine>> pages, List<(double Width, double Height)> sizes)
    {
        bool AtEdge(LayoutLine l)
        {
            double height = sizes[l.Page].Height;
            return l.Cy < Edge * height || l.Cy > (1 - Edge) * height;
        }
        int[] Key(LayoutLine l) => Scalars.Of(Digits.Replace(l.Text, "")).Where(s => s != ' ').ToArray();
        var edgeLines = pages.SelectMany((page, p) => page.Select((l, i) => (l, i)).Where(x => AtEdge(x.l))
            .Select(x => (Page: p, Index: x.i, Key: Key(x.l)))).ToList();
        // A clear gap between the line and the nearest text line.
        bool SetApart(int page, int index)
        {
            var p = pages[page];
            var l = p[index];
            var near = new[] { index > 0 ? p[index - 1] : null, index + 1 < p.Count ? p[index + 1] : null }.OfType<LayoutLine>();
            double gap = near.Select(n => Math.Max(n.Y0 - l.Y1, l.Y0 - n.Y1)).DefaultIfEmpty(1e9).Min();
            return gap > 0.5 * l.H;
        }
        double need = Math.Min(Math.Max(2, RepeatShare * pages.Count), HeaderRepeat);
        var keep = pages.Select(p => Enumerable.Repeat(true, p.Count).ToArray()).ToList();
        foreach (var line in edgeLines)
        {
            var words = pages[line.Page][line.Index].Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool numbered = Digits.IsMatch(words[0] + words[^1]);
            int repeats = edgeLines.Count(e => e.Page != line.Page && Fuzzy.Ratio(line.Key, e.Key) >= 85);
            if (line.Key.Length == 0                                     // a lone page number
                || repeats + 1 >= need
                || (numbered && words.Length <= 6 && SetApart(line.Page, line.Index)))  // «مقدمه ۵», «۱۲ فصل دوم»
                keep[line.Page][line.Index] = false;
        }
        return pages.Select((page, p) => page.Where((_, i) => keep[p][i]).ToList()).ToList();
    }

    /// (left, right) text margins per page. Pages with few lines borrow the margins of other pages
    /// with the same parity (books mirror margins).
    static List<(double Left, double Right)> Margins(List<List<LayoutLine>> pages, double bodyHeight)
    {
        (double Left, double Right)? Measure(IEnumerable<LayoutLine> lines)
        {
            var body = lines.Where(l => l.H < HeadingHeight * bodyHeight).ToList();
            if (body.Count == 0) return null;
            var x0 = body.Select(l => l.X0).Order().ToList();
            var x1 = body.Select(l => l.X1).Order().ToList();
            return (x0[x0.Count / 4], x1[3 * x1.Count / 4]);
        }
        var byParity = new[] { 0, 1 }.Select(parity => Measure(pages.Where((_, i) => i % 2 == parity).SelectMany(p => p))).ToArray();
        var fallback = Measure(pages.SelectMany(p => p)) ?? (0, 0);
        return pages.Select((page, i) => (page.Count >= 6 ? Measure(page) : null) ?? byParity[i % 2] ?? fallback).ToList();
    }

    enum Rank { Part, Chapter, Section }

    /// Heading levels from the words Persian books use, not from font size (which varies from
    /// chapter to chapter in a scan): «قسمت/بخش/دفتر …» is a part, «فصل/باب/گفتار …» a chapter,
    /// any other heading a section. A bare label («فصل اول») is joined with the heading after it.
    static List<Block> Structure(List<Block> blocks)
    {
        var output = new List<Block>();
        foreach (var b in blocks)
        {
            if (b.Kind == BlockKind.Heading && output.Count > 0 && output[^1] is { Kind: BlockKind.Heading } last && last.Page == b.Page
                && LabelOnly.IsMatch(last.Text) && !Label.IsMatch(b.Text))
            {
                last.Text += ": " + b.Text;
                last.Lines.AddRange(b.Lines);
                continue;
            }
            output.Add(b);
        }
        Rank RankOf(Block b) => Part.IsMatch(b.Text) ? Rank.Part : Chapter.IsMatch(b.Text) ? Rank.Chapter : Rank.Section;
        var ranks = output.Where(b => b.Kind == BlockKind.Heading).Select(RankOf).ToList();
        if (!ranks.Contains(Rank.Chapter) && !ranks.Contains(Rank.Part)) return output;  // no labels: keep the size-based levels
        bool hasParts = ranks.Contains(Rank.Part);
        foreach (var b in output.Where(b => b.Kind == BlockKind.Heading))
        {
            b.Level = RankOf(b) switch
            {
                Rank.Part => 1,
                Rank.Chapter => hasParts ? 2 : 1,
                _ => hasParts ? 3 : 2,
            };
        }
        return output;
    }

    /// Section headings set barely larger than body text: a one-line block that doesn't end a
    /// sentence, with extra space above and below it.
    static void FindSubheadings(List<Block> blocks, double bodyHeight, double pitch, List<double> pageGap)
    {
        for (int i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            if (b.Kind is not (BlockKind.P or BlockKind.Center) || b.Lines.Count != 1 || EndsSentence(b.Text)) continue;
            // «۲۸ نوامبر»: a date or a table cell, not a heading.
            var firstVisible = Scalars.Of(b.Text).SkipWhile(Scalars.IsWhiteSpace).Take(1);
            if (Digits.IsMatch(Scalars.String(firstVisible))) continue;
            var l = b.Lines[0];
            if (b.Kind == BlockKind.Center)  // a centred, slightly larger line that isn't a sentence
            {
                if (l.H >= SubheadingHeight * bodyHeight) (b.Kind, b.Level) = (BlockKind.Heading, 2);
                continue;
            }
            var before = i > 0 ? blocks[i - 1].Lines[^1] : null;
            var after = i + 1 < blocks.Count ? blocks[i + 1].Lines[0] : null;
            double space = SubheadingGap * (pitch - bodyHeight);
            bool spaceAbove = before is null || before.Page != l.Page || l.Y0 - before.Y1 > space;
            bool spaceBelow = after is not null && after.Page == l.Page && after.Y0 - l.Y1 > space;
            if (spaceAbove && spaceBelow && l.H >= SubheadingHeight * bodyHeight)
            {
                (b.Kind, b.Level) = (BlockKind.Heading, 3);
                continue;
            }
            // A heading set bold at text size, with clearly more space around it.
            double g = pageGap[l.Page];
            bool wideAbove = before is not null && before.Page == l.Page && l.Y0 - before.Y1 > 4 * g;
            bool wideBelow = after is not null && after.Page == l.Page && after.Y0 - l.Y1 > 1.5 * g;
            if (wideAbove && wideBelow && b.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length <= 10)
                (b.Kind, b.Level) = (BlockKind.Heading, 3);
        }
    }

    static bool EndsSentence(string text)
    {
        var trimmed = Scalars.Of(text.TrimEnd());
        return trimmed.Length > 0 && SentenceEnd.Contains(trimmed[^1]);
    }

    /// `" ".join(text.split())`.
    public static string CollapseWhitespace(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
