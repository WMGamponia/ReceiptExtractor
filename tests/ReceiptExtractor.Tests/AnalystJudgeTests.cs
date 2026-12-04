using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>The eval's faithfulness judge: one answer checked against the data it was written from.</summary>
public sealed class AnalystJudgeTests
{
    private const string Data = """{"columns":["total_php"],"row_count":1,"rows":[{"total_php":"₱180.00"}]}""";

    private static Task<JudgeVerdict> Judge(ScriptedGateway gateway) =>
        new AnalystJudge(gateway).JudgeAsync("How much in total?", Data, "You spent ₱180.00.", CancellationToken.None);

    [Fact]
    public async Task Pass_verdict_is_returned()
    {
        var gateway = new ScriptedGateway("""{"verdict":"pass","reason":"All numbers match."}""");

        var verdict = await Judge(gateway);

        Assert.Equal(new JudgeVerdict("pass", "All numbers match.", "qwen3:14b"), verdict);
        var request = Assert.Single(gateway.Requests);
        Assert.Equal((LlmTask.Judge, "judge"), (request.Task, request.Tier));
        Assert.Equal(ModelActions.JudgeSchema.GetRawText(), request.Schema!.Value.GetRawText());
        Assert.Equal(AnalystResources.JudgePrompt, request.Messages[0].Content);
        Assert.Contains("```json\n" + Data + "\n```", request.Messages[1].Content);
        Assert.Contains("You spent ₱180.00.", request.Messages[1].Content);
        Assert.Contains("How much in total?", request.Messages[1].Content);
    }

    [Fact]
    public async Task Fail_verdict_keeps_its_reason()
    {
        var verdict = await Judge(new ScriptedGateway("""{"verdict":"fail","reason":"₱200.00 isn't in the data."}"""));

        Assert.Equal(("fail", "₱200.00 isn't in the data."), (verdict.Verdict, verdict.Reason));
    }

    [Theory]
    [InlineData("looks fine")]
    [InlineData("""{"verdict":"maybe","reason":"hm"}""")]
    [InlineData("""{"verdict":"pass"}""")]
    public async Task Unparseable_judge_reply_is_an_error(string reply)
    {
        var verdict = await Judge(new ScriptedGateway(reply));

        Assert.Equal(("error", "The judge's reply wasn't usable."), (verdict.Verdict, verdict.Reason));
    }

    [Fact]
    public async Task Judge_down_is_an_error_not_a_crash()
    {
        Assert.Equal(new JudgeVerdict("error", "down", null),
            await Judge(new ScriptedGateway(new LlmUnavailableException("down"))));
        Assert.Equal("error", (await Judge(new ScriptedGateway(new LlmException("empty")))).Verdict);
    }
}
