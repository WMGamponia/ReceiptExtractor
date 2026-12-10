using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReceiptExtractor.Api.Extraction;
using ReceiptExtractor.Api.Validation;

namespace ReceiptExtractor.Tests;

/// <summary>
/// Rules that exist in more than one place (see "Keep these in sync" in .github/copilot-instructions.md).
/// These fail when one copy changes without the other.
/// </summary>
public class SyncTests
{
    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));

    public static TheoryData<string> VatCaseNames() =>
        new(VatCases().Select(c => c.GetProperty("name").GetString()!));

    private static IEnumerable<JsonElement> VatCases() =>
        JsonDocument.Parse(File.ReadAllText(RepoFile("tests/vat-cases.json"))).RootElement.GetProperty("cases").EnumerateArray();

    private static decimal Amount(JsonElement c, string name) =>
        c.GetProperty(name).ValueKind == JsonValueKind.Null ? 0 : c.GetProperty(name).GetDecimal();

    /// <summary>Same cases as vatWarnings in web/src/format.test.ts and vat_check in eval/test_scoring.py.</summary>
    [Theory]
    [MemberData(nameof(VatCaseNames))]
    public void Vat_check_matches_the_shared_cases(string name)
    {
        var c = VatCases().Single(x => x.GetProperty("name").GetString() == name);

        var flags = ReceiptValidator.VatFlags(Amount(c, "total"), Amount(c, "vat"), Amount(c, "vatable"),
            Amount(c, "exempt"), Amount(c, "discount"), Amount(c, "service_charge"));

        Assert.Equal(c.GetProperty("problems").GetInt32(), flags.Count);
    }

    [Fact]
    public void Prompt_matches_the_eval_prompt()
    {
        // The eval scores eval/try_vision.py's PROMPT; the app sends OllamaExtractor.Prompt. They must be the same
        // prompt, or the eval numbers (and the CI accuracy check) say nothing about the app. The app adds the category.
        var python = Regex.Match(File.ReadAllText(RepoFile("eval/try_vision.py")), "PROMPT = \"\"\"(.*?)\"\"\"", RegexOptions.Singleline)
            .Groups[1].Value.ReplaceLineEndings("\n");
        var app = Regex.Replace(OllamaExtractor.Prompt.ReplaceLineEndings("\n"), @"- category:.*?\n  Other\n", "", RegexOptions.Singleline);

        Assert.NotEmpty(python);
        Assert.Equal(python, app);
    }

    [Fact]
    public void Photo_size_limit_matches_the_eval()
    {
        // The eval shrinks photos the same way the app does, or its accuracy says nothing about what the app reads.
        var python = Regex.Match(File.ReadAllText(RepoFile("eval/try_vision.py")), @"^MAX_SIDE = (\d+)", RegexOptions.Multiline)
            .Groups[1].Value;

        Assert.Equal(PhotoForModel.MaxSide.ToString(), python);

        // The web app shrinks phone photos to the same size before uploading (web/src/imageTools.ts).
        var web = Regex.Match(File.ReadAllText(RepoFile("web/src/imageTools.ts")), @"MAX_PHOTO_SIDE = (\d+)").Groups[1].Value;
        Assert.Equal(PhotoForModel.MaxSide.ToString(), web);
    }

    [Fact]
    public void Confidence_threshold_is_the_same_everywhere()
    {
        // appsettings.json is what the app uses; the OllamaOptions default covers a missing setting; the demo site
        // (no server) has its own copy in demoApi.ts.
        var settings = JsonDocument.Parse(File.ReadAllText(RepoFile("src/ReceiptExtractor.Api/appsettings.json")))
            .RootElement.GetProperty("Ollama").GetProperty("MinConfidence").GetDouble();
        var demo = Regex.Match(File.ReadAllText(RepoFile("web/src/demo/demoApi.ts")), @"export const MIN_CONFIDENCE = ([0-9.]+)");

        Assert.Equal(settings, new OllamaOptions().MinConfidence);
        Assert.True(demo.Success, "MIN_CONFIDENCE not found in demoApi.ts");
        Assert.Equal(settings, double.Parse(demo.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Launcher_compiles_the_control_protocol()
    {
        // LiveDemo.exe and the live demo service must read and write the same commands and status lines.
        var launcher = File.ReadAllText(RepoFile("scripts/LiveDemoLauncher/LiveDemoLauncher.csproj"));
        var script = File.ReadAllText(RepoFile("scripts/live-demo.ps1"));

        Assert.Contains(@"src\ReceiptExtractor.Api\LiveDemo\LiveControlProtocol.cs", launcher);
        Assert.Contains("--LiveDemo:Control=true", script);
    }

    [Fact]
    public void Live_demo_script_checks_the_port_before_anything_else()
    {
        // A second run would fail on the port and then turn Funnel off under the live demo already running.
        var script = File.ReadAllText(RepoFile("scripts/live-demo.ps1"));
        var check = script.IndexOf("Get-NetTCPConnection -LocalPort $Port -State Listen", StringComparison.Ordinal);

        Assert.True(check >= 0, "live-demo.ps1 doesn't check whether the port is taken");
        Assert.True(check < script.IndexOf("funnel --bg", StringComparison.Ordinal));
        Assert.True(check < script.IndexOf("dotnet build", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("$startedTailscale", "Start-Process $tailscaleApp", "tailscale-ipn")]
    [InlineData("$startedOllama", "Start-Process $ollamaApp", "'ollama app'")]
    public void Live_demo_script_closes_the_apps_it_started(string flag, string start, string closes)
    {
        // The script leaves the PC as it found it: an app it opened is closed again on every way out once it has (a
        // missing model, Tailscale, a failed build or Funnel too), so its cleanup starts before the first app does.
        var script = File.ReadAllText(RepoFile("scripts/live-demo.ps1"));
        var started = script.IndexOf($"{flag} = $true", StringComparison.Ordinal);
        var cleanup = script.IndexOf("\ntry {", StringComparison.Ordinal); // the script's own, not a function's
        var finallyAt = script.IndexOf("} finally {", StringComparison.Ordinal);

        Assert.True(started > script.IndexOf(start, StringComparison.Ordinal),
            $"live-demo.ps1 doesn't remember that it ran {start}");
        Assert.True(cleanup >= 0 && cleanup < script.IndexOf("$ollamaApp", StringComparison.Ordinal),
            "the cleanup in live-demo.ps1 starts after it may have opened an app");
        Assert.Contains($"if ({flag})", script[finallyAt..]);
        Assert.Contains(closes, script[finallyAt..]);
    }

    [Theory]
    [InlineData(LiveDemoLauncher.LogLines.TailscaleStarted)]
    [InlineData(LiveDemoLauncher.LogLines.OllamaStarted)]
    public void Window_knows_the_lines_the_script_writes_when_it_starts_an_app(string line)
    {
        // When the window ends the script itself (its finally never runs), these lines say which apps to close.
        var script = File.ReadAllText(RepoFile("scripts/live-demo.ps1"));
        Assert.Contains($"Write-Host '{line}'", script);
    }
}
