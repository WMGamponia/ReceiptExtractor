// Compiled by the API and by LiveDemo.exe (scripts/LiveDemoLauncher links this file), so it uses the base library only.
using System.Text.Json;

namespace ReceiptExtractor.Api.LiveDemo;

/// <summary>
/// How LiveDemo.exe talks to the live demo service: one command per line on the service's stdin, and status lines
/// (<see cref="StatusPrefix"/> + JSON) among the log on its stdout. Only with <c>--LiveDemo:Control=true</c>.
/// See docs/superpowers/specs/2026-12-05-live-demo-window-design.md.
/// </summary>
public static class LiveControlProtocol
{
    public const string ResetRun = "reset-run";
    public const string ResetVisitors = "reset-visitors";
    public const string Stop = "stop";
    public const string Status = "status";

    public const string StatusPrefix = "@live-status ";

    /// <summary>How long before an idle stop the service logs a warning and the window shows one.</summary>
    public static readonly TimeSpan IdleWarning = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Format(LiveStatusLine status) => StatusPrefix + JsonSerializer.Serialize(status, Json);

    /// <summary>The status in a status line; null for any other line (the log).</summary>
    public static LiveStatusLine? TryParse(string line)
    {
        if (!line.StartsWith(StatusPrefix, StringComparison.Ordinal))
            return null;
        try
        {
            return JsonSerializer.Deserialize<LiveStatusLine>(line.AsSpan(StatusPrefix.Length), Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Counts only: never an address, a visitor code or anything a visitor sent.</summary>
public sealed record LiveStatusLine(int ReadsLeft, int Reads, int QuestionsLeft, int Questions, int AtLimit, int InLine,
    DateTimeOffset? IdleStopAt, DateTimeOffset StopAt);
