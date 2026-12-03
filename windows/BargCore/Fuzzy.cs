namespace BargCore;

/// String similarity on Unicode scalars, as RapidFuzz scores it (0–100).
static class Fuzzy
{
    /// 100 × 2·LCS / (|a| + |b|): the normalized indel similarity.
    public static double Ratio(ReadOnlySpan<int> a, ReadOnlySpan<int> b)
    {
        int total = a.Length + b.Length;
        if (total == 0) return 100;
        return 100.0 * (2 * LongestCommonSubsequence(a, b)) / total;
    }

    /// The best `Ratio` of the shorter string against every window of the longer one,
    /// including windows cut short at either end.
    public static double PartialRatio(int[] a, int[] b)
    {
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        if (shorter.Length == 0) return 0;
        double best = 0;
        for (int start = 1 - shorter.Length; start < longer.Length; start++)
        {
            int from = Math.Max(0, start), to = Math.Min(longer.Length, start + shorter.Length);
            best = Math.Max(best, Ratio(shorter, longer.AsSpan(from, to - from)));
            if (best == 100) break;
        }
        return best;
    }

    static int LongestCommonSubsequence(ReadOnlySpan<int> a, ReadOnlySpan<int> b)
    {
        if (a.IsEmpty || b.IsEmpty) return 0;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        foreach (var x in a)
        {
            for (int j = 0; j < b.Length; j++)
                current[j + 1] = x == b[j] ? previous[j] + 1 : Math.Max(previous[j + 1], current[j]);
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }
}
