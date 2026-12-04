using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace ReceiptExtractor.Api.Analyst;

/// <summary>
/// The analyst's embedded files (Analyst/*.sql|json as analyst/..., repo-root prompts/*.md as prompts/...) and the
/// version hashes that tie cached SQL and eval runs to their exact text. The eval's Python reads the same repo files.
/// </summary>
public static class AnalystResources
{
    public static string ViewsSql => Views.Value;
    public static string SchemaDescription => Schema.Value;

    /// <summary>Changes whenever views.sql or prompts/schema.md changes (line endings ignored).</summary>
    public static string SchemaVersion => Hash(ViewsSql, SchemaDescription);

    public static string SystemPrompt => SystemText.Value;
    public static string AnswerPrompt => AnswerText.Value;
    public static string JudgePrompt => JudgeText.Value;

    /// <summary>Changes whenever any prompts/*.md changes, or one is added (hashed in ordinal file-name order).</summary>
    public static string PromptVersion => Prompts.Value;

    private static readonly Lazy<string> Views = new(() => Read("analyst/views.sql"));
    private static readonly Lazy<string> Schema = new(() => Read("prompts/schema.md"));
    private static readonly Lazy<string> SystemText = new(() => Read("prompts/system.md"));
    private static readonly Lazy<string> AnswerText = new(() => Read("prompts/answer.md"));
    private static readonly Lazy<string> JudgeText = new(() => Read("prompts/judge.md"));
    private static readonly Lazy<string> Prompts = new(() => Hash(Assembly.GetExecutingAssembly()
        .GetManifestResourceNames()
        .Where(n => n.StartsWith("prompts/", StringComparison.Ordinal) && n.EndsWith(".md", StringComparison.Ordinal))
        .Order(StringComparer.Ordinal)
        .Select(Read)
        .ToArray()));

    public static string Read(string logicalName)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(logicalName)
            ?? throw new InvalidOperationException($"Embedded resource {logicalName} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>SHA-256 of the texts joined with "\n", line endings normalized to LF: first 12 lower-case hex chars.</summary>
    public static string Hash(params string[] texts)
    {
        var text = string.Join("\n", texts).Replace("\r\n", "\n").Replace('\r', '\n');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];
    }
}
