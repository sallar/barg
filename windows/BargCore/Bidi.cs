// Copyright 2026 iw4p. Licensed under the Apache License, Version 2.0:
// http://www.apache.org/licenses/LICENSE-2.0 (full text in licenses/Apache-2.0.txt).
// From ketab-ocr (https://github.com/iw4p/ketab-ocr), src/ketab_ocr/bidi.py at commit 2153bab.
// Modified: ported to C# (code points as int scalars, bidi classes from BidiTable.g.cs), with
// `AsPrinted` added from pdf2epub/ocr.py. The algorithm and its order of steps are unchanged.
// See NOTICE.md.

namespace BargCore;

/// Reading order for mixed right-to-left / left-to-right text.
///
/// The reader reads a line left to right, so its output is in visual order. `LogicalFromVisual`
/// turns that back into the order the text is read and stored in (Unicode bidi, UAX #9).
/// `VisualLabel` does the opposite and is used to check candidates.
static class Bidi
{
    static readonly Dictionary<int, int> Mirror = BuildMirror();
    static readonly Dictionary<int, int> Brackets = new() { ['('] = ')', ['['] = ']', ['{'] = '}' };

    static Dictionary<int, int> BuildMirror()
    {
        var pairs = Scalars.Of("()[]{}<>«»‹›");
        var map = new Dictionary<int, int>();
        for (int i = 0; i < pairs.Length; i += 2) { map[pairs[i]] = pairs[i + 1]; map[pairs[i + 1]] = pairs[i]; }
        return map;
    }

    static int Mirrored(int c) => Mirror.GetValueOrDefault(c, c);

    /// The bidi class as Python's `unicodedata.bidirectional(c) or "ON"` gives it.
    public static BidiClass ClassOf(int c)
    {
        int run = Array.BinarySearch(BidiTable.ClassStarts, c);
        if (run < 0) run = ~run - 1;
        return (BidiClass)BidiTable.Classes[run];
    }

    /// A left-to-right reading of a line -> logical text that displays exactly as printed
    /// (`as_printed` in pdf2epub/ocr.py). The readers write a combining mark after its letter even
    /// in left-to-right order, while the conversion reverses characters one by one, which would
    /// move «اً» to «ًا». So each letter's marks are put before it first.
    public static int[] AsPrinted(int[] visual)
    {
        var clusters = new List<List<int>>();
        foreach (var c in visual)
        {
            if (Scalars.IsMark(c) && clusters.Count > 0) clusters[^1].Add(c);
            else clusters.Add([c]);
        }
        return LogicalFromVisual(clusters.SelectMany(cluster => Enumerable.Reverse(cluster)).ToArray());
    }

    public static string AsPrinted(string visual) => Scalars.String(AsPrinted(Scalars.Of(visual)));

    /// Visual (left-to-right) string -> logical reading order.
    public static int[] LogicalFromVisual(int[] visual)
    {
        if (!HasRtl(visual)) return visual;
        int[][] candidates = [Islands(visual, digitsJoin: true), ReverseRuns(visual), Islands(visual, digitsJoin: false)];
        foreach (int b in (int[])[1, 0])  // right-to-left paragraph first, then left-to-right
        {
            foreach (var candidate in candidates)
            {
                if (VisualLabel(candidate, b).AsSpan().SequenceEqual(visual)) return candidate;
            }
        }
        return candidates[0];
    }

    public static string LogicalFromVisual(string visual) => Scalars.String(LogicalFromVisual(Scalars.Of(visual)));

    /// Logical text -> the left-to-right order it is displayed in (base 1 = right-to-left paragraph).
    public static int[] VisualLabel(int[] text, int @base = 1)
    {
        var levels = Levels(text, @base);
        return VisualOrder(levels).Select(i => levels[i] % 2 == 1 ? Mirrored(text[i]) : text[i]).ToArray();
    }

    public static string VisualLabel(string text, int @base = 1) => Scalars.String(VisualLabel(Scalars.Of(text), @base));

    /// Embedding level per character, following the UAX #9 rules named in the comments.
    public static int[] Levels(int[] text, int @base = 1)
    {
        int n = text.Length;
        var types = text.Select(ClassOf).ToArray();
        var real = Enumerable.Range(0, n).Where(i => types[i] != BidiClass.BN).ToArray();  // X9: boundary neutrals (e.g. ZWNJ) are skipped
        var t = real.Select(i => types[i]).ToArray();
        var sos = @base % 2 == 1 ? BidiClass.R : BidiClass.L;
        var embedding = sos;

        for (int k = 0; k < t.Length; k++)  // W1
        {
            if (t[k] == BidiClass.NSM) t[k] = k > 0 ? t[k - 1] : sos;
        }
        var last = sos;
        for (int k = 0; k < t.Length; k++)  // W2
        {
            if (t[k] is BidiClass.R or BidiClass.L or BidiClass.AL) last = t[k];
            else if (t[k] == BidiClass.EN && last == BidiClass.AL) t[k] = BidiClass.AN;
        }
        for (int k = 0; k < t.Length; k++)  // W3
        {
            if (t[k] == BidiClass.AL) t[k] = BidiClass.R;
        }
        for (int k = 1; k < t.Length - 1; k++)  // W4
        {
            if (t[k] == BidiClass.ES && t[k - 1] == BidiClass.EN && t[k + 1] == BidiClass.EN) t[k] = BidiClass.EN;
            else if (t[k] == BidiClass.CS && t[k - 1] == t[k + 1] && t[k - 1] is BidiClass.EN or BidiClass.AN) t[k] = t[k - 1];
        }
        foreach (var (start, end) in Runs(t, x => x == BidiClass.ET))  // W5
        {
            if ((start > 0 && t[start - 1] == BidiClass.EN) || (end < t.Length && t[end] == BidiClass.EN))
                Array.Fill(t, BidiClass.EN, start, end - start);
        }
        for (int k = 0; k < t.Length; k++)  // W6
        {
            if (t[k] is BidiClass.ES or BidiClass.ET or BidiClass.CS) t[k] = BidiClass.ON;
        }
        last = sos;
        for (int k = 0; k < t.Length; k++)  // W7
        {
            if (t[k] is BidiClass.R or BidiClass.L) last = t[k];
            else if (t[k] == BidiClass.EN && last == BidiClass.L) t[k] = BidiClass.L;
        }

        // N0: a bracket pair takes the direction of the text inside it
        var chars = real.Select(i => text[i]).ToArray();
        foreach (var (open, close) in BracketPairs(chars, t).OrderBy(p => p.Open).ThenBy(p => p.Close))
        {
            var inside = new HashSet<BidiClass>();
            for (int q = open + 1; q < close; q++)
            {
                if (Strong(t[q]) is { } s) inside.Add(s);
            }
            if (inside.Count == 0) continue;
            BidiClass direction;
            if (inside.Contains(embedding))
            {
                direction = embedding;
            }
            else
            {
                direction = sos;
                for (int q = open - 1; q >= 0; q--)
                {
                    if (Strong(t[q]) is { } s) { direction = s; break; }
                }
            }
            t[open] = t[close] = direction;
        }

        foreach (var (start, end) in Runs(t, x => x is BidiClass.B or BidiClass.S or BidiClass.WS or BidiClass.ON))  // N1, N2
        {
            var before = start > 0 ? AsStrong(t[start - 1]) : sos;
            var after = end < t.Length ? AsStrong(t[end]) : sos;
            Array.Fill(t, before == after ? before : embedding, start, end - start);
        }

        var levels = new int[n];
        Array.Fill(levels, @base);
        for (int k = 0; k < t.Length; k++)  // I1, I2
        {
            var x = t[k];
            levels[real[k]] = @base % 2 == 0
                ? @base + (x == BidiClass.R ? 1 : x is BidiClass.AN or BidiClass.EN ? 2 : 0)
                : @base + (x is BidiClass.L or BidiClass.EN or BidiClass.AN ? 1 : 0);
        }
        for (int i = 0; i < n; i++)  // boundary neutrals take their neighbour's level
        {
            if (types[i] == BidiClass.BN) levels[i] = i > 0 ? levels[i - 1] : (i + 1 < n ? levels[i + 1] : @base);
        }
        for (int i = n - 1; i >= 0 && types[i] is BidiClass.WS or BidiClass.BN; i--)  // L1: trailing white space goes to the base level
        {
            levels[i] = @base;
        }
        return levels;
    }

    /// L2: character indices in left-to-right display order.
    public static int[] VisualOrder(int[] levels)
    {
        var order = Enumerable.Range(0, levels.Length).ToArray();
        var odd = levels.Where(l => l % 2 == 1).ToArray();
        if (odd.Length == 0) return order;
        for (int level = levels.Max(); level >= odd.Min(); level--)
        {
            foreach (var (start, end) in Runs(order, i => levels[i] >= level)) Array.Reverse(order, start, end - start);
        }
        return order;
    }

    static BidiClass? Strong(BidiClass x) =>
        x is BidiClass.R or BidiClass.EN or BidiClass.AN ? BidiClass.R : x == BidiClass.L ? BidiClass.L : null;

    /// N1: numbers count as right-to-left.
    static BidiClass AsStrong(BidiClass x) => x is BidiClass.R or BidiClass.EN or BidiClass.AN ? BidiClass.R : x;

    /// (start, end) of each maximal stretch of items passing `test`.
    static List<(int Start, int End)> Runs<T>(T[] items, Func<T, bool> test)
    {
        var runs = new List<(int, int)>();
        int? start = null;
        for (int k = 0; k < items.Length; k++)
        {
            if (test(items[k])) start ??= k;
            else if (start is { } s) { runs.Add((s, k)); start = null; }
        }
        if (start is { } s1) runs.Add((s1, items.Length));
        return runs;
    }

    static List<(int Open, int Close)> BracketPairs(int[] chars, BidiClass[] types)
    {
        var stack = new List<(int Close, int At)>();
        var pairs = new List<(int, int)>();
        for (int k = 0; k < chars.Length; k++)
        {
            if (types[k] != BidiClass.ON) continue;
            int ch = chars[k];
            if (Brackets.TryGetValue(ch, out int closing))
            {
                if (stack.Count < 63) stack.Add((closing, k));
            }
            else if (Brackets.ContainsValue(ch))
            {
                for (int depth = stack.Count - 1; depth >= 0; depth--)
                {
                    if (stack[depth].Close != ch) continue;
                    pairs.Add((stack[depth].At, k));
                    stack.RemoveRange(depth, stack.Count - depth);
                    break;
                }
            }
        }
        return pairs;
    }

    static bool HasRtl(int[] s) => s.Any(c => ClassOf(c) is BidiClass.R or BidiClass.AL);

    /// Candidate: reverse the whole line, then restore the order of its left-to-right runs.
    static int[] ReverseRuns(int[] visual)
    {
        var reversed = Enumerable.Reverse(visual).Select(Mirrored).ToArray();
        var levels = Levels(reversed, 1);
        var output = new List<int>();
        int i = 0;
        while (i < reversed.Length)
        {
            if (levels[i] % 2 == 0)
            {
                int j = i;
                while (j < reversed.Length && levels[j] % 2 == 0) j++;
                output.AddRange(Enumerable.Reverse(reversed[i..j]).Select(Mirrored));
                i = j;
            }
            else
            {
                output.Add(reversed[i]);
                i++;
            }
        }
        return [.. output];
    }

    enum Kind { Ltr, Rtl, Digit, Neutral }

    /// Candidate: reverse the line but keep each left-to-right stretch (Latin words, numbers and
    /// the punctuation between them) together and in its own order.
    static int[] Islands(int[] visual, bool digitsJoin)
    {
        Kind KindOf(int c)
        {
            var b = ClassOf(c);
            if (b == BidiClass.L || (digitsJoin && b is BidiClass.EN or BidiClass.AN)) return Kind.Ltr;
            if (b is BidiClass.R or BidiClass.AL) return Kind.Rtl;
            return b is BidiClass.EN or BidiClass.AN ? Kind.Digit : Kind.Neutral;
        }

        var kinds = visual.Select(KindOf).ToArray();
        var tokens = new List<int[]>();
        int i = 0;
        while (i < visual.Length)
        {
            if (kinds[i] is Kind.Ltr or Kind.Digit)
            {
                Kind k = kinds[i];
                int j = i, last = i;
                while (j < visual.Length && kinds[j] != Kind.Rtl && !(kinds[j] is Kind.Ltr or Kind.Digit && kinds[j] != k))
                {
                    if (kinds[j] == k) last = j;
                    j++;
                }
                // a stretch that opens a bracket also takes its closing bracket
                while (last + 1 < visual.Length && visual[last + 1] is ')' or ']' or '}' && OpenBrackets(visual[i..(last + 1)]) > 0) last++;
                tokens.Add(visual[i..(last + 1)]);
                i = last + 1;
            }
            else
            {
                tokens.Add([Mirrored(visual[i])]);
                i++;
            }
        }
        tokens.Reverse();
        return tokens.SelectMany(t => t).ToArray();
    }

    static int OpenBrackets(int[] s) =>
        s.Count(c => c == '(') - s.Count(c => c == ')') + s.Count(c => c == '[') - s.Count(c => c == ']') + s.Count(c => c == '{') - s.Count(c => c == '}');
}
