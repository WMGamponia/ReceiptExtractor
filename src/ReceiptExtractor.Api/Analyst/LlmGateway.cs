using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ReceiptExtractor.Api.Analyst;

public sealed record LlmRequest(LlmTask Task, IReadOnlyList<ChatMessage> Messages, JsonElement? Schema = null,
    string Tier = "local");

public sealed record LlmResult(string Content, string Tier, string Provider, string Model, int TokensIn, int TokensOut,
    decimal CostUsd, int LatencyMs);

/// <summary>
/// Every analyst model call goes through here: picks the tier's endpoint, prices the call and logs it (success or
/// failure) to the call log. M3 has only the "local" tier; M5 adds local-large, cloud and fallback.
/// </summary>
public sealed class LlmGateway(ChatCompletionClient client, LlmCallLog log, IOptions<AnalystOptions> options,
    TimeProvider time) : ILlmGateway
{
    public async Task<LlmResult> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        var settings = options.Value;
        var tier = request.Tier == "local"
            ? settings.Local
            : throw new ArgumentException($"Unknown model tier '{request.Tier}'.", nameof(request));
        const string provider = "local";

        var started = time.GetTimestamp();
        var at = time.GetUtcNow();
        try
        {
            var completion = await client.CompleteAsync(tier, request.Messages, request.Schema, ct);
            var latency = Elapsed(started);
            var cost = Cost(settings, tier.Model, completion.TokensIn, completion.TokensOut);
            log.Record(new LlmCall(at, request.Task, request.Tier, provider, tier.Model, completion.TokensIn,
                completion.TokensOut, cost, latency, CacheHit: false, RoutingReason: null, Success: true, Error: null));
            return new LlmResult(completion.Content, request.Tier, provider, tier.Model, completion.TokensIn,
                completion.TokensOut, cost, latency);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the user stopped asking: not a failed call
        }
        catch (Exception e)
        {
            // Only our own messages (fixed text plus model name or status code) go in the log, never other text.
            var error = e switch
            {
                LlmUnavailableException or LlmException => e.Message,
                _ => e.GetType().Name,
            };
            log.Record(new LlmCall(at, request.Task, request.Tier, provider, tier.Model, 0, 0, 0m, Elapsed(started),
                CacheHit: false, RoutingReason: null, Success: false, Error: error));
            throw;
        }
    }

    private int Elapsed(long started) => (int)time.GetElapsedTime(started).TotalMilliseconds;

    private static decimal Cost(AnalystOptions settings, string model, int tokensIn, int tokensOut) =>
        settings.Prices.TryGetValue(model, out var price)
            ? (tokensIn * price.InputPerMillion + tokensOut * price.OutputPerMillion) / 1_000_000m
            : 0m;
}
