using System.Runtime.CompilerServices;
using System.Text.Json;
using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>
/// How often answers come with their receipts: the SQL the models actually wrote (the committed eval outputs) run on
/// the eval's fixture.db. Re-running the eval changes these files; the floor absorbs small changes.
/// </summary>
public class AnswerReceiptsCoverageTests
{
    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));

    private static Dictionary<string, AnswerReceipts?> Lists(string model)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(RepoFile($"eval/analyst/outputs/{model}.json")));
        var fixture = RepoFile("eval/analyst/fixture.db");
        Assert.True(File.Exists(fixture), "eval/analyst/fixture.db is missing: run python -m eval.analyst.fixture first.");
        using var connection = AnalystConnection.Open(fixture);
        var options = new AnalystOptions();
        var lists = new Dictionary<string, AnswerReceipts?>();
        foreach (var c in json.RootElement.GetProperty("cases").EnumerateArray())
        {
            if (c.GetProperty("refused").GetBoolean() || c.GetProperty("failed").GetBoolean()) continue;
            if (c.GetProperty("sql").GetString() is not { Length: > 0 } sql) continue;
            var verdict = SqlGuard.Run(connection, sql, options);
            if (!verdict.Executed) continue;
            lists[c.GetProperty("id").GetString()!] = AnswerReceipts.Find(connection, sql, verdict.Result!, options, default);
        }
        return lists;
    }

    [Theory]
    [InlineData("routed")]
    [InlineData("local")]
    public void Most_answers_come_with_their_receipts(string model)
    {
        var lists = Lists(model);

        Assert.True(lists.Values.Count(l => l is not null) >= 25,
            $"Only {lists.Values.Count(l => l is not null)} of {lists.Count} answers got a list.");
        Assert.Equal(6, lists["jollibee-last-month"]?.Count);
        Assert.Equal("vat_php", lists["vat-this-year"]?.Measure);
        Assert.Equal("largest", lists["biggest-purchase"]?.Order);
        foreach (var id in new[] { "top5-merchants", "top-category-year", "top3-categories", "food-oct-vs-sep", "grab-vs-angkas" })
            Assert.True(lists.GetValueOrDefault(id) is null, $"{id} should get no list.");
    }
}
