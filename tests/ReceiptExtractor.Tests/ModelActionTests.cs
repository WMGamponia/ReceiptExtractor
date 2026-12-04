using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>The model's replies: one JSON action each, checked in code before anything runs.</summary>
public sealed class ModelActionTests
{
    private const string RunSqlJson =
        """{"action":"run_sql","query":"SELECT 1","interpretation":"Total spent last month."}""";

    [Fact]
    public void Parses_each_action()
    {
        Assert.True(ModelActions.TryParse(RunSqlJson, out var run, out _));
        Assert.Equal(new RunSql("SELECT 1", "Total spent last month."), run);

        Assert.True(ModelActions.TryParse("""{"action":"find_merchant","name":"jolibee"}""", out var find, out _));
        Assert.Equal(new FindMerchant("jolibee"), find);

        Assert.True(ModelActions.TryParse("""{"action":"cannot_answer","reason":"No items."}""", out var cannot, out _));
        Assert.Equal(new CannotAnswer("No items."), cannot);
    }

    [Fact]
    public void Fenced_json_is_accepted()
    {
        Assert.True(ModelActions.TryParse($"```json\n{RunSqlJson}\n```", out var fenced, out _));
        Assert.IsType<RunSql>(fenced);

        Assert.True(ModelActions.TryParse($"Here you go: {RunSqlJson}", out var prefixed, out _));
        Assert.IsType<RunSql>(prefixed);
    }

    public static TheoryData<string> Invalid => new()
    {
        "I think you spent a lot.",
        "{}",
        """{"action":"drop"}""",
        """{"action":"run_sql","interpretation":"x"}""",
        $$"""{"action":"run_sql","query":"{{new string('x', SqlGuard.MaxQueryLength + 1)}}","interpretation":"x"}""",
        """{"action":"run_sql","query":"SELECT 1","interpretation":" "}""",
        $$"""{"action":"find_merchant","name":"{{new string('x', 101)}}"}""",
        """{"action":"cannot_answer","reason":"  "}""",
        """{"action":42}""",
        """[1,2]""",
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void Invalid_actions_are_errors(string content)
    {
        Assert.False(ModelActions.TryParse(content, out var action, out var error));
        Assert.Null(action);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Schemas_are_objects()
    {
        Assert.Equal(["run_sql", "find_merchant", "cannot_answer"], ModelActions.Schema.GetProperty("properties")
            .GetProperty("action").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["answer"],
            ModelActions.AnswerSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void Answer_parses_and_rejects_blank()
    {
        Assert.True(ModelActions.TryParseAnswer("""{"answer":"You spent ₱1.00."}""", out var answer));
        Assert.Equal("You spent ₱1.00.", answer);

        Assert.False(ModelActions.TryParseAnswer("""{"answer":" "}""", out _));
        Assert.False(ModelActions.TryParseAnswer("plain text", out _));
    }
}
