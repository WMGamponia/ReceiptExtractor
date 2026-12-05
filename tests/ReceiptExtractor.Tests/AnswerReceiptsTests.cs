using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>The receipts behind an answer (docs/superpowers/specs/2026-12-05-answer-receipts-design.md, Part 1).</summary>
public sealed class AnswerReceiptsTests
{
    private static readonly AnalystReceipt[] Sample =
    [
        new("J1", "Confirmed", "Jollibee", new DateOnly(2026, 10, 5), 100m, null, null, null, null, null, "Food"),
        new("J2", "Confirmed", "Jollibee", new DateOnly(2026, 10, 12), 250.50m, 26.84m, 223.66m, null, null, null, "Food"),
        new("J3", "Confirmed", "Jollibee", new DateOnly(2026, 10, 20), 80m, null, null, null, null, null, "Food"),
        new("G1", "Confirmed", "Grab", new DateOnly(2026, 10, 3), 150m, null, null, null, 0m, null, "Transport"),
        new("G2", "Confirmed", "Grab", new DateOnly(2026, 10, 25), 90m, null, null, null, 0m, null, "Transport"),
        new("M1", "Confirmed", "Mang Inasal", new DateOnly(2026, 9, 15), 300m, null, null, null, null, null, "Food"),
    ];

    private static AnswerReceipts? Find(string sql, IReadOnlyList<AnalystReceipt>? receipts = null, AnalystOptions? options = null)
    {
        options ??= new AnalystOptions();
        using var connection = AnalystConnection.FromReceipts(receipts ?? Sample);
        var verdict = SqlGuard.Run(connection, sql, options);
        Assert.True(verdict.Executed, verdict.BlockedReason);
        return AnswerReceipts.Find(connection, sql, verdict.Result!, options, CancellationToken.None);
    }

    private static string[] Ids(AnswerReceipts list) => list.Items.Select(i => i.Id).ToArray();

    [Fact]
    public void Sum_and_count_reconcile()
    {
        var list = Find("SELECT round(sum(total_php), 2) AS total_php, count(*) AS n FROM v_receipts " +
            "WHERE merchant = 'Jollibee' AND receipt_date BETWEEN '2026-10-01' AND '2026-10-31'");

        Assert.NotNull(list);
        Assert.Equal(3, list.Count);
        Assert.Equal("total_php", list.Measure);
        Assert.Equal(430.5, Convert.ToDouble(list.Sum), 2);
        Assert.Equal("newest", list.Order);
        Assert.Equal(["J3", "J2", "J1"], Ids(list));
        Assert.Equal(new DateOnly(2026, 10, 20).ToString("yyyy-MM-dd"), list.Items[0].Date);
        Assert.Equal("Jollibee", list.Items[0].Merchant);
        Assert.Equal("Food", list.Items[0].Category);
    }

    [Fact]
    public void Alias_lower_case_and_semicolon_are_fine()
    {
        var list = Find("select count(*) from v_receipts r where r.category = 'Food';");

        Assert.Equal(4, list?.Count);
    }

    [Fact]
    public void Vat_answer_uses_vat_as_measure()
    {
        var list = Find("SELECT round(sum(vat_php), 2) AS vat FROM v_receipts WHERE merchant = 'Jollibee'");

        Assert.NotNull(list);
        Assert.Equal("vat_php", list.Measure);
        Assert.Equal(26.84, Convert.ToDouble(list.Sum), 2);
        Assert.Equal(26.84, Convert.ToDouble(list.Items.Single(i => i.Id == "J2").Value), 2);
        Assert.Null(list.Items.Single(i => i.Id == "J1").Value);
    }

    [Fact]
    public void Unnamed_column_does_not_count()
    {
        // 0.0 equals the Grab receipts' discount sum, but the query never names discount_php.
        Assert.Null(Find("SELECT 0.0 AS x FROM v_receipts WHERE merchant = 'Grab' LIMIT 1"));
    }

    [Fact]
    public void Mismatched_value_gives_none()
    {
        Assert.Null(Find("SELECT 123.45 AS total_php FROM v_receipts WHERE merchant = 'Jollibee' LIMIT 1"));
    }

    [Fact]
    public void Grouped_breakdown_reconciles()
    {
        var list = Find("SELECT category, round(sum(total_php), 2) AS t FROM v_receipts " +
            "WHERE receipt_date BETWEEN '2026-10-01' AND '2026-10-31' GROUP BY category");

        Assert.Equal(5, list?.Count);
        Assert.Equal(670.5, Convert.ToDouble(list!.Sum), 2);
    }

    [Fact]
    public void Top_n_gives_none()
    {
        Assert.Null(Find("SELECT category, round(sum(total_php), 2) AS t FROM v_receipts " +
            "WHERE receipt_date BETWEEN '2026-10-01' AND '2026-10-31' GROUP BY category ORDER BY t DESC LIMIT 1"));
    }

    [Fact]
    public void Having_gives_none()
    {
        Assert.Null(Find("SELECT category, round(sum(total_php), 2) AS t FROM v_receipts " +
            "WHERE receipt_date BETWEEN '2026-10-01' AND '2026-10-31' GROUP BY category HAVING sum(total_php) > 300"));
    }

    [Fact]
    public void Largest_by_max()
    {
        var list = Find("SELECT max(total_php) AS biggest FROM v_receipts");

        Assert.Equal("largest", list?.Order);
        Assert.Equal("M1", list!.Items[0].Id);
        Assert.Equal(6, list.Count);
    }

    [Fact]
    public void Largest_by_order_limit()
    {
        var list = Find("SELECT total_php, merchant FROM v_receipts ORDER BY total_php DESC LIMIT 1");

        Assert.Equal("largest", list?.Order);
        Assert.Equal(["M1", "J2", "G1", "J1", "G2", "J3"], Ids(list!));
    }

    [Fact]
    public void Smallest_by_min()
    {
        var list = Find("SELECT min(total_php) AS smallest FROM v_receipts WHERE category = 'Food'");

        Assert.Equal("smallest", list?.Order);
        Assert.Equal("J3", list!.Items[0].Id);
    }

    [Fact]
    public void Single_receipt_sum_stays_newest()
    {
        var list = Find("SELECT round(sum(total_php), 2) AS total_php FROM v_receipts WHERE merchant = 'Mang Inasal'");

        Assert.Equal(1, list?.Count);
        Assert.Equal("newest", list!.Order);
    }

    [Theory]
    [InlineData("SELECT count(*) FROM v_receipts WHERE total_php > (SELECT avg(total_php) FROM v_receipts)")]
    [InlineData("SELECT count(*) FROM v_receipts a JOIN v_merchants m ON m.merchant = a.merchant")]
    [InlineData("SELECT count(*) FROM v_receipts UNION SELECT count(*) FROM v_receipts")]
    [InlineData("WITH x AS (SELECT * FROM v_receipts) SELECT count(*) FROM x")]
    [InlineData("SELECT sum(receipt_count) FROM v_merchants")]
    [InlineData("SELECT count(*) FROM v_receipts, v_receipts b")]
    public void Shapes_rejected(string sql)
    {
        Assert.Null(Find(sql));
    }

    [Fact]
    public void Sql_words_in_a_literal_never_give_a_wrong_list()
    {
        AnalystReceipt[] receipts =
        [
            .. Sample,
            new("X1", "Confirmed", "x GROUP BY y", new DateOnly(2026, 10, 1), 10m, null, null, null, null, null, "Other"),
        ];

        var list = Find("SELECT count(*) FROM v_receipts WHERE merchant = 'x GROUP BY y'", receipts);

        Assert.True(list is null || list.Count == 1);
    }

    // Final review: a value may only match the stat its expression can produce.
    [Theory]
    [InlineData("SELECT total_php, receipt_date FROM v_receipts WHERE merchant = 'Grab' ORDER BY receipt_date DESC LIMIT 1")]
    [InlineData("SELECT round(sum(CASE WHEN receipt_date >= '2026-10-01' THEN total_php ELSE 0 END), 2) AS oct, " +
        "round(sum(CASE WHEN receipt_date < '2026-10-01' THEN total_php ELSE 0 END), 2) AS sep FROM v_receipts")]
    [InlineData("SELECT round(sum(total_php) FILTER (WHERE category = 'Transport'), 2) AS t FROM v_receipts " +
        "WHERE receipt_date BETWEEN '2026-10-01' AND '2026-10-31'")]
    [InlineData("SELECT round(sum(iif(category = 'Transport', total_php, 0)), 2) AS t FROM v_receipts")]
    [InlineData("SELECT total_php FROM v_receipts WHERE merchant = 'Grab' LIMIT 1")]
    [InlineData("SELECT count(*) FROM v_receipts LIMIT 1 OFFSET 0")]
    [InlineData("SELECT count(*) FROM v_receipts LIMIT 0, 1")]
    public void Coincidences_give_none(string sql)
    {
        Assert.Null(Find(sql));
    }

    [Fact]
    public void A_comment_does_not_change_the_order()
    {
        var list = Find("SELECT count(*) FROM v_receipts WHERE merchant = 'Jollibee' -- my note");

        Assert.Equal(["J3", "J2", "J1"], Ids(list!));
    }

    [Fact]
    public void Nothing_counted_gives_none()
    {
        Assert.Null(Find("SELECT 'Nope' AS m, count(*) AS n FROM v_receipts WHERE merchant = 'Nope'"));
    }

    [Fact]
    public void A_named_column_wins_over_the_count()
    {
        AnalystReceipt[] receipts =
        [
            new("V1", "Confirmed", "Shop", new DateOnly(2026, 10, 1), 10m, 1m, null, null, null, null, "Other"),
            new("V2", "Confirmed", "Shop", new DateOnly(2026, 10, 2), 10m, 2m, null, null, null, null, "Other"),
        ];

        var list = Find("SELECT round(sum(vat_php), 2) AS vat FROM v_receipts", receipts); // ₱3.00 VAT, 2 receipts

        Assert.Equal("vat_php", list?.Measure);
        receipts[1] = receipts[1] with { VatAmount = 1m }; // ₱2.00 VAT equals the count of 2
        Assert.Equal("vat_php", Find("SELECT round(sum(vat_php), 2) AS vat FROM v_receipts", receipts)?.Measure);
    }

    private static AnalystReceipt[] Many(int n) => Enumerable.Range(0, n)
        .Select(i => new AnalystReceipt($"R{i}", "Confirmed", "Shop", new DateOnly(2026, 1, 1).AddDays(i), 10m + i,
            null, null, null, null, null, "Other"))
        .ToArray();

    [Fact]
    public void Capped_at_200()
    {
        var list = Find("SELECT count(*) FROM v_receipts", Many(250));

        Assert.Equal(250, list?.Count);
        Assert.Equal(AnswerReceipts.MaxItems, list!.Items.Count);
        Assert.Equal("R249", list.Items[0].Id);
    }

    [Fact]
    public void Small_MaxRows_gives_none()
    {
        Assert.Null(Find("SELECT count(*) FROM v_receipts", Many(60), new AnalystOptions { MaxRows = 50 }));
    }
}
