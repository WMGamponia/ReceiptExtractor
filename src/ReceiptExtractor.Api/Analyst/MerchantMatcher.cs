namespace ReceiptExtractor.Api.Analyst;

public sealed record MerchantMatch(string Merchant, double Score);

/// <summary>
/// Fuzzy merchant lookup (Jaro-Winkler on <see cref="MerchantNames.Key"/>, written here: no new package) for the
/// model's find_merchant action and the merchant hints in the question context.
/// </summary>
public static class MerchantMatcher
{
    private const double FindThreshold = 0.75;
    private const double HintThreshold = 0.90;
    private const int MaxHints = 5;

    /// <summary>Jaro-Winkler similarity (prefix scale 0.1, up to 4 characters). 1 = identical, 0 = nothing shared.</summary>
    public static double JaroWinkler(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;

        var window = Math.Max(0, Math.Max(a.Length, b.Length) / 2 - 1);
        var aMatched = new bool[a.Length];
        var bMatched = new bool[b.Length];
        var matches = 0;
        for (var i = 0; i < a.Length; i++)
        {
            var from = Math.Max(0, i - window);
            var to = Math.Min(b.Length - 1, i + window);
            for (var j = from; j <= to; j++)
            {
                if (bMatched[j] || a[i] != b[j]) continue;
                aMatched[i] = bMatched[j] = true;
                matches++;
                break;
            }
        }
        if (matches == 0) return 0;

        var transpositions = 0;
        for (int i = 0, j = 0; i < a.Length; i++)
        {
            if (!aMatched[i]) continue;
            while (!bMatched[j]) j++;
            if (a[i] != b[j]) transpositions++;
            j++;
        }

        double m = matches;
        var jaro = (m / a.Length + m / b.Length + (m - transpositions / 2.0) / m) / 3;
        var prefix = 0;
        while (prefix < Math.Min(4, Math.Min(a.Length, b.Length)) && a[prefix] == b[prefix]) prefix++;
        return jaro + prefix * 0.1 * (1 - jaro);
    }

    /// <summary>Merchants whose key scores at least 0.75 against the name's key, best first (score rounded to 2 places).</summary>
    public static IReadOnlyList<MerchantMatch> Find(string name, IReadOnlyList<string> merchants, int max = 5)
    {
        var key = MerchantNames.Key(name);
        if (key.Length == 0) return [];

        return merchants.Distinct(StringComparer.Ordinal)
            .Select(m => new MerchantMatch(m, Math.Round(Score(key, MerchantNames.Key(m)), 2)))
            .Where(m => m.Score >= FindThreshold)
            .OrderByDescending(m => m.Score).ThenBy(m => m.Merchant, StringComparer.Ordinal)
            .Take(max)
            .ToList();
    }

    /// <summary>
    /// Merchants the question seems to name: any run of 1-3 words whose key equals a merchant's key or scores at least
    /// 0.90 against it. Merchants with keys under 3 characters ("SM") need an exact key match. At most 5, best first.
    /// </summary>
    public static IReadOnlyList<string> Hints(string question, IReadOnlyList<string> merchants)
    {
        var words = Words(question);
        var runs = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < words.Count; i++)
            for (var n = 1; n <= 3 && i + n <= words.Count; n++)
            {
                var key = MerchantNames.Key(string.Join(' ', words.Skip(i).Take(n)));
                if (key.Length > 0) runs.Add(key);
            }

        var best = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var merchant in merchants)
        {
            var merchantKey = MerchantNames.Key(merchant);
            if (merchantKey.Length == 0) continue;
            foreach (var run in runs)
            {
                var score = run == merchantKey ? 1
                    : merchantKey.Length < 3 ? 0
                    : JaroWinkler(run, merchantKey);
                if (score >= HintThreshold && score > best.GetValueOrDefault(merchant))
                    best[merchant] = score;
            }
        }

        return best.OrderByDescending(b => b.Value).ThenBy(b => b.Key, StringComparer.Ordinal)
            .Take(MaxHints).Select(b => b.Key).ToList();
    }

    private static double Score(string key, string merchantKey) =>
        merchantKey.Length == 0 ? 0 : JaroWinkler(key, merchantKey);

    private static List<string> Words(string text)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch)) current.Append(ch);
            else if (current.Length > 0) { words.Add(current.ToString()); current.Clear(); }
        }
        if (current.Length > 0) words.Add(current.ToString());
        return words;
    }
}
