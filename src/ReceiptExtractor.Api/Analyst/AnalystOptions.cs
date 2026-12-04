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

    /// <summary>The call log (and later the caches); a relative path is resolved in the data folder.</summary>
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
}

public sealed class ModelPrice
{
    public decimal InputPerMillion { get; set; }
    public decimal OutputPerMillion { get; set; }
}
