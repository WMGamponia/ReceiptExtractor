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

    private static readonly Lazy<string> Views = new(() => Read("analyst/views.sql"));
    private static readonly Lazy<string> Schema = new(() => Read("prompts/schema.md"));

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
