namespace BargCore;

/// Footnotes: split from the foot of each page, linked from their markers in the text, and placed
/// after the page's last block (port of `_split_notes`, `_link_notes` and `_place_notes`).
static partial class Layout
{
    const string PersianDigits = "۰۱۲۳۴۵۶۷۸۹";
    static readonly HashSet<int> Followers = [.. Scalars.Of("»«.،:؛)")];

    static bool IsNoteDigit(int s) => s is >= '0' and <= '9' or >= '۰' and <= '۹';

    static int Number(IEnumerable<int> digits) => digits.Aggregate(0, (n, s) => n * 10 + (s >= 0x6F0 ? s - 0x6F0 : s - 0x30));

    /// The note's number from its id («n12-3» → «۳»), in Persian digits.
    internal static string NoteNumber(string id) => string.Concat(id.Split('-')[^1].Select(c => c switch
    {
        >= '0' and <= '9' => PersianDigits[c - '0'],
        >= '٠' and <= '٩' => PersianDigits[c - '٠'],
        _ => c,
    }));

    /// Moves each page's footnote lines out of the text: from the bottom up, lines set small or
    /// starting with a note number, as long as one of them starts with a number. Returns the pages
    /// without them, and the notes by page.
    static (List<List<LayoutLine>> Pages, Dictionary<int, List<Block>> Notes) SplitNotes(List<List<LayoutLine>> pages)
    {
        var notes = new Dictionary<int, List<Block>>();
        var output = new List<List<LayoutLine>>();
        for (int i = 0; i < pages.Count; i++)
        {
            var p = pages[i];
            var heights = p.Select(l => l.H).Order().ToList();
            double pageHeight = heights.Count == 0 ? 0 : heights[heights.Count / 2];
            bool StartsNote(LayoutLine l) => NoteStart.IsMatch(l.Text);
            var zone = new List<LayoutLine>();
            for (int k = p.Count - 1; k >= 0; k--)
            {
                var l = p[k];
                if (!(l.H <= NoteHeight * pageHeight || StartsNote(l))) break;
                zone.Insert(0, l);
            }
            int first = zone.FindIndex(StartsNote);
            if (first < 0 || zone.Count > p.Count / 2)
            {
                output.Add(p);
                continue;
            }
            zone = zone.Skip(first).ToList();  // leading lines that aren't notes stay in the text
            output.Add(p.Take(p.Count - zone.Count).ToList());
            var items = new List<Block>();
            int expected = 1;
            foreach (var l in zone)
            {
                // A line can hold several notes («1. Johan …  2. Berlinische …»): split at the next
                // expected numbers, or a later one when the OCR lost one («zöllnr2,» hides «2.»).
                var cuts = new List<(int Start, int End, int Number)>();
                foreach (System.Text.RegularExpressions.Match m in NoteSplit.Matches(l.Text))
                {
                    int n = Number(Scalars.Of(m.Groups[1].Value));
                    if ((n >= expected && n <= expected + 2) || (items.Count == 0 && cuts.Count == 0 && m.Index == 0))
                    {
                        cuts.Add((m.Index, m.Index + m.Length, n));
                        expected = n + 1;
                    }
                }
                if (cuts.Count == 0)
                {
                    if (items.Count > 0)
                    {
                        items[^1].Text += " " + RemovingSuperscripts(l.Text);
                        items[^1].Lines.Add(l);
                    }
                    continue;
                }
                if (cuts[0].Start > 0 && items.Count > 0)
                    items[^1].Text += " " + l.Text[..cuts[0].Start].Trim();
                for (int k = 0; k < cuts.Count; k++)
                {
                    int end = k + 1 < cuts.Count ? cuts[k + 1].Start : l.Text.Length;
                    string text = RemovingSuperscripts(l.Text[cuts[k].End..end]).Trim();
                    items.Add(new Block { Kind = BlockKind.Note, Text = text, Page = i, Level = cuts[k].Number, Lines = [l], Note = $"n{i + 1}-{cuts[k].Number}" });
                }
            }
            notes[i] = items;
        }
        return (output, notes);
    }

    /// Turns note markers in the text into links: the OCR step's superscript marker, or a note
    /// number glued to the end of a word («است.۱»). Markers are matched to the page's notes in order.
    static void LinkNotes(List<Block> blocks, Dictionary<int, List<Block>> notes)
    {
        var nextNote = new Dictionary<int, int>();
        foreach (var block in blocks.Where(b => b.Kind is BlockKind.P or BlockKind.Heading or BlockKind.Center))
        {
            var groups = new List<(int Page, List<LayoutLine> Lines)>();
            foreach (var l in block.Lines)
            {
                if (groups.Count > 0 && groups[^1].Page == l.Page) groups[^1].Lines.Add(l); else groups.Add((l.Page, [l]));
            }
            block.Text = string.Join(" ", groups.Select(g =>
                Mark(Scalars.Of(string.Join(" ", g.Lines.Select(l => l.Text))), notes.GetValueOrDefault(g.Page) ?? [], g.Page, nextNote)));
        }
    }

    static string Mark(int[] text, List<Block> notes, int page, Dictionary<int, int> nextNote)
    {
        IEnumerable<int> Reference(int k) => Scalars.Of($"{notes[k].Note}");
        // Note digits (one or two) at `i`, if the character after them is in `followers` or the text ends.
        int? DigitsAt(int i, Func<int, bool> followers)
        {
            foreach (var length in new[] { 2, 1 })
            {
                if (i + length > text.Length || !text[i..(i + length)].All(IsNoteDigit)) continue;
                if (i + length == text.Length || followers(text[i + length])) return length;
            }
            return null;
        }
        var output = new List<int>();
        int k = nextNote.GetValueOrDefault(page), i = 0;
        while (i < text.Length)
        {
            int c = text[i];
            if (c == Superscript)
            {
                if (k < notes.Count)
                {
                    output.AddRange(Reference(k));
                    // The same number also read as a digit next to the mark («است⟦*⟧.۱»): drop it.
                    int dot = i + 1 < text.Length && (text[i + 1] == '.' || text[i + 1] == '،') ? 1 : 0;
                    if (DigitsAt(i + 1 + dot, Scalars.IsWhiteSpace) is { } length
                        && Number(text[(i + 1 + dot)..(i + 1 + dot + length)]) == notes[k].Level)
                    {
                        if (dot == 1) output.Add(text[i + 1]);
                        i += dot + length;
                    }
                    k++;
                }
                i++;
                continue;
            }
            if (k < notes.Count && i > 0 && !Scalars.IsWhiteSpace(text[i - 1]) && !Scalars.IsDigit(text[i - 1])
                && DigitsAt(i, s => Scalars.IsWhiteSpace(s) || Followers.Contains(s)) is { } glued
                && Number(text[i..(i + glued)]) == notes[k].Level)
            {
                output.AddRange(Reference(k));
                k++;
                i += glued;
                continue;
            }
            output.Add(c);
            i++;
        }
        nextNote[page] = k;
        return Scalars.String(output.Where(s => s != Superscript));
    }

    /// Each page's notes go right after the last block that has a line on that page.
    static List<Block> PlaceNotes(List<Block> blocks, Dictionary<int, List<Block>> notes)
    {
        var lastBlock = new Dictionary<int, int>();
        for (int k = 0; k < blocks.Count; k++)
            foreach (var l in blocks[k].Lines) lastBlock[l.Page] = k;
        var after = new Dictionary<int, List<Block>>();
        foreach (var page in notes.Keys.Order())
        {
            int at = lastBlock.TryGetValue(page, out int b) ? b : blocks.Count - 1;
            if (!after.TryGetValue(at, out var list)) after[at] = list = [];
            list.AddRange(notes[page]);
        }
        return blocks.SelectMany((b, k) => after.TryGetValue(k, out var placed) ? placed.Prepend(b) : [b]).ToList();
    }

    static string RemovingSuperscripts(string text) => text.Replace(Superscript.ToString(), "");
}
