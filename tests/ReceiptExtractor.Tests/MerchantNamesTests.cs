using System.Runtime.CompilerServices;
using System.Text.Json;
using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>Merchant grouping for the analyst. Cases shared with the eval's Python port: tests/merchant-cases.json.</summary>
public class MerchantNamesTests
{
    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));

    private static JsonElement Shared(string property) =>
        JsonDocument.Parse(File.ReadAllText(RepoFile("tests/merchant-cases.json"))).RootElement.GetProperty(property);

    public static TheoryData<string, string> KeyCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var c in Shared("cases").EnumerateArray())
            data.Add(c.GetProperty("raw").GetString()!, c.GetProperty("key").GetString()!);
        return data;
    }

    [Theory]
    [MemberData(nameof(KeyCases))]
    public void Key_matches_shared_cases(string raw, string key) => Assert.Equal(key, MerchantNames.Key(raw));

    [Fact]
    public void Canonicalize_matches_shared_groups()
    {
        foreach (var group in Shared("groups").EnumerateArray())
        {
            var raw = group.GetProperty("raw").EnumerateArray().Select(r => r.GetString()).ToList();
            var map = MerchantNames.Canonicalize(raw);

            var expected = group.GetProperty("display").GetString();
            Assert.All(raw, r => Assert.Equal(expected, map[r!]));
        }
    }

    [Fact]
    public void Blank_names_are_skipped() => Assert.Empty(MerchantNames.Canonicalize([null, "", "  "]));

    [Fact]
    public void Empty_keys_never_merge_two_names()
    {
        var map = MerchantNames.Canonicalize(["Corp", "!!!", "Jollibee"]);

        Assert.False(map.ContainsKey("Corp"));
        Assert.False(map.ContainsKey("!!!"));
        Assert.Equal("Jollibee", map["Jollibee"]);
    }

    [Fact]
    public void Unrelated_merchants_stay_apart()
    {
        var map = MerchantNames.Canonicalize(["Grab", "Shell", "Petron"]);

        Assert.Equal(3, map.Values.Distinct().Count());
    }
}
