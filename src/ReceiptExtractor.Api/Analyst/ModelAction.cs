using System.Text.Json;

namespace ReceiptExtractor.Api.Analyst;

/// <summary>One step the SQL model asks for. Code checks every field before acting on it.</summary>
public abstract record ModelAction;

public sealed record RunSql(string Query, string Interpretation) : ModelAction;

public sealed record FindMerchant(string Name) : ModelAction;

public sealed record CannotAnswer(string Reason) : ModelAction;

public static class ModelActions
{
    public const int MaxInterpretation = 300;
    public const int MaxReason = 300;
    public const int MaxName = 100;

    private const string NotAnAction = "Reply with one JSON object with an action.";

    /// <summary>
    /// One flat object instead of anyOf: small local models (and Ollama's grammar) follow it more reliably. Which
    /// fields each action needs is checked in <see cref="TryParse"/>.
    /// </summary>
    public static readonly JsonElement Schema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "action": { "type": "string", "enum": ["run_sql", "find_merchant", "cannot_answer"] },
            "query": { "type": "string" },
            "interpretation": { "type": "string" },
            "name": { "type": "string" },
            "reason": { "type": "string" }
          },
          "required": ["action"]
        }
        """).RootElement.Clone();

    public static readonly JsonElement JudgeSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "verdict": { "type": "string", "enum": ["pass", "fail"] },
            "reason": { "type": "string", "maxLength": 300 }
          },
          "required": ["verdict", "reason"]
        }
        """).RootElement.Clone();

    public static readonly JsonElement AnswerSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": { "answer": { "type": "string" } },
          "required": ["answer"]
        }
        """).RootElement.Clone();

    /// <summary>
    /// Reads the model's reply as an action. Text around the JSON (a ```json fence, "Here you go:") is ignored. On
    /// failure, <paramref name="error"/> is a short sentence to send back to the model.
    /// </summary>
    public static bool TryParse(string content, out ModelAction? action, out string? error)
    {
        action = null;
        if (!TryReadObject(content, out var json))
        {
            error = NotAnAction;
            return false;
        }

        error = Text(json, "action") switch
        {
            null => NotAnAction,
            "run_sql" => Check(json, "query", SqlGuard.MaxQueryLength, "run_sql", out var query)
                ?? Check(json, "interpretation", MaxInterpretation, "run_sql", out var interpretation)
                ?? Set(out action, new RunSql(query!, interpretation!)),
            "find_merchant" => Check(json, "name", MaxName, "find_merchant", out var name)
                ?? Set(out action, new FindMerchant(name!)),
            "cannot_answer" => Check(json, "reason", MaxReason, "cannot_answer", out var reason)
                ?? Set(out action, new CannotAnswer(reason!)),
            _ => "action must be run_sql, find_merchant or cannot_answer.",
        };
        return error is null;
    }

    /// <summary>Reads {"answer": "..."}; false when it's missing or blank.</summary>
    public static bool TryParseAnswer(string content, out string? answer)
    {
        answer = TryReadObject(content, out var json) ? Text(json, "answer")?.Trim() : null;
        if (string.IsNullOrEmpty(answer)) answer = null;
        return answer is not null;
    }

    /// <summary>
    /// Reads the judge's {"verdict": "pass"|"fail", "reason": "..."}; false for any other verdict, or a reason that's
    /// missing, blank or longer than 300 characters.
    /// </summary>
    public static bool TryParseJudge(string content, out string? verdict, out string? reason)
    {
        verdict = reason = null;
        if (!TryReadObject(content, out var json)) return false;
        var v = Text(json, "verdict")?.Trim().ToLowerInvariant();
        var r = Text(json, "reason")?.Trim();
        if (v is not ("pass" or "fail") || string.IsNullOrEmpty(r) || r.Length > JudgeReasonMax) return false;
        (verdict, reason) = (v, r);
        return true;
    }

    private const int JudgeReasonMax = 300;

    private static string? Check(JsonElement json, string field, int max, string action, out string? value)
    {
        value = Text(json, field)?.Trim();
        if (string.IsNullOrEmpty(value)) return $"{action} needs a {field}.";
        if (value.Length > max) return $"{action}'s {field} is too long (at most {max} characters).";
        return null;
    }

    private static string? Set(out ModelAction? action, ModelAction value)
    {
        action = value;
        return null;
    }

    private static string? Text(JsonElement json, string field) =>
        json.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryReadObject(string content, out JsonElement json)
    {
        json = default;
        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');
        if (start < 0 || end < start) return false;
        try
        {
            using var document = JsonDocument.Parse(content.AsMemory(start, end - start + 1));
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            json = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
