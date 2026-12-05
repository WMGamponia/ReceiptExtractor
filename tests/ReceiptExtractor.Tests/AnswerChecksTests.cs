using System.Runtime.CompilerServices;
using System.Text.Json;
using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>Code formats the numbers and checks that the answer model added none of its own.</summary>
public sealed class AnswerChecksTests
{
    private static readonly object?[][] OneRow = [[1234.5, 3L]];

    [Fact]
    public void Formats_money_counts_and_nulls()
    {
        Assert.Equal("₱1,234.50", AnswerChecks.Format("total", 1234.5));
        Assert.Equal("12.35", AnswerChecks.Format("share_pct", 12.345));
        Assert.Equal("3.00", AnswerChecks.Format("avg_count", 3.0));
        Assert.Equal("1,234", AnswerChecks.Format("n", 1234L));
        Assert.Equal("Grab", AnswerChecks.Format("merchant", "Grab"));
        Assert.Equal("none", AnswerChecks.Format("total", null));
        Assert.Equal("-₱20.00", AnswerChecks.Format("difference_php", -20.0));
    }

    [Fact]
    public void RowsJson_caps_rows()
    {
        var rows = Enumerable.Range(1, 60).Select(i => new object?[] { "M" + i, (double)i }).ToList();

        var json = JsonDocument.Parse(AnswerChecks.RowsJson(["merchant", "total_php"], rows)).RootElement;

        Assert.Equal(60, json.GetProperty("row_count").GetInt32());
        Assert.Equal(50, json.GetProperty("rows").GetArrayLength());
        Assert.Equal("₱1.00", json.GetProperty("rows")[0].GetProperty("total_php").GetString());
        Assert.Equal(["merchant", "total_php"], json.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
    }

    [Fact]
    public void Numbers_parses_peso_amounts()
    {
        Assert.Equal([1234.50m, 3m, 12.5m], AnswerChecks.Numbers("You spent ₱1,234.50 on 3 trips (12.5%)."));
        Assert.Equal([1000m], AnswerChecks.Numbers("About 1,000, give or take."));
    }

    private static IReadOnlySet<decimal> Allowed(string question = "How much?", string sql = "SELECT 1",
        IReadOnlyList<object?[]>? rows = null) =>
        AnswerChecks.AllowedNumbers(question, sql, rows ?? OneRow, (rows ?? OneRow).Count);

    [Fact]
    public void Answer_with_row_numbers_passes()
    {
        Assert.True(AnswerChecks.NumbersCheck("₱1,234.50 across 3 receipts", Allowed()));
    }

    [Fact]
    public void Made_up_number_fails()
    {
        Assert.False(AnswerChecks.NumbersCheck("₱1,300.00 across 3 receipts", Allowed()));
    }

    [Fact]
    public void Numbers_from_the_question_are_allowed()
    {
        Assert.True(AnswerChecks.NumbersCheck("Your top 5 are listed.", Allowed(question: "top 5 merchants")));
    }

    [Fact]
    public void Row_count_is_allowed()
    {
        object?[][] rows = [["Grab"], ["Jollibee"]];

        Assert.True(AnswerChecks.NumbersCheck("You went to 2 merchants.", Allowed(rows: rows)));
    }

    [Fact]
    public void Dates_from_sql_and_rows_are_allowed()
    {
        var sql = "SELECT 1 WHERE receipt_date BETWEEN '2026-10-01' AND '2026-10-31'";
        Assert.True(AnswerChecks.NumbersCheck("In October 2026 (1-31)", Allowed(sql: sql)));

        object?[][] rows = [["2026-09", 10.0]];
        Assert.True(AnswerChecks.NumbersCheck("Month 9 of 2026: ₱10.00", Allowed(rows: rows)));
    }

    [Fact]
    public void Rounded_row_values_are_allowed()
    {
        object?[][] rows = [[12.345]];

        Assert.True(AnswerChecks.NumbersCheck("12.35 percent", Allowed(rows: rows)));
        Assert.False(AnswerChecks.NumbersCheck("12.4 percent", Allowed(rows: rows)));
    }

    [Fact]
    public void Template_single_value()
    {
        Assert.Equal("The answer is ₱400.50.", AnswerChecks.Template(["total"], [[400.5]]));
    }

    [Fact]
    public void Template_lists_rows()
    {
        var rows = Enumerable.Range(1, 12).Select(i => new object?[] { "M" + i, (double)i }).ToList();

        var text = AnswerChecks.Template(["merchant", "total_php"], rows);

        var lines = text.Split('\n');
        Assert.Equal("Here's what I found:", lines[0]);
        Assert.Equal("- merchant: M1, total_php: ₱1.00", lines[1]);
        Assert.Equal(12, lines.Length);
        Assert.Equal("(and 2 more)", lines[^1]);
    }

    [Fact]
    public void Cut_off_rows_say_more_than()
    {
        var rows = Enumerable.Range(1, 3).Select(i => new object?[] { "M" + i }).ToList();

        var json = JsonDocument.Parse(AnswerChecks.RowsJson(["merchant"], rows, truncated: true)).RootElement;
        Assert.Equal("more than 3", json.GetProperty("row_count").GetString());

        Assert.EndsWith("\n(and more)", AnswerChecks.Template(["merchant"], rows, truncated: true));
        Assert.False(AnswerChecks.NumbersCheck("You have 3 merchants.",
            AnswerChecks.AllowedNumbers("q", "SELECT merchant FROM v_receipts", [], rowCount: null)));
    }

    // Shared with the demo site's analyst (web/src/demo/analystAnswers.ts).
    [Fact]
    public void ReviewLines_wording()
    {
        var cases = JsonDocument.Parse(File.ReadAllText(RepoFile("tests/review-lines-cases.json"))).RootElement
            .GetProperty("cases").EnumerateArray().ToList();
        Assert.NotEmpty(cases);
        foreach (var c in cases)
            Assert.Equal(c.GetProperty("text").GetString(),
                AnswerChecks.ReviewLines(c.GetProperty("unconfirmed").GetInt32(), c.GetProperty("undated").GetInt32()));
    }

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));
}
