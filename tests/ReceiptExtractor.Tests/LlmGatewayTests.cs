using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>Every model call goes through the gateway, which logs it to analyst.db without any prompt or answer text.</summary>
public sealed class LlmGatewayTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("analyst-gateway-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class StubHandler(string content = "SELECT 1", int tokensIn = 100, int tokensOut = 20) : HttpMessageHandler
    {
        public Exception? Throw { get; init; }
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (Throw is not null) throw Throw;
            var body = JsonSerializer.Serialize(new
            {
                message = new { role = "assistant", content }, // Ollama's own /api/chat answer (local tiers)
                prompt_eval_count = tokensIn,
                eval_count = tokensOut,
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private string LogPath => Path.Combine(_dir, "analyst.db");

    private (LlmGateway Gateway, LlmCallLog Log) Create(HttpMessageHandler handler, string model = "qwen3-vl:8b-instruct",
        Action<AnalystOptions>? configure = null, string? logPath = null)
    {
        var options = new AnalystOptions { Local = { BaseUrl = "http://ollama:11434/v1", Model = model } };
        configure?.Invoke(options);
        var log = new LlmCallLog(logPath ?? LogPath, NullLogger<LlmCallLog>.Instance);
        var gateway = new LlmGateway(new ChatCompletionClient(new StubHttpClientFactory(handler)), log, Options.Create(options),
            TimeProvider.System);
        return (gateway, log);
    }

    private static LlmRequest Ask(string text = "total?", string tier = "local") =>
        new(LlmTask.Sql, [new ChatMessage("user", text)], Tier: tier);

    [Fact]
    public async Task Gateway_with_NoLlmCallLog_creates_no_file()
    {
        var options = new AnalystOptions { Local = { BaseUrl = "http://ollama:11434/v1", Model = "m" } };
        var gateway = new LlmGateway(new ChatCompletionClient(new StubHttpClientFactory(new StubHandler())),
            new NoLlmCallLog(), Options.Create(options), TimeProvider.System);

        var result = await gateway.CompleteAsync(Ask(), CancellationToken.None);

        Assert.Equal("SELECT 1", result.Content);
        Assert.Empty(Directory.GetFileSystemEntries(_dir));
    }

    [Fact]
    public async Task Successful_call_returns_content_and_logs_it()
    {
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        var (gateway, log) = Create(new StubHandler());

        var result = await gateway.CompleteAsync(Ask(), CancellationToken.None);

        Assert.Equal(("SELECT 1", "local", "local", "qwen3-vl:8b-instruct"),
            (result.Content, result.Tier, result.Provider, result.Model));
        var call = Assert.Single(log.Since(before));
        Assert.Equal((LlmTask.Sql, "local", "qwen3-vl:8b-instruct", 100, 20, 0m, true, false, null),
            (call.Task, call.Tier, call.Model, call.TokensIn, call.TokensOut, call.CostUsd, call.Success, call.CacheHit,
                call.Error));
        Assert.True(call.At >= before);
    }

    [Fact]
    public async Task Cost_uses_the_price_table()
    {
        var (gateway, log) = Create(new StubHandler(tokensIn: 1_000_000, tokensOut: 500_000), model: "m",
            configure: o => o.Prices["m"] = new ModelPrice { InputPerMillion = 1.0m, OutputPerMillion = 2.0m });

        var result = await gateway.CompleteAsync(Ask(), CancellationToken.None);

        Assert.Equal(2.0m, result.CostUsd);
        Assert.Equal(2.0m, Assert.Single(log.Since(DateTimeOffset.MinValue)).CostUsd);
    }

    [Fact]
    public async Task Failed_call_is_logged()
    {
        var (gateway, log) = Create(new StubHandler { Throw = new HttpRequestException("refused") });

        await Assert.ThrowsAsync<LlmUnavailableException>(() => gateway.CompleteAsync(Ask(), CancellationToken.None));

        var call = Assert.Single(log.Since(DateTimeOffset.MinValue));
        Assert.False(call.Success);
        Assert.Equal(ChatCompletionClient.NotRunning, call.Error);
        Assert.Equal((0, 0), (call.TokensIn, call.TokensOut));
    }

    [Fact]
    public async Task Log_never_contains_message_text()
    {
        var (gateway, log) = Create(new StubHandler(content: "SECRET-ANSWER"));

        await gateway.CompleteAsync(Ask("SECRET-RECEIPT-TEXT"), CancellationToken.None);

        Assert.Single(log.Since(DateTimeOffset.MinValue));
        var bytes = new List<byte>();
        foreach (var file in Directory.GetFiles(_dir, "analyst.db*")) bytes.AddRange(File.ReadAllBytes(file));
        var text = Encoding.UTF8.GetString(bytes.ToArray());
        Assert.DoesNotContain("SECRET-RECEIPT-TEXT", text);
        Assert.DoesNotContain("SECRET-ANSWER", text);
    }

    [Fact]
    public async Task Log_failure_does_not_fail_the_call()
    {
        var blocker = Path.Combine(_dir, "not-a-folder");
        File.WriteAllText(blocker, "x");
        var (gateway, _) = Create(new StubHandler(), logPath: Path.Combine(blocker, "analyst.db"));

        var result = await gateway.CompleteAsync(Ask(), CancellationToken.None);

        Assert.Equal("SELECT 1", result.Content);
    }

    [Fact]
    public async Task Locked_log_does_not_stall_the_call()
    {
        var (gateway, log) = Create(new StubHandler());
        await gateway.CompleteAsync(Ask(), CancellationToken.None); // creates the file and table
        using var holder = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={LogPath};Pooling=False");
        holder.Open();
        using (var begin = holder.CreateCommand())
        {
            begin.CommandText = "BEGIN EXCLUSIVE";
            begin.ExecuteNonQuery();
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = await gateway.CompleteAsync(Ask(), CancellationToken.None);

        Assert.Equal("SELECT 1", result.Content);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"message":{"role":"assistant","content":"ok"}}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public async Task Large_tier_uses_its_own_model_and_logs_the_reason()
    {
        var handler = new RecordingHandler();
        var (gateway, log) = Create(handler, configure: o => o.LocalLarge.BaseUrl = "http://ollama:11434/v1");

        var result = await gateway.CompleteAsync(
            Ask(tier: "local-large") with { RoutingReason = "escalated: 3 failed attempts" }, CancellationToken.None);

        var body = JsonDocument.Parse(handler.Body!).RootElement;
        Assert.Equal("qwen3:14b", body.GetProperty("model").GetString());
        Assert.False(body.GetProperty("think").GetBoolean()); // reasoning_effort "none", in Ollama's own shape
        Assert.Equal(("local-large", "qwen3:14b"), (result.Tier, result.Model));
        var call = Assert.Single(log.Since(DateTimeOffset.MinValue));
        Assert.Equal(("local-large", "escalated: 3 failed attempts"), (call.Tier, call.RoutingReason));
    }

    [Fact]
    public async Task Unknown_tier_is_rejected()
    {
        var handler = new StubHandler();
        var (gateway, _) = Create(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => gateway.CompleteAsync(Ask(tier: "cloud"), CancellationToken.None));

        Assert.Equal(0, handler.Calls);
    }

    private sealed class WaitForCancelHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact]
    public async Task Cancelled_call_is_not_logged()
    {
        var (gateway, log) = Create(new WaitForCancelHandler());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gateway.CompleteAsync(Ask(), cts.Token));

        Assert.Empty(log.Since(DateTimeOffset.MinValue));
    }

    [Fact]
    public void Since_survives_a_broken_log()
    {
        File.WriteAllText(LogPath, "this is not a sqlite database, just some text that is long enough to matter");
        var log = new LlmCallLog(LogPath, NullLogger<LlmCallLog>.Instance);

        Assert.Empty(log.Since(DateTimeOffset.MinValue));
    }

    [OllamaFact]
    public async Task Local_8b_answers_with_json()
    {
        var options = new AnalystOptions
        {
            Local = { BaseUrl = "http://localhost:11434/v1", Model = "qwen3-vl:8b-instruct", TimeoutSeconds = 300 },
        };
        var log = new LlmCallLog(LogPath, NullLogger<LlmCallLog>.Instance);
        var gateway = new LlmGateway(new ChatCompletionClient(new StubHttpClientFactory(new HttpClient { Timeout = Timeout.InfiniteTimeSpan })), log,
            Options.Create(options), TimeProvider.System);
        var schema = JsonDocument.Parse(
            """{"type":"object","properties":{"sql":{"type":"string"}},"required":["sql"]}""").RootElement;

        var result = await gateway.CompleteAsync(
            new LlmRequest(LlmTask.Sql, [new ChatMessage("user", "Write SQL that counts the rows of table t.")], schema),
            CancellationToken.None);

        var sql = JsonDocument.Parse(result.Content).RootElement.GetProperty("sql").GetString();
        Assert.False(string.IsNullOrWhiteSpace(sql));
        Assert.True(result.TokensIn > 0 && result.TokensOut > 0);
        Console.WriteLine($"latency {result.LatencyMs} ms, tokens {result.TokensIn}/{result.TokensOut}");
    }
}
