namespace BargCore;

/// Footnotes: split from the foot of each page, linked from their markers in the text, and placed
/// after the page's last block (port of `_split_notes`, `_link_notes` and `_place_notes`).
static partial class Layout
{
    const string PersianDigits = "۰۱۲۳۴۵۶۷۸۹";
    static readonly HashSet<int> GluedFollowers = [.. Scalars.Of("»«.،:؛)([]")];

    /// Arabic-script letters as the prototype's `[\u0621-\u064a\u067e\u0686\u0698\u06a9\u06af\u06cc]`.
    static bool IsLetter(int s) => s is >= 0x621 and <= 0x64A or 0x67E or 0x686 or 0x698 or 0x6A9 or 0x6AF or 0x6CC;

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
            // Letter pitch: box width per character, its median over the page's longer lines.
            static double Length(LayoutLine l) => Scalars.Of(l.Text).Length;
            var pitches = p.Where(l => Length(l) > 25).Select(l => (l.X1 - l.X0) / Length(l)).Order().ToList();
            double pagePitch = pitches.Count == 0 ? 0 : pitches[pitches.Count / 2];
            bool Small(LayoutLine l) => l.H <= NoteHeight * pageHeight || (Length(l) >= 12 && (l.X1 - l.X0) / Length(l) <= NotePitch * pagePitch);
            bool StartsNote(LayoutLine l) => NoteStart.IsMatch(l.Text);
            var zone = new List<LayoutLine>();
            for (int k = p.Count - 1; k >= 0; k--)
            {
                var l = p[k];
                if (Small(l) && NoteOne.IsMatch(l.Text)) p[k] = l = l with { Text = NoteOne.Replace(l.Text, "۱. ", 1) };
                if (!(Small(l) || StartsNote(l) || NoteInside.IsMatch(l.Text))) break;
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
            // A note number glued to the end of a word: before a space or punctuation («است.۱»), or
            // before the next word or bracket when the reader keeps a raised number on the line
            // («نویسنده۱(», «»۳نوشته»); or glued to the start of the next word, which no real number
            // is («در خانه ۱ماند»): it belongs to the word before. The page's next expected note
            // number counts, or a later one when an earlier marker was lost.
            if (k < notes.Count && DigitsAt(i, s => Scalars.IsWhiteSpace(s) || GluedFollowers.Contains(s) || IsLetter(s)) is { } digits)
            {
                bool glued = i > 0 && !Scalars.IsWhiteSpace(text[i - 1]) && !Scalars.IsDigit(text[i - 1]);
                bool moved = !glued && i >= 2 && text[i - 1] == ' ' && !Scalars.IsWhiteSpace(text[i - 2]) && !Scalars.IsDigit(text[i - 2])
                             && i + digits < text.Length && (IsLetter(text[i + digits]) || text[i + digits] == '(');
                int n = Number(text[i..(i + digits)]);
                int later = notes.FindIndex(k, note => note.Level == n);
                if ((glued || moved) && later >= 0)
                {
                    if (moved) output.RemoveAt(output.Count - 1);  // the space before the number
                    output.AddRange(Reference(later));
                    if (moved) output.Add(' ');
                    k = later + 1;
                    i += digits;
                    continue;
                }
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
