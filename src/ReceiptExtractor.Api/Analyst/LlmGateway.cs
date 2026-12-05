using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ReceiptExtractor.Api.Analyst;

/// <summary>One model call. <paramref name="RoutingReason"/> says why this tier is being tried (logged, no text).</summary>
public sealed record LlmRequest(LlmTask Task, IReadOnlyList<ChatMessage> Messages, JsonElement? Schema = null,
    string Tier = "local", string? RoutingReason = null);

public sealed record LlmResult(string Content, string Tier, string Provider, string Model, int TokensIn, int TokensOut,
    decimal CostUsd, int LatencyMs);

/// <summary>
/// Every analyst model call goes through here: picks the tier's endpoint, prices the call and logs it (success or
/// failure) to the call log with its routing reason. Which tier to call is AnalystService's decision.
/// </summary>
public sealed class LlmGateway(ChatCompletionClient client, ILlmCallLog log, IOptions<AnalystOptions> options,
    TimeProvider time) : ILlmGateway
{
    public async Task<LlmResult> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        var settings = options.Value;
        var tier = settings.Tier(request.Tier);
        var provider = tier.Provider;

        var started = time.GetTimestamp();
        var at = time.GetUtcNow();
        try
        {
            var completion = await client.CompleteAsync(tier, request.Messages, request.Schema, ct);
            var latency = Elapsed(started);
            var cost = Cost(settings, tier.Model, completion.TokensIn, completion.TokensOut);
            log.Record(new LlmCall(at, request.Task, request.Tier, provider, tier.Model, completion.TokensIn,
                completion.TokensOut, cost, latency, CacheHit: false, RoutingReason: request.RoutingReason, Success: true, Error: null));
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
                CacheHit: false, RoutingReason: request.RoutingReason, Success: false, Error: error));
            throw;
        }
    }

    private int Elapsed(long started) => (int)time.GetElapsedTime(started).TotalMilliseconds;

    private static decimal Cost(AnalystOptions settings, string model, int tokensIn, int tokensOut) =>
        settings.Prices.TryGetValue(model, out var price)
            ? (tokensIn * price.InputPerMillion + tokensOut * price.OutputPerMillion) / 1_000_000m
            : 0m;
}
