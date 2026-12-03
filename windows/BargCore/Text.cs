using System.Globalization;
using System.Text;

namespace BargCore;

/// Text as Unicode scalars (code points), as the prototype and the Swift port count it. The reader's
/// vocabulary has characters outside the BMP, so lengths and indices never count UTF-16 units.
static class Scalars
{
    public static int[] Of(string text)
    {
        var scalars = new List<int>(text.Length);
        foreach (var rune in text.EnumerateRunes()) scalars.Add(rune.Value);
        return [.. scalars];
    }

    public static string String(IEnumerable<int> scalars)
    {
        var builder = new StringBuilder();
        foreach (var s in scalars) builder.Append(new Rune(s).ToString());
        return builder.ToString();
    }

    public static bool IsWhiteSpace(int s) => Rune.IsWhiteSpace(new Rune(s));

    /// Nonspacing and enclosing marks, which stay with the character before them.
    public static bool IsMark(int s) => CharUnicodeInfo.GetUnicodeCategory(s) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark;

    /// Python's `str.isdigit()`: decimal and other digits (superscripts too).
    public static bool IsDigit(int s) => CharUnicodeInfo.GetDigitValue(new Rune(s).ToString(), 0) >= 0;

    public static bool SequenceEqual(int[] a, int[] b) => a.AsSpan().SequenceEqual(b);
}

static class Statistics
{
    /// The median as NumPy and Python's `statistics` define it: the mean of the middle two for an even count.
    public static double Median(IEnumerable<double> values)
    {
        var s = values.Order().ToArray();
        int n = s.Length;
        if (n == 0) return 0;
        return n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2;
    }
}

/// Equality and hashing for scalar arrays used as dictionary and set keys.
sealed class ScalarsComparer : IEqualityComparer<int[]>
{
    public static readonly ScalarsComparer Instance = new();

    public bool Equals(int[]? a, int[]? b) => a is not null && b is not null && a.AsSpan().SequenceEqual(b);

    public int GetHashCode(int[] scalars)
    {
        var hash = new HashCode();
        foreach (var s in scalars) hash.Add(s);
        return hash.ToHashCode();
    }
}
