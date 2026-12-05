namespace ReceiptExtractor.Api.Analyst;

/// <summary>"Analyst" section of appsettings.json.</summary>
public sealed class AnalystOptions
{
    /// <summary>Most rows a query returns (SqlGuard forces this LIMIT).</summary>
    public int MaxRows { get; set; } = 500;

    /// <summary>A query running longer than this is stopped.</summary>
    public int QueryTimeoutSeconds { get; set; } = 5;

    /// <summary>The local model (the 8B). Model and BaseUrl follow the Ollama section unless set here.</summary>
    public LlmTierOptions Local { get; set; } = new();

    /// <summary>The bigger local model, tried after the 8B fails or finds nothing. Its BaseUrl follows Ollama.</summary>
    public LlmTierOptions LocalLarge { get; set; } = new()
    {
        Model = "qwen3:14b", ReasoningEffort = "none", TimeoutSeconds = 180,
    };

    /// <summary>
    /// The eval's faithfulness judge (never used by the app, never in routing): a different model from the answer
    /// writer. Its BaseUrl follows Ollama.
    /// </summary>
    public LlmTierOptions Judge { get; set; } = new()
    {
        Model = "qwen3:14b", ReasoningEffort = "none", TimeoutSeconds = 180,
    };

    /// <summary>Tiers in the order they are tried. Empty means the default, local then local-large.</summary>
    public List<string> Routing { get; set; } = [];

    public CacheOptions Cache { get; set; } = new();

    public static readonly string[] TierNames = ["local", "local-large"];

    /// <summary>The routing used when Analyst:Routing is empty.</summary>
    public static readonly IReadOnlyList<string> DefaultRouting = ["local", "local-large"];

    /// <summary>The settings of a tier by name ("local" or "local-large").</summary>
    public LlmTierOptions Tier(string name) => name switch
    {
        "local" => Local,
        "local-large" => LocalLarge,
        "judge" => Judge,
        _ => throw new ArgumentException($"Unknown model tier '{name}'.", nameof(name)),
    };

    /// <summary>Why these settings can't be used, or null when they can.</summary>
    public string? Problem()
    {
        if (Routing.Count == 0) return "Analyst:Routing must name at least one tier.";
        if (Routing.Distinct().Count() != Routing.Count) return "Analyst:Routing names a tier twice.";
        foreach (var name in Routing)
        {
            if (!TierNames.Contains(name))
                return $"Analyst:Routing has an unknown tier '{name}' (known: {string.Join(", ", TierNames)}).";
            var tier = Tier(name);
            if (!Uri.TryCreate(tier.BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                return $"The {name} tier's BaseUrl must be an http(s) URL (got '{tier.BaseUrl}').";
            if (string.IsNullOrWhiteSpace(tier.Model)) return $"The {name} tier needs a Model.";
            if (tier.TimeoutSeconds is < 1 or > 600) return $"The {name} tier's TimeoutSeconds must be 1-600.";
            if (tier.ContextLength is < 1) return $"The {name} tier's ContextLength must be positive.";
        }
        return null;
    }

    /// <summary>The call log and the caches (analyst.db); a relative path is resolved in the data folder.</summary>
    public string LogPath { get; set; } = "analyst.db";

    /// <summary>US dollars per million tokens, by model name. A model not listed costs 0 (local models).</summary>
    public Dictionary<string, ModelPrice> Prices { get; set; } = new();
}

/// <summary>One OpenAI-compatible endpoint and model.</summary>
public sealed class LlmTierOptions
{
    /// <summary>Base URL ending in /v1, e.g. http://localhost:11434/v1.</summary>
    public string BaseUrl { get; set; } = "";

    public string Model { get; set; } = "";

    /// <summary>Only for cloud tiers; from an environment variable, never committed.</summary>
    public string? ApiKey { get; set; }

    /// <summary>A call taking longer than this counts as the model being unavailable.</summary>
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>Sent as "reasoning_effort" when set: "none" stops qwen3 from thinking before it answers.</summary>
    public string? ReasoningEffort { get; set; }

    /// <summary>
    /// "local" for Ollama tiers (errors say to start Ollama; called on Ollama's own /api/chat); a cloud tier names its
    /// provider (called on the OpenAI-compatible /chat/completions).
    /// </summary>
    public string Provider { get; set; } = "local";

    public bool IsOllama => Provider == "local";

    /// <summary>
    /// Ollama tiers only: the context size to load the model with (num_ctx); empty means Ollama's default. The tier
    /// running the photo model takes Ollama:ContextLength, so switching between photos and questions reloads nothing.
    /// </summary>
    public int? ContextLength { get; set; }

    /// <summary>Ollama tiers only: how long the model stays loaded after a call; the photo model's tier takes Ollama:KeepAlive.</summary>
    public string? KeepAlive { get; set; }
}

public sealed class ModelPrice
{
    public decimal InputPerMillion { get; set; }
    public decimal OutputPerMillion { get; set; }
}

/// <summary>"Analyst:Cache": the SQL and answer caches (on by default; the eval turns them off).</summary>
public sealed class CacheOptions
{
    public bool Enabled { get; set; } = true;
    public int MaxAgeDays { get; set; } = 30;
}
