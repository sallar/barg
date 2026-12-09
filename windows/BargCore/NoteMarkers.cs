using System.Text.RegularExpressions;

namespace BargCore;

/// Footnote markers (port of `pdf2epub/marks.py`): find superscript note numbers on the page,
/// erase them, read the line again, and leave `Layout.Superscript` where each one was.
///
/// The line reader has no notion of superscripts: a small raised «۲» comes out as a stray letter
/// glued to a word (أ, آ, و). On the page a superscript is easy to tell apart: a mark wholly above
/// the line's main body, taller than a dot or a hamza, with blank space below it.
static class NoteMarkers
{
    const double Above = 0.15;      // a superscript's bottom is at least this × line height above the baseline
    const double MaxAspect = 0.85;  // digits are taller than wide (the separate top stroke of ک/گ is not)
    const double MinHeight = 0.30;  // taller than this × line height (dots, hamza, tanwin and diacritics are smaller)
    const double Clear = 0.15;      // blank space under a superscript, in line heights
    const int MaxMarks = 3;         // more than this on one line is pen marks or noise, not note numbers
    const double MaxWidth = 0.60;   // narrower than this × line height
    const int MaxDebris = 2;
    const int Placeholder = '⁂';    // neutral, so it survives right-to-left reordering
    /// What a misread superscript turns into.
    static readonly HashSet<int> Debris = [.. Scalars.Of("أآاءو؟?'،,ٔ()۰۱۲۳۴۵۶۷۸۹0123456789")];
    static readonly HashSet<int> AllowedAfter = [.. Scalars.Of(".,،؛:!?؟»«()[]-–0123456789۰۱۲۳۴۵۶۷۸۹"), Placeholder];

    internal readonly record struct Mark(int X, int Y, int Width, int Height);

    /// The line read again with its superscripts painted out, `Layout.Superscript` where each was;
    /// null when the line has none (or too many to be note numbers).
    public static string? MarkedReading(PageImage page, Box box, LineReader reader)
    {
        var marks = Superscripts(page, box);
        if (marks.Count == 0 || marks.Count > MaxMarks) return null;
        return Reread(page, box, marks, reader);
    }

    /// Superscript marks on one line, in page pixels.
    internal static List<Mark> Superscripts(PageImage page, Box box)
    {
        int x0 = (int)Math.Round(box.X0, MidpointRounding.ToEven), y0 = (int)Math.Round(box.Y0, MidpointRounding.ToEven);
        int x1 = (int)Math.Round(box.X1, MidpointRounding.ToEven), y1 = (int)Math.Round(box.Y1, MidpointRounding.ToEven);
        int h = y1 - y0;
        double H = h;
        int top = Math.Max(0, y0 - (int)(0.3 * H));
        int left = Math.Max(0, x0), right = Math.Min(page.Width, x1), bottom = Math.Min(page.Height, y1);
        int width = right - left, height = bottom - top;
        if (width <= 0 || height <= 0 || h < 8) return [];
        var crop = new byte[width * height];
        for (int y = 0; y < height; y++) Array.Copy(page.Gray, (top + y) * page.Width + left, crop, y * width, width);
        byte threshold = Otsu(crop);
        var ink = crop.Select(v => v <= threshold).ToArray();  // OpenCV THRESH_BINARY_INV: ink is at or below the threshold

        // Persian text is densest along its baseline.
        int baseline = y0 - top, best = -1;
        for (int y = Math.Max(0, y0 - top); y < height; y++)
        {
            int count = 0;
            for (int x = 0; x < width; x++) if (ink[y * width + x]) count++;
            if (count > best) (best, baseline) = (count, y);
        }
        var marks = new List<Mark>();
        foreach (var points in LineDetection.Components(ink, width, height))
        {
            int x = points.Min(p => p.X), y = points.Min(p => p.Y);
            int w = points.Max(p => p.X) - x + 1, hh = points.Max(p => p.Y) - y + 1;
            if (hh < MinHeight * H || w > MaxWidth * H || w > MaxAspect * hh || points.Count < 6
                || y + hh > baseline - Above * H) continue;
            // Ink right below: a letter's dots or the top of a letter.
            int belowTop = y + hh, belowBottom = Math.Min(height, y + hh + Math.Max(1, (int)(Clear * H)));
            int belowLeft = Math.Max(0, x - 1), belowRight = Math.Min(width, x + w + 1);
            bool inkBelow = false;
            for (int by = belowTop; by < belowBottom; by++)
                for (int bx = belowLeft; bx < belowRight; bx++) if (ink[by * width + bx]) inkBelow = true;
            if (inkBelow) continue;
            marks.Add(new Mark(left + x, top + y, w, hh));
        }
        return marks;
    }

    /// OpenCV's Otsu threshold for 8-bit images, step for step.
    internal static byte Otsu(byte[] pixels)
    {
        var histogram = new double[256];
        foreach (var p in pixels) histogram[p]++;
        double scale = 1.0 / pixels.Length;
        double mu = 0;
        for (int i = 0; i < 256; i++) mu += i * histogram[i];
        mu *= scale;
        double mu1 = 0, q1 = 0, maxSigma = 0;
        int maxValue = 0;
        const double epsilon = 1.1920928955078125e-07;  // FLT_EPSILON, as OpenCV uses
        for (int i = 0; i < 256; i++)
        {
            double p = histogram[i] * scale;
            mu1 *= q1;
            q1 += p;
            double q2 = 1 - q1;
            if (Math.Min(q1, q2) < epsilon || Math.Max(q1, q2) > 1 - epsilon) continue;
            mu1 = (mu1 + i * p) / q1;
            double mu2 = (mu - q1 * mu1) / q2;
            double sigma = q1 * q2 * (mu1 - mu2) * (mu1 - mu2);
            if (sigma > maxSigma) (maxSigma, maxValue) = (sigma, i);
        }
        return (byte)maxValue;
    }

    /// Where the first, second and third mark of a line sit in a line Ketab re-read.
    public const string Holders = "⁂⁑※";
    static readonly Regex NumberAfterWord = new(@"[^\s.,،؛:!?؟»«()\[\]\-–" + Holders + "]", RegexOptions.CultureInvariant);

    /// The line with each mark's number written in (`place_numbers` in pdf2epub/marks.py): `text`
    /// is the line re-read with Holders[i] where mark i sits, `numbers` the digits read over each
    /// mark. Null when the re-read differs from the line, a mark sits inside a word, or nothing changes.
    public static string? PlaceNumbers(string text, string lineText, List<string> numbers)
    {
        var holders = Holders[..numbers.Count];
        if (Regex.Replace(text, $"[{Holders}\\s]", "") != lineText.Replace(" ", "", StringComparison.Ordinal)
            || holders.Any(h => text.Count(c => c == h) != 1))
            return null;
        var persian = numbers.Select(n => string.Concat(n.Select(c => c is >= '0' and <= '9' ? (char)('۰' + c - '0') : c))).ToList();
        for (int i = 0; i < holders.Length; i++)
        {
            // Ketab often reads a raised number itself, next to the mark («باران۱⁂», «سفر دوم» ⁂۴و»):
            // drop its copy, the mark shows where the number belongs.
            string h = holders[i].ToString(), num = persian[i];
            text = Regex.Replace(text, $"(?<![0-9۰-۹]){num}\\s?{h}", h);
            text = Regex.Replace(text, $"{h}(\\s?){num}(?![0-9۰-۹])", h + "$1");
        }
        // A mark in the gap between two words belongs to the word before it.
        text = Regex.Replace(text, $" ([{Holders}])(?=\\S)", "$1 ");
        for (int i = 0; i < holders.Length; i++)
        {
            char h = holders[i];
            int at = text.IndexOf(h);
            // A note number follows a word: a mark between letters or digits is part of the word.
            if ((at + 1 < text.Length && NumberAfterWord.IsMatch(text[at + 1].ToString()))
                || (at > 0 && text[at - 1] is >= '0' and <= '9' or >= '۰' and <= '۹'))
                return null;
            text = text.Replace(" " + h, h.ToString(), StringComparison.Ordinal).Replace(h.ToString(), persian[i], StringComparison.Ordinal);
        }
        string placed = Layout.CollapseWhitespace(text);
        return placed == Layout.CollapseWhitespace(lineText) ? null : placed;
    }

    static string? Reread(PageImage page, Box box, List<Mark> marks, LineReader reader)
    {
        var gray = (byte[])page.Gray.Clone();
        foreach (var m in marks)
        {
            for (int y = m.Y; y < Math.Min(page.Height, m.Y + m.Height + 1); y++)
                for (int x = m.X; x < Math.Min(page.Width, m.X + m.Width + 1); x++) gray[y * page.Width + x] = 255;
        }
        var frames = reader.Read(new LineCrop(new PageImage(page.Width, page.Height, page.Rgb, gray), box));
        // One reader frame per 4 pixels of the 64-pixel-high crop.
        double h = box.Height;
        double cropLeft = Math.Floor(box.X0 - 0.3 * h);
        double cropHeight = Math.Ceiling(box.Y1 + 0.2 * h) - Math.Floor(box.Y0 - 0.2 * h);
        var visual = new List<(double X, int Symbol)>();
        int previous = 0;
        for (int t = 0; t < frames.Count; t++)
        {
            var (best, _) = frames.Best(t);
            if (best != 0 && best != previous)
                visual.Add((cropLeft + (4 * t + 2) * cropHeight / 64, reader.Vocabulary.Symbols[best - 1]));
            previous = best;
        }
        foreach (var m in marks) visual.Add((m.X + m.Width / 2.0, Placeholder));
        visual = visual.OrderBy(v => v.X).ToList();  // stable: ties keep their order
        if (!visual.Any(v => v.Symbol != Placeholder)) return null;
        var text = Bidi.AsPrinted(visual.Select(v => v.Symbol).ToArray());
        // A note number follows a word: a mark with letters right after it was part of the word.
        for (int i = 0; i + 1 < text.Length; i++)
        {
            if (text[i] != Placeholder) continue;
            int next = text[i + 1];
            if (!Scalars.IsWhiteSpace(next) && !AllowedAfter.Contains(next)) return null;
        }
        return Layout.CollapseWhitespace(Scalars.String(text.Select(s => s == Placeholder ? Layout.Superscript : s)));
    }

    /// Puts the marks from the re-read `newText` into the first reading `oldText`. The re-read only says
    /// where each mark is and which characters of the old reading it caused: those must be superscript
    /// debris (a digit, «أ», «و», …), at most two, and not part of a real word («آ» of «آنچه» means
    /// the "mark" was a madda, so the line is left alone). Everything else in the old reading is kept.
    public static string? Merge(string oldText, string newText, Func<int[], bool> isRealWord)
    {
        var old = Scalars.Of(oldText);
        var @new = Scalars.Of(newText);
        var plain = @new.Where(c => c != Layout.Superscript).ToArray();
        var marks = new List<int>();
        int k = 0;
        foreach (var c in @new) { if (c == Layout.Superscript) marks.Add(k); else k++; }
        var ops = new SequenceMatcher(old, plain).Opcodes();
        int ToOld(int j)
        {
            foreach (var op in ops)
            {
                if (op.J1 <= j && j <= op.J2) return op.I1 + Math.Min(j - op.J1, op.I2 - op.I1);
            }
            return old.Length;
        }
        var words = SpellingCheck.Words(old);
        var positions = new List<int>();
        var cut = new HashSet<int>();
        foreach (var j in marks)
        {
            int i = ToOld(j);
            var debrisIndices = ops.Where(op => (op.Tag is OpcodeTag.Delete or OpcodeTag.Replace) && op.I1 - 2 <= i && i <= op.I2 + 2)
                .SelectMany(op => Enumerable.Range(op.I1, op.I2 - op.I1)).ToList();
            if (debrisIndices.Count > MaxDebris || debrisIndices.Any(x => !Debris.Contains(old[x]))) return null;
            foreach (var x in debrisIndices)
            {
                var word = words.FirstOrDefault(r => r.Start <= x && x < r.End);
                if (word.End > word.Start && isRealWord(old[word.Start..word.End])) return null;
            }
            cut.UnionWith(debrisIndices);
            positions.Add(debrisIndices.Select(x => x + 1).Append(i).Max());
        }
        var chars = new List<int>();
        for (int x = 0; x < old.Length; x++)
        {
            chars.AddRange(Enumerable.Repeat((int)Layout.Superscript, positions.Count(p => p == x)));
            if (!cut.Contains(x)) chars.Add(old[x]);
        }
        chars.AddRange(Enumerable.Repeat((int)Layout.Superscript, positions.Count(p => p == old.Length)));
        string text = Layout.CollapseWhitespace(Scalars.String(chars));
        // A note marker belongs to the word before it: «عرفی» ⟦*⟧مقاله» → «عرفی»⟦*⟧ مقاله».
        text = MarkerBeforeWord.Replace(text, "$1 ");
        return MarkerGluedToWord.Replace(text, "$1 ");
    }

    static readonly Regex MarkerBeforeWord = new(" (+)(?=\\S)", RegexOptions.CultureInvariant);
    static readonly Regex MarkerGluedToWord = new("(+)(?=[^\\s.,،؛:!?؟»)])", RegexOptions.CultureInvariant);
}

enum OpcodeTag { Equal, Replace, Delete, Insert }

readonly record struct Opcode(OpcodeTag Tag, int I1, int I2, int J1, int J2);

/// Python's `difflib.SequenceMatcher` with `autojunk=False` and no junk: matching blocks by
/// longest common runs, and the edit opcodes between two sequences.
sealed class SequenceMatcher
{
    readonly int[] a, b;
    readonly Dictionary<int, List<int>> positions = [];

    public SequenceMatcher(int[] a, int[] b)
    {
        (this.a, this.b) = (a, b);
        for (int j = 0; j < b.Length; j++)
        {
            if (!positions.TryGetValue(b[j], out var list)) positions[b[j]] = list = [];
            list.Add(j);
        }
    }

    (int I, int J, int Size) LongestMatch(int alo, int ahi, int blo, int bhi)
    {
        int besti = alo, bestj = blo, bestSize = 0;
        var lengths = new Dictionary<int, int>();
        for (int i = alo; i < ahi; i++)
        {
            var next = new Dictionary<int, int>();
            foreach (var j in positions.GetValueOrDefault(a[i]) ?? [])
            {
                if (j < blo) continue;
                if (j >= bhi) break;
                int k = lengths.GetValueOrDefault(j - 1) + 1;
                next[j] = k;
                if (k > bestSize) (besti, bestj, bestSize) = (i - k + 1, j - k + 1, k);
            }
            lengths = next;
        }
        while (besti > alo && bestj > blo && a[besti - 1] == b[bestj - 1]) { besti--; bestj--; bestSize++; }
        while (besti + bestSize < ahi && bestj + bestSize < bhi && a[besti + bestSize] == b[bestj + bestSize]) bestSize++;
        return (besti, bestj, bestSize);
    }

    List<(int I, int J, int Size)> MatchingBlocks()
    {
        var queue = new Stack<(int, int, int, int)>();
        queue.Push((0, a.Length, 0, b.Length));
        var blocks = new List<(int I, int J, int Size)>();
        while (queue.TryPop(out var range))
        {
            var (alo, ahi, blo, bhi) = range;
            var m = LongestMatch(alo, ahi, blo, bhi);
            if (m.Size == 0) continue;
            blocks.Add(m);
            if (alo < m.I && blo < m.J) queue.Push((alo, m.I, blo, m.J));
            if (m.I + m.Size < ahi && m.J + m.Size < bhi) queue.Push((m.I + m.Size, ahi, m.J + m.Size, bhi));
        }
        var merged = new List<(int I, int J, int Size)>();
        int i1 = 0, j1 = 0, k1 = 0;
        foreach (var (i2, j2, k2) in blocks.OrderBy(x => x.I).ThenBy(x => x.J).ThenBy(x => x.Size))
        {
            if (i1 + k1 == i2 && j1 + k1 == j2)
            {
                k1 += k2;
            }
            else
            {
                if (k1 > 0) merged.Add((i1, j1, k1));
                (i1, j1, k1) = (i2, j2, k2);
            }
        }
        if (k1 > 0) merged.Add((i1, j1, k1));
        merged.Add((a.Length, b.Length, 0));
        return merged;
    }

    public List<Opcode> Opcodes()
    {
        int i = 0, j = 0;
        var output = new List<Opcode>();
        foreach (var (ai, bj, size) in MatchingBlocks())
        {
            OpcodeTag? tag = i < ai && j < bj ? OpcodeTag.Replace : i < ai ? OpcodeTag.Delete : j < bj ? OpcodeTag.Insert : null;
            if (tag is { } t) output.Add(new Opcode(t, i, ai, j, bj));
            (i, j) = (ai + size, bj + size);
            if (size > 0) output.Add(new Opcode(OpcodeTag.Equal, ai, i, bj, j));
        }
        return output;
    }
}
