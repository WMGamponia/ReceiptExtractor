using ReceiptExtractor.Api.LiveDemo;

namespace ReceiptExtractor.Tests;

/// <summary>The live demo's question checks (POST /api/ask), before any model call. Spec 2026-12-05, Part 2.</summary>
public sealed class LiveAskTests
{
    private static readonly DateOnly ManilaToday = new(2026, 12, 5);

    private static LiveAskReceipt Confirmed(string id = "r1", string? merchant = "Jollibee", decimal? total = 120.50m,
        string? category = "Food", decimal? discount = null, DateOnly? date = null, bool undated = false) =>
        new(id, "Confirmed", merchant, undated ? null : date ?? new DateOnly(2026, 12, 1), total, null, null, null,
            discount, null, category);

    private static LiveAskRequest Request(params LiveAskReceipt[] receipts) =>
        new("How much did I spend on food?", ManilaToday, receipts);

    private static string[] ReceiptErrors(LiveAskRequest request)
    {
        var (valid, errors) = request.Check(ManilaToday);
        Assert.Null(valid);
        return errors["receipts"];
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void A_question_is_needed(string? question)
    {
        var (valid, errors) = (Request() with { Question = question }).Check(ManilaToday);

        Assert.Null(valid);
        Assert.Equal(["Ask a question of up to 500 characters."], errors["question"]);
    }

    [Fact]
    public void A_question_is_at_most_500_characters()
    {
        var (valid, errors) = (Request() with { Question = new string('a', 501) }).Check(ManilaToday);

        Assert.Null(valid);
        Assert.Equal(["Ask a question of up to 500 characters."], errors["question"]);
        Assert.NotNull((Request() with { Question = new string('a', 500) }).Check(ManilaToday).Valid);
    }

    [Fact]
    public void At_most_500_receipts()
    {
        var receipts = Enumerable.Range(0, 501).Select(i => Confirmed($"r{i}")).ToArray();

        Assert.Equal(["At most 500 receipts at a time."], ReceiptErrors(Request(receipts)));
        Assert.NotNull(Request(receipts[..500]).Check(ManilaToday).Valid);
    }

    public static TheoryData<LiveAskReceipt[], string> Bad => new()
    {
        { [Confirmed("r1"), Confirmed("r1")], LiveAsk.DuplicateId },
        { [Confirmed("")], LiveAsk.BadId },
        { [Confirmed(new string('x', 65))], LiveAsk.BadId },
        { [Confirmed() with { Id = null }], LiveAsk.BadId },
        { [Confirmed() with { Status = "Deleted" }], LiveAsk.BadStatus },
        { [Confirmed() with { Status = "4" }], LiveAsk.BadStatus },
        { [Confirmed() with { Status = null }], LiveAsk.BadStatus },
        { [Confirmed(total: 0)], "Total is required and must be more than zero." },
        { [Confirmed(total: null)], "Total is required and must be more than zero." },
        { [Confirmed(category: "Toys")], "Category must be one of: Food, Groceries, Transport, Fuel, Health, Utilities, Shopping, Other." },
        { [Confirmed(discount: -1)], "Enter the discount as a positive amount." },
        { [Confirmed() with { VatExemptSales = -1 }], "VAT-exempt sales can't be negative." },
        { [Confirmed() with { ServiceCharge = -1 }], "Enter the service charge as a positive amount." },
        { [Confirmed(merchant: new string('m', 201))], LiveAsk.LongMerchant },
    };

    [Theory]
    [MemberData(nameof(Bad))]
    public void Rejects_receipts_the_app_would_reject(LiveAskReceipt[] receipts, string message)
    {
        Assert.Equal([message], ReceiptErrors(Request(receipts)));
    }

    [Fact]
    public void Ignores_the_fields_of_receipts_not_confirmed()
    {
        var waiting = new LiveAskReceipt("r1", "NeedsReview", "Jollibee", null, -5m, null, null, null, -1m, null, "Toys");

        var valid = Request(waiting).Check(ManilaToday).Valid;

        Assert.NotNull(valid);
        var row = Assert.Single(valid.Receipts);
        Assert.Equal(new ReceiptExtractor.Api.Analyst.AnalystReceipt("r1", "NeedsReview", null, null, null, null, null,
            null, null, null, null), row);
    }

    [Fact]
    public void Takes_a_confirmed_receipt_without_a_date()
    {
        var valid = Request(Confirmed(undated: true)).Check(ManilaToday).Valid;

        Assert.NotNull(valid);
        Assert.Null(Assert.Single(valid.Receipts).Date);
    }

    [Fact]
    public void Takes_no_receipts()
    {
        Assert.Empty((Request() with { Receipts = null }).Check(ManilaToday).Valid!.Receipts);
    }

    [Theory]
    [InlineData(-2, 0)]
    [InlineData(2, 0)]
    [InlineData(-1, -1)]
    [InlineData(1, 1)]
    public void Today_is_the_visitors_when_within_a_day_of_Manila(int offDays, int keptDays)
    {
        var valid = (Request() with { Today = ManilaToday.AddDays(offDays) }).Check(ManilaToday).Valid;

        Assert.Equal(ManilaToday.AddDays(keptDays), valid!.Today);
    }

    [Fact]
    public void Today_is_Manilas_when_not_sent()
    {
        Assert.Equal(ManilaToday, (Request() with { Today = null }).Check(ManilaToday).Valid!.Today);
    }

    [Fact]
    public void Cleans_up_the_merchant_and_category_like_the_app()
    {
        var valid = Request(Confirmed(merchant: "  Jollibee   Ayala ", category: "food")).Check(ManilaToday).Valid;

        var row = Assert.Single(valid!.Receipts);
        Assert.Equal("Jollibee Ayala", row.Merchant);
        Assert.Equal("Food", row.Category);
        Assert.Equal("How much did I spend on food?", valid.Question);
    }

    [Fact]
    public void Keeps_the_confirmed_fields()
    {
        var sent = new LiveAskReceipt("r1", "Confirmed", "Jollibee", new DateOnly(2026, 12, 1), 120.50m, 12.91m,
            107.59m, 0m, 5m, 2m, "Food");

        var row = Assert.Single(Request(sent).Check(ManilaToday).Valid!.Receipts);

        Assert.Equal(new ReceiptExtractor.Api.Analyst.AnalystReceipt("r1", "Confirmed", "Jollibee",
            new DateOnly(2026, 12, 1), 120.50m, 12.91m, 107.59m, 0m, 5m, 2m, "Food"), row);
    }
}
