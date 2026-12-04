using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.Analyst;
using static ReceiptExtractor.Tests.ScriptedGateway;

namespace ReceiptExtractor.Tests;

/// <summary>The eval runner: questions in as JSON lines on stdin, one result line each on stdout.</summary>
public sealed class AnalystEvalRunnerTests : IDisposable
{
    private const string Total = "SELECT round(sum(total_php),2) AS total FROM v_receipts";

    private readonly AnalystTestDb _db = new();

    public AnalystEvalRunnerTests() =>
        _db.Add(AnalystTestDb.Receipt("Grab", new DateOnly(2026, 10, 7), 180.00m, category: "Transport"));

    public void Dispose() => _db.Dispose();

    private async Task<List<JsonElement>> Run(string input, ScriptedGateway gateway)
    {
        var settings = Options.Create(new AnalystOptions { Cache = { Enabled = false } });
        var log = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_db.Path)!, "analyst.db");
        var service = new AnalystService(gateway, TimeProvider.System, settings,
            new AnalystCache(log, TimeProvider.System, settings, NullLogger<AnalystCache>.Instance),
            new LlmCallLog(log, NullLogger<LlmCallLog>.Instance));
        var output = new StringWriter();

        await AnalystEvalRunner.RunAsync(new StringReader(input), output, service, _db.Path, CancellationToken.None);

        return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
    }

    [Fact]
    public async Task Writes_one_json_line_per_case()
    {
        var gateway = new ScriptedGateway(Sql(Total), Answer("You spent ₱180.00."), Cannot("No items."));

        var lines = await Run("""
            {"id":"total","question":"How much in total?"}

            {"id":"items","question":"Which items?"}
            """, gateway);

        Assert.Equal(2, lines.Count);
        var first = lines[0];
        Assert.Equal("total", first.GetProperty("id").GetString());
        Assert.Equal("How much in total?", first.GetProperty("question").GetString());
        Assert.Equal(Total, first.GetProperty("sql").GetString());
        Assert.False(first.GetProperty("refused").GetBoolean());
        Assert.False(first.GetProperty("failed").GetBoolean());
        Assert.StartsWith("You spent ₱180.00.", first.GetProperty("answer").GetString());
        Assert.Equal("Total spent at Jollibee last month.", first.GetProperty("interpretation").GetString());
        var attempt = Assert.Single(first.GetProperty("attempts").EnumerateArray().ToList());
        Assert.Equal(("executed", Total), (attempt.GetProperty("verdict").GetString(), attempt.GetProperty("sql").GetString()));
        Assert.Equal("local", attempt.GetProperty("tier").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Array, first.GetProperty("routing").ValueKind);
        Assert.Equal(JsonValueKind.Null, attempt.GetProperty("reason").ValueKind);
        Assert.Equal(1, first.GetProperty("attempt_count").GetInt32());
        Assert.Equal("local:qwen3-vl:8b-instruct", first.GetProperty("model").GetString());
        Assert.True(first.GetProperty("latency_ms").GetInt32() >= 0);
        Assert.Equal((200, 20), (first.GetProperty("tokens_in").GetInt32(), first.GetProperty("tokens_out").GetInt32()));
        Assert.Equal(0m, first.GetProperty("cost_usd").GetDecimal());
        Assert.Equal(AnalystResources.PromptVersion, first.GetProperty("prompt_version").GetString());
        Assert.Equal(AnalystResources.SchemaVersion, first.GetProperty("schema_version").GetString());

        Assert.Equal("You spent ₱180.00.", first.GetProperty("answer_body").GetString());
        Assert.True(first.GetProperty("judgeable").GetBoolean());
        var data = JsonDocument.Parse(first.GetProperty("data").GetString()!).RootElement;
        Assert.Equal(1, data.GetProperty("row_count").GetInt32());

        Assert.True(lines[1].GetProperty("refused").GetBoolean());
        Assert.Equal(JsonValueKind.Null, lines[1].GetProperty("sql").ValueKind);
        Assert.False(lines[1].GetProperty("judgeable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, lines[1].GetProperty("data").ValueKind);
    }

    [Fact]
    public async Task Bad_line_is_reported_not_fatal()
    {
        var gateway = new ScriptedGateway(Cannot("No items."));

        var lines = await Run("not json\n{\"id\":\"items\",\"question\":\"Which items?\"}\n", gateway);

        Assert.Equal(2, lines.Count);
        Assert.Equal(JsonValueKind.Null, lines[0].GetProperty("id").ValueKind);
        Assert.Equal("bad input line", lines[0].GetProperty("error").GetString());
        Assert.Equal("items", lines[1].GetProperty("id").GetString());
    }

    [Fact]
    public void Is_requested_reads_the_flag()
    {
        Assert.True(AnalystEvalRunner.IsRequested(["--AnalystEval:Enabled=true"]));
        Assert.False(AnalystEvalRunner.IsRequested([]));
    }

    [Theory]
    [InlineData("cloud", "2026-11-18", true)]
    [InlineData("local", "18/11/2026", true)]
    [InlineData("local", "2026-11-18", false)]
    public async Task Bad_settings_exit_2(string model, string today, bool realDb)
    {
        var database = realDb ? _db.Path : Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid() + ".db");

        var code = await AnalystEvalRunner.MainAsync([
            "--AnalystEval:Enabled=true", $"--AnalystEval:Database={database}", $"--AnalystEval:Today={today}",
            $"--AnalystEval:Model={model}",
        ]);

        Assert.Equal(2, code);
    }

    [Fact]
    public void Eval_runner_turns_the_cache_off()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Analyst:Cache:Enabled"] = "true",
        }).Build();

        using var provider = AnalystEvalRunner.Build(config, new DateOnly(2026, 11, 18), ["local"]);

        Assert.False(provider.GetRequiredService<IOptions<AnalystOptions>>().Value.Cache.Enabled);
        Assert.NotNull(provider.GetRequiredService<AnalystService>());
    }

    [Fact]
    public void Model_maps_to_routing()
    {
        Assert.Equal(["local"], AnalystEvalRunner.RoutingFor("local"));
        Assert.Equal(["local"], AnalystEvalRunner.RoutingFor(null));
        Assert.Equal(["local-large"], AnalystEvalRunner.RoutingFor("large"));
        Assert.Equal(["local", "local-large"], AnalystEvalRunner.RoutingFor("routed"));
        Assert.Null(AnalystEvalRunner.RoutingFor("cloud"));
    }

    [Fact]
    public void Routing_replaces_the_configured_list()
    {
        // appsettings' list has two entries; binding Analyst:Routing:0 alone would keep the second.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Analyst:Routing:0"] = "local", ["Analyst:Routing:1"] = "local-large",
        }).Build();

        using var provider = AnalystEvalRunner.Build(config, new DateOnly(2026, 11, 18), ["local-large"]);

        Assert.Equal(["local-large"], provider.GetRequiredService<IOptions<AnalystOptions>>().Value.Routing);
    }

    [Fact]
    public async Task Nothing_found_is_not_judgeable()
    {
        const string none = "SELECT round(sum(total_php),2) AS total FROM v_receipts WHERE merchant = 'X'";
        var gateway = new ScriptedGateway(Sql(none), Sql(none)); // nothing found moves on to the 14B once

        var line = Assert.Single(await Run("""{"id":"x","question":"How much at X?"}""", gateway));

        Assert.False(line.GetProperty("judgeable").GetBoolean());
        Assert.StartsWith(AnswerChecks.NothingFound, line.GetProperty("answer_body").GetString());
    }

    [Fact]
    public async Task Judge_mode_writes_one_verdict_per_line()
    {
        var gateway = new ScriptedGateway("""{"verdict":"pass","reason":"Matches."}""", "junk");
        var output = new StringWriter();

        await AnalystEvalRunner.RunJudgeAsync(new StringReader("""
            {"id":"a","question":"How much?","data":"{\"rows\":[]}","answer":"₱1.00"}
            not json
            {"id":"b","question":"How much?","data":"{}","answer":"₱2.00"}
            """), output, new AnalystJudge(gateway), CancellationToken.None);

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
        Assert.Equal(3, lines.Count);
        Assert.Equal(("a", "pass", "Matches.", "qwen3:14b"), (lines[0].GetProperty("id").GetString(),
            lines[0].GetProperty("verdict").GetString(), lines[0].GetProperty("reason").GetString(),
            lines[0].GetProperty("model").GetString()));
        Assert.Equal("bad input line", lines[1].GetProperty("error").GetString());
        Assert.Equal(("b", "error"), (lines[2].GetProperty("id").GetString(), lines[2].GetProperty("verdict").GetString()));
        Assert.True(lines[0].GetProperty("latency_ms").GetInt32() >= 0);
    }
}
