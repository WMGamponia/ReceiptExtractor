using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>A model that replies from a script (text or an exception per call) and records every request.</summary>
public sealed class ScriptedGateway : ILlmGateway
{
    private readonly Queue<object> _replies;

    public ScriptedGateway(params object[] replies) => _replies = new Queue<object>(replies);

    public List<LlmRequest> Requests { get; } = [];

    public Task<LlmResult> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        // Copy the messages: the caller keeps appending to its list.
        Requests.Add(request with { Messages = request.Messages.ToList() });
        if (_replies.Count == 0)
            throw new InvalidOperationException($"The script has no reply left for request {Requests.Count}.");
        return _replies.Dequeue() switch
        {
            Exception e => Task.FromException<LlmResult>(e),
            string content => Task.FromResult(new LlmResult(content, "local", "local", "qwen3-vl:8b-instruct",
                TokensIn: 100, TokensOut: 10, CostUsd: 0m, LatencyMs: 5)),
            var other => throw new InvalidOperationException($"Unsupported reply {other}."),
        };
    }

    public static string Sql(string query, string interpretation = "Total spent at Jollibee last month.") =>
        System.Text.Json.JsonSerializer.Serialize(new { action = "run_sql", query, interpretation });

    public static string Find(string name) =>
        System.Text.Json.JsonSerializer.Serialize(new { action = "find_merchant", name });

    public static string Cannot(string reason) =>
        System.Text.Json.JsonSerializer.Serialize(new { action = "cannot_answer", reason });

    public static string Answer(string answer) => System.Text.Json.JsonSerializer.Serialize(new { answer });
}
