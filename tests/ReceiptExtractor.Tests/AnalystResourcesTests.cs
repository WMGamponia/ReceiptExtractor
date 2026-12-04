using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>prompts/schema.md must describe exactly the analyst views, with made-up sample values only.</summary>
public sealed class AnalystResourcesTests : IDisposable
{
    private readonly AnalystTestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));

    /// <summary>Column names listed under each "## view" heading as "- `column` ...".</summary>
    private static Dictionary<string, List<string>> DescribedColumns()
    {
        var described = new Dictionary<string, List<string>>();
        List<string>? current = null;
        foreach (var line in AnalystResources.SchemaDescription.ReplaceLineEndings("\n").Split('\n'))
        {
            var heading = Regex.Match(line, @"^## `?(\w+)`?");
            if (heading.Success)
                described[heading.Groups[1].Value] = current = [];
            else if (current is not null && Regex.Match(line, @"^- `(\w+)`") is { Success: true } column)
                current.Add(column.Groups[1].Value);
        }
        return described;
    }

    private Dictionary<string, List<string>> ActualColumns()
    {
        using var analyst = AnalystConnection.Open(_db.Path);
        var actual = new Dictionary<string, List<string>>();
        foreach (var view in AnalystConnection.ViewNames)
        {
            using var command = analyst.Connection.CreateCommand();
            command.CommandText = $"SELECT name FROM pragma_table_info('{view}', 'temp')";
            using var reader = command.ExecuteReader();
            var columns = new List<string>();
            while (reader.Read())
                columns.Add(reader.GetString(0));
            actual[view] = columns;
        }
        return actual;
    }

    [Fact]
    public void Hash_ignores_line_endings()
    {
        Assert.Equal(AnalystResources.Hash("a\r\nb"), AnalystResources.Hash("a\nb"));
        Assert.Equal(AnalystResources.Hash("a\rb"), AnalystResources.Hash("a\nb"));
        Assert.Matches("^[0-9a-f]{12}$", AnalystResources.Hash("a\nb"));
        Assert.NotEqual(AnalystResources.Hash("a", "b"), AnalystResources.Hash("ab"));
    }

    [Fact]
    public void Schema_version_covers_views_and_description()
    {
        Assert.Equal(AnalystResources.Hash(AnalystResources.ViewsSql, AnalystResources.SchemaDescription),
            AnalystResources.SchemaVersion);
    }

    [Fact]
    public void Prompts_are_embedded()
    {
        Assert.All(["run_sql", "find_merchant", "cannot_answer"],
            a => Assert.Contains(a, AnalystResources.SystemPrompt));
        Assert.Contains("\"answer\"", AnalystResources.AnswerPrompt);
        Assert.All(["\"verdict\"", "pass", "fail"], w => Assert.Contains(w, AnalystResources.JudgePrompt));
    }

    [Fact]
    public void Prompt_version_covers_every_prompt()
    {
        var files = Directory.GetFiles(RepoFile("prompts"), "*.md")
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .Select(File.ReadAllText)
            .ToArray();

        Assert.True(files.Length >= 3);
        Assert.Equal(AnalystResources.Hash(files), AnalystResources.PromptVersion);
    }

    [Fact]
    public void Schema_description_lists_every_view_column()
    {
        var described = DescribedColumns();

        foreach (var (view, columns) in ActualColumns())
        {
            Assert.True(described.ContainsKey(view), $"schema.md has no section for {view}");
            Assert.All(columns, c => Assert.Contains(c, described[view]));
        }
    }

    [Fact]
    public void Schema_description_has_no_unknown_columns()
    {
        var actual = ActualColumns();

        foreach (var (view, columns) in DescribedColumns())
        {
            Assert.True(actual.ContainsKey(view), $"schema.md describes {view}, which isn't a view");
            Assert.All(columns, c => Assert.Contains(c, actual[view]));
        }
    }

    [Fact]
    public void Prompts_use_no_dataset_merchants()
    {
        var description = string.Join("\n", AnalystResources.SchemaDescription, AnalystResources.SystemPrompt,
            AnalystResources.AnswerPrompt);
        var merchants = Directory.GetFiles(RepoFile("datasets/receipts"), "*.json")
            .Select(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement)
            .Where(r => r.TryGetProperty("merchant", out var m) && m.ValueKind == JsonValueKind.String)
            .Select(r => r.GetProperty("merchant").GetString()!)
            .Where(m => m.Length >= 4)
            .Distinct();

        Assert.All(merchants, m => Assert.DoesNotContain(m, description, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Schema_description_lists_every_category()
    {
        Assert.All(ReceiptExtractor.Api.Validation.Categories.All,
            c => Assert.Contains(c, AnalystResources.SchemaDescription));
    }

    /// <summary>
    /// The eval's Python (eval/analyst/versions.py) hashes the same files the same way, checked on the same vectors.
    /// A "bom" vector's texts are each written to a file with a UTF-8 BOM and read back the way resources are read.
    /// </summary>
    [Fact]
    public void Hash_matches_shared_vectors()
    {
        var vectors = JsonDocument.Parse(File.ReadAllText(RepoFile("tests/analyst-hash-cases.json"))).RootElement;
        Assert.True(vectors.GetArrayLength() >= 4);
        foreach (var vector in vectors.EnumerateArray())
        {
            var texts = vector.GetProperty("texts").EnumerateArray().Select(t => t.GetString()!).ToArray();
            if (vector.TryGetProperty("bom", out var bom) && bom.GetBoolean())
                texts = texts.Select(text =>
                {
                    using var reader = new StreamReader(new MemoryStream(
                        new System.Text.UTF8Encoding(true).GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(text)).ToArray()));
                    return reader.ReadToEnd();
                }).ToArray();
            Assert.Equal(vector.GetProperty("hash").GetString(), AnalystResources.Hash(texts));
        }
    }
}
