namespace BargCore;

/// The line reader emits characters left to right, as it sees them. On a right-to-left line that
/// is visual order; this turns it into logical (stored) order, and back, since the mapping is its
/// own inverse. Rules from the model card ("put the right-to-left text in logical order"):
/// the units of the line reverse, where a unit is a run of left-to-right text (Latin letters,
/// digits, and the neutrals between them) kept whole, or one other character with its combining
/// marks. Brackets and guillemets outside left-to-right runs swap for their mirror image.
static class VisualOrder
{
    static readonly Dictionary<int, int> Mirrors = BuildMirrors();

    static Dictionary<int, int> BuildMirrors()
    {
        var pairs = Scalars.Of("()[]{}<>«»‹›");
        var map = new Dictionary<int, int>();
        for (int i = 0; i < pairs.Length; i += 2) { map[pairs[i]] = pairs[i + 1]; map[pairs[i + 1]] = pairs[i]; }
        return map;
    }

    enum Direction { RightToLeft, LeftToRight, Neutral }

    static Direction DirectionOf(int s)
    {
        int run = Array.BinarySearch(BidiTable.Starts, s);
        if (run < 0) run = ~run - 1;
        return BidiTable.Directions[run] switch { 'R' => Direction.RightToLeft, 'L' => Direction.LeftToRight, _ => Direction.Neutral };
    }

    /// Visual ⇄ logical order for a line whose paragraph direction is right to left.
    public static int[] Flip(int[] scalars)
    {
        if (!scalars.Any(s => DirectionOf(s) == Direction.RightToLeft)) return scalars;
        var clusters = new List<List<int>>();
        foreach (var s in scalars)
        {
            if (clusters.Count > 0 && Scalars.IsMark(s)) clusters[^1].Add(s); else clusters.Add([s]);
        }
        var kinds = clusters.Select(c => DirectionOf(c[0])).ToArray();

        var units = new List<List<int>>();
        int i = 0;
        while (i < clusters.Count)
        {
            if (kinds[i] != Direction.LeftToRight)
            {
                var cluster = new List<int>(clusters[i]);
                cluster[0] = Mirrors.GetValueOrDefault(cluster[0], cluster[0]);
                units.Add(cluster);
                i++;
                continue;
            }
            // A left-to-right run: up to its last left-to-right cluster before a right-to-left one.
            int end = i, j = i;
            while (j < clusters.Count && kinds[j] != Direction.RightToLeft)
            {
                if (kinds[j] == Direction.LeftToRight) end = j;
                j++;
            }
            units.Add(clusters.Skip(i).Take(end - i + 1).SelectMany(c => c).ToList());
            i = end + 1;
        }
        units.Reverse();
        return units.SelectMany(u => u).ToArray();
    }

    public static string Flip(string text) => Scalars.String(Flip(Scalars.Of(text)));
}
