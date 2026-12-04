using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>Fuzzy merchant matching for find_merchant and the hints in the question context.</summary>
public sealed class MerchantMatcherTests
{
    private static readonly string[] Merchants = ["Jollibee", "Mercury Drug", "Grab"];

    [Theory]
    [InlineData("MARTHA", "MARHTA", 0.961)]
    [InlineData("DWAYNE", "DUANE", 0.840)]
    [InlineData("DIXON", "DICKSONX", 0.813)]
    [InlineData("abc", "abc", 1.0)]
    [InlineData("", "abc", 0.0)]
    [InlineData("abc", "", 0.0)]
    public void JaroWinkler_matches_known_values(string a, string b, double expected)
    {
        Assert.Equal(expected, MerchantMatcher.JaroWinkler(a, b), 0.001);
    }

    [Fact]
    public void Find_ranks_spellings()
    {
        Assert.Equal("Jollibee", MerchantMatcher.Find("jolibee", Merchants)[0].Merchant);

        var exact = MerchantMatcher.Find("JOLLIBEE FOODS CORP", Merchants)[0];
        Assert.Equal(("Jollibee", 1.0), (exact.Merchant, exact.Score));

        Assert.Empty(MerchantMatcher.Find("xyz", Merchants));
    }

    [Fact]
    public void Find_returns_at_most_max_best_first()
    {
        string[] many = ["Jollibee", "Jolibee", "Jollibe", "Jollybee", "Jolli", "Jollibees", "Jollibea"];

        var found = MerchantMatcher.Find("jollibee", many, max: 3);

        Assert.Equal(3, found.Count);
        Assert.Equal("Jollibee", found[0].Merchant);
        Assert.True(found[0].Score >= found[1].Score && found[1].Score >= found[2].Score);
    }

    [Fact]
    public void Hints_pick_merchants_from_the_question()
    {
        Assert.Equal(["Grab"], MerchantMatcher.Hints("Magkano ang nagastos ko sa Grab noong nakaraang buwan?", Merchants));

        var both = MerchantMatcher.Hints("How much at jolibee and mercury drug last month", Merchants);
        Assert.Contains("Jollibee", both);
        Assert.Contains("Mercury Drug", both);

        Assert.Empty(MerchantMatcher.Hints("How much did I spend?", Merchants));
    }

    [Fact]
    public void Short_merchant_names_need_an_exact_match()
    {
        string[] merchants = ["SM", "Grab"];

        Assert.Equal(["SM"], MerchantMatcher.Hints("SM last week", merchants));
        Assert.Empty(MerchantMatcher.Hints("small things", merchants));
    }
}
