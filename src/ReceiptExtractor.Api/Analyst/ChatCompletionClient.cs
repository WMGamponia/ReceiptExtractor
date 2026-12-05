using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReceiptExtractor.Api.Analyst;

/// <summary>
/// Calls an OpenAI-compatible /chat/completions endpoint (Ollama serves one at /v1). The "analyst" named HttpClient
/// is taken from the factory per call (the gateway is a singleton); the URL, key and timeout come from the tier. Temperature 0 so the same question gives the same SQL.
/// </summary>
public sealed class ChatCompletionClient(IHttpClientFactory factory)
{
    public const string NotRunning = "The local model isn't running. Start Ollama and try again.";

    public async Task<ChatCompletion> CompleteAsync(LlmTierOptions tier, IReadOnlyList<ChatMessage> messages,
        JsonElement? schema, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, tier.BaseUrl.TrimEnd('/') + "/chat/completions")
        {
            Content = new StringContent(Body(tier, messages, schema), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(tier.ApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tier.ApiKey);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(tier.TimeoutSeconds));
        try
        {
            using var response = await factory.CreateClient("analyst").SendAsync(request, timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode) throw Failed(tier, response.StatusCode, text);
            return Parse(text);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LlmUnavailableException($"The model took too long to answer (over {tier.TimeoutSeconds} s).");
        }
        catch (HttpRequestException)
        {
            throw new LlmUnavailableException(Unreachable(tier));
        }
    }

    /// <summary>What to tell the user when the tier's server can't be reached.</summary>
    public static string Unreachable(LlmTierOptions tier) =>
        tier.Provider == "local" ? NotRunning : $"The {tier.Provider} model server couldn't be reached.";

    private static string Body(LlmTierOptions tier, IReadOnlyList<ChatMessage> messages, JsonElement? schema)
    {
        var body = new JsonObject
        {
            ["model"] = tier.Model,
            ["messages"] = new JsonArray(messages
                .Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray()),
            ["temperature"] = 0,
            ["stream"] = false,
        };
        if (!string.IsNullOrEmpty(tier.ReasoningEffort)) body["reasoning_effort"] = tier.ReasoningEffort;
        if (schema is { } s)
            body["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "answer", ["schema"] = JsonNode.Parse(s.GetRawText()) },
            };
        return body.ToJsonString();
    }

    private static LlmUnavailableException Failed(LlmTierOptions tier, HttpStatusCode status, string text)
    {
        if (status == HttpStatusCode.NotFound && text.Contains("not found", StringComparison.OrdinalIgnoreCase)
            && text.Contains("model", StringComparison.OrdinalIgnoreCase))
            return new($"The model {tier.Model} isn't installed. Run: ollama pull {tier.Model}");
        return new($"The model server answered {(int)status} {status}.");
    }

    private static ChatCompletion Parse(string text)
    {
        try
        {
            var root = JsonDocument.Parse(text).RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            string? content = null;
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array
                && choices.GetArrayLength() > 0
                && choices[0].TryGetProperty("message", out var message)
                && message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                content = c.GetString();
            if (string.IsNullOrEmpty(content)) throw new LlmException("The model gave an empty answer.");

            int Tokens(string name) =>
                root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object
                && usage.TryGetProperty(name, out var n) && n.TryGetInt32(out var v) ? v : 0;
            return new ChatCompletion(content, Tokens("prompt_tokens"), Tokens("completion_tokens"));
        }
        catch (JsonException)
        {
            throw new LlmException("The model server's answer wasn't JSON.");
        }
    }
}
