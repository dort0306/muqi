namespace Muqi.Domain;

public static class Matching
{
    public static (double Score, double Title, double Context, bool YearConflict) Score(
        MediaName parsed, string title, string original, int? year, string? folder, IEnumerable<string>? aliases = null)
    {
        double t = Math.Max(Similarity(parsed.Title, title), Similarity(parsed.Title, original));
        bool hasContext = !string.IsNullOrWhiteSpace(folder);
        double c = hasContext ? Math.Max(Similarity(folder!, title), Similarity(folder!, original)) : .5;
        foreach (string alias in aliases ?? [])
        {
            t = Math.Max(t, Similarity(parsed.Title, alias));
            if (hasContext) c = Math.Max(c, Similarity(folder!, alias));
        }
        bool conflict = parsed.Year is int a && year is int b && Math.Abs(a - b) > 1;
        if (parsed.Year is not int expected) return (.8 * t + .2 * c, t, c, false);
        double y = year == expected ? 1 : year is int candidate && Math.Abs(candidate - expected) == 1 ? .6 : 0;
        return (.60 * t + .25 * y + .15 * c, t, c, conflict);
    }

    public static double Similarity(string left, string right)
    {
        string a = Names.Key(left);
        string b = Names.Key(right);
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;
        HashSet<string> x = Tokens(a);
        HashSet<string> y = Tokens(b);
        double dice = 2d * x.Count(y.Contains) / (x.Count + y.Count);
        if (a.Length > 256 || b.Length > 256) return dice;
        int[] previous = Enumerable.Range(0, b.Length + 1).ToArray();
        int[] current = new int[previous.Length];
        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return Math.Max(dice, 1 - (double)previous[b.Length] / Math.Max(a.Length, b.Length));
    }

    private static HashSet<string> Tokens(string value)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (string word in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.Length >= 2 && word.Any(c => c is >= '\u3400' and <= '\u9fff'))
            {
                for (int i = 0; i < word.Length - 1; i++) tokens.Add(word.Substring(i, 2));
            }
            else tokens.Add(word);
        }
        return tokens;
    }
}

