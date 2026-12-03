using System.Reflection;
using System.Text.Json;

namespace ReceiptExtractor.Api.Analyst;

/// <summary>
/// Groups the spellings of one merchant ("JOLLIBEE FOODS CORP", "Jollibee") under one display name for the analyst.
/// Same rules as the eval's Python port; shared cases in tests/merchant-cases.json.
/// </summary>
public static class MerchantNames
{
    // Company words that say nothing about which merchant it is. Only stripped from the end.
    private static readonly HashSet<string> Suffixes =
    [
        "corporation", "corp", "incorporated", "inc", "co", "company", "foods", "food", "ltd", "philippines", "phils",
    ];

    /// <summary>key → canonical name, from merchant-aliases.json (the canonical name's own key included).</summary>
    private static readonly Lazy<Dictionary<string, string>> Aliases = new(LoadAliases);

    /// <summary>
    /// Matching key: lower-case words (letters and digits only), trailing company words dropped, joined without
    /// spaces. "Mercury Drug Corp." → "mercurydrug". Names with nothing left (e.g. "Corp") give "".
    /// </summary>
    public static string Key(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var ch in raw.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
                current.Append(ch);
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0)
            words.Add(current.ToString());

        while (words.Count > 0 && Suffixes.Contains(words[^1]))
            words.RemoveAt(words.Count - 1);

        return string.Concat(words);
    }

    /// <summary>
    /// Raw name (as stored) → display name. Names with the same key, or in the same alias group, share one display
    /// name: the alias's canonical name, else the group's most frequent spelling (ties: alphabetically first,
    /// ordinal). Pass every stored name, repeats included, so frequency counts. Blank names and names whose key is
    /// empty are left out (the caller shows them as printed).
    /// </summary>
    public static IReadOnlyDictionary<string, string> Canonicalize(IEnumerable<string?> rawNames)
    {
        var byGroup = new Dictionary<string, Dictionary<string, int>>(); // group key → spelling → count
        foreach (var raw in rawNames)
        {
            var key = Key(raw);
            if (key.Length == 0)
                continue;
            var group = Aliases.Value.TryGetValue(key, out var canonical) ? "alias:" + canonical : key;
            if (!byGroup.TryGetValue(group, out var spellings))
                byGroup[group] = spellings = new Dictionary<string, int>(StringComparer.Ordinal);
            spellings[raw!] = spellings.GetValueOrDefault(raw!) + 1;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (group, spellings) in byGroup)
        {
            var display = group.StartsWith("alias:", StringComparison.Ordinal)
                ? group["alias:".Length..]
                : spellings.OrderByDescending(s => s.Value).ThenBy(s => s.Key, StringComparer.Ordinal).First().Key;
            foreach (var spelling in spellings.Keys)
                map[spelling] = display;
        }
        return map;
    }

    private static Dictionary<string, string> LoadAliases()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("analyst/merchant-aliases.json")
            ?? throw new InvalidOperationException("Embedded resource analyst/merchant-aliases.json is missing.");
        using var json = JsonDocument.Parse(stream);

        var aliases = new Dictionary<string, string>();
        foreach (var group in json.RootElement.EnumerateObject().Where(p => !p.Name.StartsWith('_')))
        {
            aliases[Key(group.Name)] = group.Name;
            foreach (var spelling in group.Value.EnumerateArray())
                aliases[Key(spelling.GetString())] = group.Name;
        }
        return aliases;
    }
}
