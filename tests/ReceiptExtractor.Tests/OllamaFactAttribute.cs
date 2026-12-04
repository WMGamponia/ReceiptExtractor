namespace ReceiptExtractor.Tests;

/// <summary>A test against a real local Ollama: skipped unless ANALYST_OLLAMA=1 (CI has no model).</summary>
public sealed class OllamaFactAttribute : FactAttribute
{
    public OllamaFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ANALYST_OLLAMA") != "1")
            Skip = "Set ANALYST_OLLAMA=1 to run against a local Ollama";
    }
}
