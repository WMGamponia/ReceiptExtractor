using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.Analyst;
using ReceiptExtractor.Api.Endpoints;
using static ReceiptExtractor.Tests.ScriptedGateway;

namespace ReceiptExtractor.Tests;

/// <summary>The analyst endpoints in memory, with a scripted model and a real receipts.db file.</summary>
public sealed class AnalystEndpointsTests : IAsyncLifetime
{
    private const string TotalSql = "SELECT round(sum(total_php),2) AS total_php FROM v_receipts";
    private const string TotalAnswer = "You spent ₱580.50 in total.";

    private readonly AnalystTestDb _db = new();
    private readonly SwitchGateway _gateway = new();
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    private string AnalystDb => Path.Combine(Path.GetDirectoryName(_db.Path)!, "analyst.db");

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>Replies from the current script; when <see cref="Block"/> is set, the next call waits for cancellation.</summary>
    private sealed class SwitchGateway : ILlmGateway
    {
        public ScriptedGateway Script { get; set; } = new();
        public bool Block { get; set; }

        public async Task<LlmResult> CompleteAsync(LlmRequest request, CancellationToken ct)
        {
            if (Block)
            {
                Block = false;
                await Task.Delay(Timeout.Infinite, ct);
            }
            return await Script.CompleteAsync(request, ct);
        }
    }

    public async Task InitializeAsync()
    {
        _db.Add(
            AnalystTestDb.Receipt("Jollibee", new DateOnly(2026, 10, 5), 250.00m),
            AnalystTestDb.Receipt("JOLLIBEE FOODS CORP", new DateOnly(2026, 10, 20), 150.50m),
            AnalystTestDb.Receipt("Grab", new DateOnly(2026, 10, 7), 180.00m, category: "Transport"));

        var time = new FixedTime(new DateTimeOffset(2026, 11, 18, 4, 0, 0, TimeSpan.Zero));
        var settings = Options.Create(new AnalystOptions { Routing = ["local"] });
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton<ILlmGateway>(_gateway);
        builder.Services.AddSingleton(new LlmCallLog(AnalystDb, NullLogger<LlmCallLog>.Instance));
        builder.Services.AddSingleton<ILlmCallLog>(sp => sp.GetRequiredService<LlmCallLog>());
        builder.Services.AddSingleton<IAnalystCache>(new AnalystCache(AnalystDb, time, settings, NullLogger<AnalystCache>.Instance));
        builder.Services.AddSingleton<AnalystService>();
        builder.Services.AddSingleton(new ReceiptsDatabase(_db.Path));
        _app = builder.Build();
        _app.MapAnalystEndpoints();
        await _app.StartAsync();
        _http = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _db.Dispose();
    }

    private Task<HttpResponseMessage> Ask(string question, CancellationToken ct = default) =>
        _http.PostAsJsonAsync("/api/analyst/ask", new { question }, ct);

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task Answers_with_sql_rows_and_badge_fields()
    {
        _gateway.Script = new ScriptedGateway(Sql(TotalSql, "Total spent."), Answer(TotalAnswer));

        var response = await Ask("How much have I spent?");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.Equal(TotalAnswer, body.GetProperty("answer").GetString());
        Assert.Equal(TotalSql, body.GetProperty("sql").GetString());
        Assert.Equal("Total spent.", body.GetProperty("interpretation").GetString());
        Assert.Equal(["total_php"], body.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal("₱580.50", body.GetProperty("rows")[0][0].GetString());
        Assert.Equal("local:qwen3-vl:8b-instruct", body.GetProperty("model").GetString());
        Assert.False(body.GetProperty("refused").GetBoolean());
        Assert.False(body.GetProperty("failed").GetBoolean());
        Assert.True(body.TryGetProperty("latencyMs", out _));
        Assert.False(body.TryGetProperty("latency_ms", out _));
    }

    [Fact]
    public async Task Ask_returns_the_receipts()
    {
        _gateway.Script = new ScriptedGateway(Sql(TotalSql, "Total spent."), Answer(TotalAnswer));

        var body = await Json(await Ask("How much have I spent?"));

        var receipts = body.GetProperty("receipts");
        Assert.Equal(3, receipts.GetProperty("count").GetInt32());
        Assert.Equal("total_php", receipts.GetProperty("measure").GetString());
        Assert.Equal("₱580.50", receipts.GetProperty("sum").GetString());
        Assert.Equal("newest", receipts.GetProperty("order").GetString());
        var first = receipts.GetProperty("items")[0];
        Assert.Equal("2026-10-20", first.GetProperty("date").GetString());
        Assert.Equal("₱150.50", first.GetProperty("value").GetString());
        Assert.False(string.IsNullOrEmpty(first.GetProperty("id").GetString()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task Empty_question_is_a_validation_problem(string? question)
    {
        var response = await Ask(question!);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await Json(response)).GetProperty("errors").TryGetProperty("question", out _));
        Assert.Empty(_gateway.Script.Requests);
    }

    [Fact]
    public async Task Too_long_question_is_a_validation_problem()
    {
        var response = await Ask(new string('a', AnalystService.MaxQuestionLength + 1));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await Json(response)).GetProperty("errors").TryGetProperty("question", out _));
        Assert.Empty(_gateway.Script.Requests);
    }

    [Fact]
    public async Task Model_not_running_is_an_answer_not_an_error()
    {
        _gateway.Script = new ScriptedGateway(
            new LlmUnavailableException("The local model isn't running. Start Ollama and try again."));

        var response = await Ask("How much have I spent?");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.True(body.GetProperty("failed").GetBoolean());
        Assert.Contains("isn't running", body.GetProperty("answer").GetString());
    }

    [Fact]
    public async Task Refusal_is_marked_refused()
    {
        _gateway.Script = new ScriptedGateway(Cannot("I can only answer questions about your receipts."));

        var body = await Json(await Ask("Write me a poem"));

        Assert.True(body.GetProperty("refused").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("sql").ValueKind);
    }

    [Fact]
    public async Task Cancelled_request_leaves_the_app_working()
    {
        _gateway.Block = true;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Ask("How much have I spent?", cancel.Token));

        _gateway.Script = new ScriptedGateway(Sql(TotalSql, "Total spent."), Answer(TotalAnswer));
        var response = await Ask("How much have I spent?");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(TotalAnswer, (await Json(response)).GetProperty("answer").GetString());
    }
    [Fact]
    public async Task Usage_with_no_log_file_is_zeros()
    {
        Assert.False(File.Exists(AnalystDb));

        var response = await _http.GetAsync("/api/analyst/usage");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.Equal(0, body.GetProperty("calls").GetInt32());
        Assert.Equal(30, body.GetProperty("days").GetInt32());
        Assert.Equal(30, body.GetProperty("perDay").GetArrayLength());
    }
    [Fact]
    public async Task Usage_counts_logged_calls_by_Manila_day()
    {
        var log = _app.Services.GetRequiredService<LlmCallLog>();
        var at = new DateTimeOffset(2026, 11, 18, 4, 0, 0, TimeSpan.Zero);
        foreach (var task in new[] { LlmTask.Sql, LlmTask.Answer })
            log.Record(new LlmCall(at, task, "local", "local", "m", 10, 5, 0m, 100, false, null, true, null));

        var body = await Json(await _http.GetAsync("/api/analyst/usage?days=7"));

        Assert.Equal(2, body.GetProperty("calls").GetInt32());
        Assert.Equal("2026-11-18", body.GetProperty("perDay")[6].GetProperty("date").GetString());
        Assert.Equal(2, body.GetProperty("perDay")[6].GetProperty("calls").GetInt32());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(366)]
    public async Task Usage_days_out_of_range_is_a_validation_problem(int days)
    {
        var response = await _http.GetAsync($"/api/analyst/usage?days={days}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await Json(response)).GetProperty("errors").TryGetProperty("days", out _));
    }
}
