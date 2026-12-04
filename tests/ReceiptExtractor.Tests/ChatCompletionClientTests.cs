using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>The analyst's OpenAI-compatible chat client: request shape, answer parsing and clear errors.</summary>
public sealed class ChatCompletionClientTests
{
    private const string Hi = """{"choices":[{"message":{"content":"hi"}}],"usage":{"prompt_tokens":12,"completion_tokens":3}}""";

    private sealed class StubHandler : HttpMessageHandler
    {
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public string Answer { get; init; } = Hi;
        public Exception? Throw { get; init; }
        public TimeSpan Delay { get; init; }

        public Uri? Uri { get; private set; }
        public HttpMethod? Method { get; private set; }
        public string? Authorization { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Uri = request.RequestUri;
            Method = request.Method;
            Authorization = request.Headers.Authorization?.ToString();
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            if (Throw is not null) throw Throw;
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            return new HttpResponseMessage(Status) { Content = new StringContent(Answer, Encoding.UTF8, "application/json") };
        }
    }

    private static LlmTierOptions Tier(string? key = null, int timeout = 120) => new()
    {
        BaseUrl = "http://ollama:11434/v1", Model = "qwen3-vl:8b-instruct", ApiKey = key, TimeoutSeconds = timeout,
    };

    private static readonly ChatMessage[] Messages = [new("system", "be brief"), new("user", "total?")];

    private static Task<ChatCompletion> Call(StubHandler handler, LlmTierOptions? tier = null, JsonElement? schema = null,
        CancellationToken ct = default) =>
        new ChatCompletionClient(new StubHttpClientFactory(handler)).CompleteAsync(tier ?? Tier(), Messages, schema, ct);

    [Fact]
    public async Task Sends_openai_chat_request()
    {
        var handler = new StubHandler();
        var schema = JsonDocument.Parse("""{"type":"object"}""").RootElement;

        await Call(handler, schema: schema);

        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("http://ollama:11434/v1/chat/completions", handler.Uri!.ToString());
        var body = JsonDocument.Parse(handler.Body!).RootElement;
        Assert.Equal("qwen3-vl:8b-instruct", body.GetProperty("model").GetString());
        var messages = body.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(["system", "user"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal(["be brief", "total?"], messages.Select(m => m.GetProperty("content").GetString()));
        Assert.Equal(0, body.GetProperty("temperature").GetDouble());
        Assert.False(body.GetProperty("stream").GetBoolean());
        var format = body.GetProperty("response_format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        Assert.Equal("answer", format.GetProperty("json_schema").GetProperty("name").GetString());
        Assert.Equal("object", format.GetProperty("json_schema").GetProperty("schema").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Trailing_slash_in_base_url_is_tolerated()
    {
        var handler = new StubHandler();
        var tier = Tier();
        tier.BaseUrl += "/";

        await Call(handler, tier);

        Assert.Equal("http://ollama:11434/v1/chat/completions", handler.Uri!.ToString());
    }

    [Fact]
    public async Task No_schema_means_no_response_format()
    {
        var handler = new StubHandler();

        await Call(handler);

        Assert.False(JsonDocument.Parse(handler.Body!).RootElement.TryGetProperty("response_format", out _));
    }

    [Fact]
    public async Task Api_key_goes_in_the_bearer_header()
    {
        var withKey = new StubHandler();
        await Call(withKey, Tier(key: "k"));
        Assert.Equal("Bearer k", withKey.Authorization);

        var without = new StubHandler();
        await Call(without);
        Assert.Null(without.Authorization);
    }

    [Fact]
    public async Task Reads_content_and_usage()
    {
        Assert.Equal(new ChatCompletion("hi", 12, 3), await Call(new StubHandler()));
    }

    [Fact]
    public async Task Missing_usage_counts_zero_tokens()
    {
        var result = await Call(new StubHandler { Answer = """{"choices":[{"message":{"content":"hi"}}]}""" });

        Assert.Equal(new ChatCompletion("hi", 0, 0), result);
    }

    [Theory]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"choices":[{"message":{"content":null}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":""}}]}""")]
    [InlineData("not json")]
    public async Task Empty_answer_is_an_llm_exception(string answer)
    {
        await Assert.ThrowsAsync<LlmException>(() => Call(new StubHandler { Answer = answer }));
    }

    [Fact]
    public async Task Connection_refused_says_start_ollama()
    {
        var error = await Assert.ThrowsAsync<LlmUnavailableException>(
            () => Call(new StubHandler { Throw = new HttpRequestException("refused") }));

        Assert.Equal("The local model isn't running. Start Ollama and try again.", error.Message);
    }

    [Fact]
    public async Task Missing_model_says_how_to_pull_it()
    {
        var handler = new StubHandler
        {
            Status = HttpStatusCode.NotFound,
            Answer = """{"error":"model \"qwen3-vl:8b-instruct\" not found, try pulling it first"}""",
        };

        var error = await Assert.ThrowsAsync<LlmUnavailableException>(() => Call(handler));

        Assert.Contains("ollama pull qwen3-vl:8b-instruct", error.Message);
    }

    [Fact]
    public async Task Server_error_is_unavailable()
    {
        var error = await Assert.ThrowsAsync<LlmUnavailableException>(
            () => Call(new StubHandler { Status = HttpStatusCode.InternalServerError, Answer = "boom" }));

        Assert.Contains("500", error.Message);
    }

    [Fact]
    public async Task Slow_model_times_out()
    {
        var watch = Stopwatch.StartNew();

        var error = await Assert.ThrowsAsync<LlmUnavailableException>(
            () => Call(new StubHandler { Delay = TimeSpan.FromSeconds(10) }, Tier(timeout: 1)));

        Assert.Contains("took too long", error.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
    }

    // Headers arrive, then the body never finishes.
    private sealed class HangingBodyHandler : HttpMessageHandler
    {
        private sealed class HangingStream : MemoryStream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream()) });
    }

    [Fact]
    public async Task Hanging_body_times_out()
    {
        var watch = Stopwatch.StartNew();

        var error = await Assert.ThrowsAsync<LlmUnavailableException>(() =>
            new ChatCompletionClient(new StubHttpClientFactory(new HangingBodyHandler()))
                .CompleteAsync(Tier(timeout: 1), Messages, null, CancellationToken.None));

        Assert.Contains("took too long", error.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task Caller_cancellation_is_not_a_timeout()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Call(new StubHandler { Delay = TimeSpan.FromSeconds(10) }, ct: cts.Token));

        Assert.IsNotType<LlmUnavailableException>(error);
    }

    [Fact]
    public async Task Body_sends_reasoning_effort_only_when_set()
    {
        var with = new StubHandler();
        var tier = Tier();
        tier.ReasoningEffort = "none";
        await Call(with, tier);
        Assert.Equal("none", JsonDocument.Parse(with.Body!).RootElement.GetProperty("reasoning_effort").GetString());

        var without = new StubHandler();
        await Call(without);
        Assert.False(JsonDocument.Parse(without.Body!).RootElement.TryGetProperty("reasoning_effort", out _));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"hi\"")]
    public async Task Non_object_body_is_an_LlmException(string answer)
    {
        var error = await Assert.ThrowsAsync<LlmException>(() => Call(new StubHandler { Answer = answer }));

        Assert.Equal("The model server's answer wasn't JSON.", error.Message);
    }

    [Fact]
    public async Task Unreachable_wording_depends_on_provider()
    {
        var local = await Assert.ThrowsAsync<LlmUnavailableException>(
            () => Call(new StubHandler { Throw = new HttpRequestException("refused") }));
        Assert.Equal(ChatCompletionClient.NotRunning, local.Message);

        var tier = Tier();
        tier.Provider = "openai";
        var cloud = await Assert.ThrowsAsync<LlmUnavailableException>(
            () => Call(new StubHandler { Throw = new HttpRequestException("refused") }, tier));
        Assert.Equal("The openai model server couldn't be reached.", cloud.Message);
    }
}
