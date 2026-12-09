// Also compiled by the test project (tests/ReceiptExtractor.Tests, LogLinesTests), so it uses the base library only.
using System.Text.RegularExpressions;

namespace LiveDemoLauncher;

/// <summary>
/// The window's simple log. It hides only noise it knows (build output, the Funnel banner, ASP.NET's start-up lines)
/// and keeps everything else, so a failure nobody foresaw still shows; warnings and errors always show.
/// </summary>
public static partial class LogLines
{
    // What live-demo.ps1 writes when it opens an app (SyncTests), which is closed again at the end.
    public const string TailscaleStarted = "Starting Tailscale...";
    public const string OllamaStarted = "Starting Ollama...";

    // The service's console log: "19:18:52 info: LiveDemo[0] Read a 59 KB photo …".
    [GeneratedRegex(@"^(?<time>\d\d:\d\d):\d\d (?<level>trce|dbug|info|warn|fail|crit): (?<category>[\w.]+)\[\d+\] (?<message>.*)$")]
    private static partial Regex LogLine();

    [GeneratedRegex(@"^\s*Live demo is on at (?<address>\S+)")]
    private static partial Regex AddressLine();

    // Build output, the Funnel banner and the script's hint line: known, and never what went wrong.
    [GeneratedRegex(@"^(Build succeeded\.|\s+\d+ (Warning|Error)\(s\)|Time Elapsed |\s+\S+ -> |\s+Determining projects to restore|" +
        @"\s+All projects are up-to-date for restore|\s+Restored |Available on the internet:|https://\S+/$|\|-- proxy |" +
        @"Funnel started and running in the background|To disable the proxy, run: |\s*\(VITE_LIVE_URL )")]
    private static partial Regex Noise();

    /// <summary>The line as the simple log shows it, or null to hide it. <paramref name="arrived"/> times lines without their own.</summary>
    public static string? Simplify(string line, DateTime arrived)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        if (LogLine().Match(line) is { Success: true } log)
        {
            var time = log.Groups["time"].Value;
            var message = log.Groups["message"].Value;
            return log.Groups["level"].Value switch
            {
                "warn" => $"{time}  Warning: {message}",
                "fail" or "crit" => $"{time}  Error: {message}",
                _ when log.Groups["category"].Value.StartsWith("Microsoft.", StringComparison.Ordinal) => null,
                _ => $"{time}  {message}",
            };
        }

        var at = arrived.ToString("HH:mm");
        if (AddressLine().Match(line) is { Success: true } address)
            return $"{at}  Live at {address.Groups["address"].Value}";
        return Noise().IsMatch(line) ? null : $"{at}  {line.Trim()}";
    }
}
