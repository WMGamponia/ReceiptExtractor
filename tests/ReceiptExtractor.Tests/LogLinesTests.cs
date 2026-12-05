using LiveDemoLauncher;

namespace ReceiptExtractor.Tests;

/// <summary>
/// LiveDemo.exe's simple log: known noise hidden, everything else kept (scripts/LiveDemoLauncher/LogLines.cs).
/// </summary>
public sealed class LogLinesTests
{
    private static readonly DateTime Arrived = new(2026, 12, 5, 19, 17, 40);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Build succeeded.")]
    [InlineData("    0 Warning(s)")]
    [InlineData("    0 Error(s)")]
    [InlineData("Time Elapsed 00:00:01.28")]
    [InlineData("  ReceiptExtractor.Api -> E:\\Work\\Projects\\ReceiptExtractor\\src\\ReceiptExtractor.Api\\bin\\Release\\net10.0\\ReceiptExtractor.Api.dll")]
    [InlineData("  Determining projects to restore...")]
    [InlineData("  All projects are up-to-date for restore.")]
    [InlineData("Available on the internet:")]
    [InlineData("https://pc-main.tailaa417b.ts.net/")]
    [InlineData("|-- proxy http://127.0.0.1:5090")]
    [InlineData("Funnel started and running in the background.")]
    [InlineData("To disable the proxy, run: tailscale funnel --https=443 off")]
    [InlineData("  (VITE_LIVE_URL in Cloudflare Pages must be this address.) Stop it from the window.")]
    [InlineData("19:17:41 info: Microsoft.Hosting.Lifetime[14] Now listening on: http://localhost:5090")]
    [InlineData("19:17:41 info: Microsoft.Hosting.Lifetime[0] Content root path: E:\\Work\\")]
    public void Hides_known_noise(string line)
    {
        Assert.Null(LogLines.Simplify(line, Arrived));
    }

    [Fact]
    public void Log_lines_lose_their_category()
    {
        Assert.Equal("19:18  Read a 59 KB photo for visitor 3C7C85 in 25.59s (0 fields kept); 99 of 100 reads left",
            LogLines.Simplify("19:18:52 info: LiveDemo[0] Read a 59 KB photo for visitor 3C7C85 in 25.59s (0 fields kept); 99 of 100 reads left", Arrived));
        Assert.Equal("19:19  Run limits reset from the window",
            LogLines.Simplify("19:19:03 info: ReceiptExtractor.Api.LiveDemo.LiveControl[0] Run limits reset from the window", Arrived));
    }

    [Theory]
    [InlineData("19:23:06 warn: ReceiptExtractor.Api.LiveDemo.LiveIdleStop[0] Nobody has used the live demo for 60 minutes; stopping.",
        "19:23  Warning: Nobody has used the live demo for 60 minutes; stopping.")]
    [InlineData("19:23:06 fail: Microsoft.AspNetCore.Server.Kestrel[13] Connection id \"0HN\" unhandled exception.",
        "19:23  Error: Connection id \"0HN\" unhandled exception.")]
    [InlineData("19:23:06 crit: Microsoft.AspNetCore.Hosting.Diagnostics[6] Application startup exception",
        "19:23  Error: Application startup exception")]
    [InlineData("19:23:06 warn: Microsoft.Hosting.Lifetime[0] Something odd",
        "19:23  Warning: Something odd")]
    public void Warnings_and_errors_always_show(string line, string expected)
    {
        Assert.Equal(expected, LogLines.Simplify(line, Arrived));
    }

    [Theory]
    [InlineData("Can't reach Ollama on this PC. Start the Ollama app, then run this again.")]
    [InlineData("Starting Tailscale...")]
    [InlineData("Live demo stopped; Funnel is off.")]
    [InlineData("error MSB3027: Could not copy apphost.exe")]
    public void Unknown_lines_are_kept_with_the_time_they_arrived(string line)
    {
        Assert.Equal("19:17  " + line, LogLines.Simplify(line, Arrived));
    }

    [Fact]
    public void The_address_line_is_short()
    {
        Assert.Equal("19:17  Live at https://pc-main.tailaa417b.ts.net",
            LogLines.Simplify("  Live demo is on at https://pc-main.tailaa417b.ts.net", Arrived));
    }
}
