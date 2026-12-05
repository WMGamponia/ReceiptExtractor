using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReceiptExtractor.Api.Analyst;

/// <summary>
/// Calls a tier's chat endpoint. Cloud tiers get the OpenAI-compatible /chat/completions. Ollama tiers
/// (<see cref="LlmTierOptions.IsOllama"/>) get Ollama's own /api/chat, because /v1 ignores the context size: a model
/// loaded at a different size from the photo reader's is reloaded on every switch (about 10 s each way). The "analyst" named HttpClient
/// is taken from the factory per call (the gateway is a singleton); the URL, key and timeout come from the tier. Temperature 0 so the same question gives the same SQL.
/// </summary>
public sealed class ChatCompletionClient(IHttpClientFactory factory)
{
    public const string NotRunning = "The local model isn't running. Start Ollama and try again.";

    public async Task<ChatCompletion> CompleteAsync(LlmTierOptions tier, IReadOnlyList<ChatMessage> messages,
        JsonElement? schema, CancellationToken ct)
    {
        var ollama = tier.IsOllama;
        using var request = new HttpRequestMessage(HttpMethod.Post, ollama ? OllamaChatUrl(tier) : tier.BaseUrl.TrimEnd('/') + "/chat/completions")
        {
            Content = new StringContent(ollama ? OllamaBody(tier, messages, schema) : Body(tier, messages, schema),
                Encoding.UTF8, "application/json"),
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
            return ollama ? ParseOllama(text) : Parse(text);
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

    /// <summary>Ollama's native chat URL: the tier's BaseUrl (which ends in /v1, like a cloud tier's) without the /v1.</summary>
    public static string OllamaChatUrl(LlmTierOptions tier)
    {
        var root = tier.BaseUrl.TrimEnd('/');
        if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) root = root[..^3];
        return root + "/api/chat";
    }

    /// <summary>
    /// The same request in Ollama's own shape: num_ctx and keep_alive (when the tier sets them) match the photo
    /// reader's, so the model it already has loaded is used as it is.
    /// </summary>
    private static string OllamaBody(LlmTierOptions tier, IReadOnlyList<ChatMessage> messages, JsonElement? schema)
    {
        var options = new JsonObject { ["temperature"] = 0 };
        if (tier.ContextLength is { } context) options["num_ctx"] = context;
        var body = new JsonObject
        {
            ["model"] = tier.Model,
            ["messages"] = new JsonArray(messages
                .Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray()),
            ["stream"] = false,
            ["options"] = options,
        };
        // reasoning_effort "none" is think: false; low/medium/high are passed as they are.
        if (!string.IsNullOrEmpty(tier.ReasoningEffort))
            body["think"] = tier.ReasoningEffort == "none" ? false : tier.ReasoningEffort;
        if (!string.IsNullOrEmpty(tier.KeepAlive)) body["keep_alive"] = tier.KeepAlive;
        if (schema is { } s) body["format"] = JsonNode.Parse(s.GetRawText());
        return body.ToJsonString();
    }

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

    private static ChatCompletion ParseOllama(string text)
    {
        try
        {
            var root = JsonDocument.Parse(text).RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            string? content = null;
            if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                content = c.GetString();
            if (string.IsNullOrEmpty(content)) throw new LlmException("The model gave an empty answer.");

            int Tokens(string name) => root.TryGetProperty(name, out var n) && n.TryGetInt32(out var v) ? v : 0;
            return new ChatCompletion(content, Tokens("prompt_eval_count"), Tokens("eval_count"));
        }
        catch (JsonException)
        {
            throw new LlmException("The model server's answer wasn't JSON.");
        }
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
