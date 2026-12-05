using System.Text.Json;
using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>The context code hands the model: today in Manila and ready-made date ranges, so it never does date math.</summary>
public sealed class QuestionContextTests
{
    private static DateOnly D(string s) => DateOnly.Parse(s);

    private static DateRange R(string from, string to) => new(D(from), D(to));

    public sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void Ranges_on_the_pinned_day()
    {
        var ranges = QuestionContext.Build(D("2026-11-18"), "q", []).Ranges;

        Assert.Equal(R("2026-11-18", "2026-11-18"), ranges["today"]);
        Assert.Equal(R("2026-11-16", "2026-11-22"), ranges["this_week"]);
        Assert.Equal(R("2026-11-09", "2026-11-15"), ranges["last_week"]);
        Assert.Equal(R("2026-11-01", "2026-11-30"), ranges["this_month"]);
        Assert.Equal(R("2026-10-01", "2026-10-31"), ranges["last_month"]);
        Assert.Equal(R("2026-10-01", "2026-12-31"), ranges["this_quarter"]);
        Assert.Equal(R("2026-01-01", "2026-12-31"), ranges["this_year"]);
        Assert.Equal(R("2025-01-01", "2025-12-31"), ranges["last_year"]);
        Assert.Equal(R("2026-03-01", "2026-03-31"), ranges["March (Marso)"]);
        Assert.Equal(R("2025-12-01", "2025-12-31"), ranges["December (Disyembre)"]);
        Assert.Equal(R("2026-11-01", "2026-11-30"), ranges["November (Nobyembre)"]);
        Assert.Equal(20, ranges.Count);
    }

    [Fact]
    public void Ranges_across_a_year_boundary()
    {
        var ranges = QuestionContext.Build(D("2026-01-05"), "q", []).Ranges;

        Assert.Equal(R("2025-12-01", "2025-12-31"), ranges["last_month"]);
        Assert.Equal(R("2026-01-05", "2026-01-11"), ranges["this_week"]);
        Assert.Equal(R("2025-12-29", "2026-01-04"), ranges["last_week"]);
        Assert.Equal(R("2025-02-01", "2025-02-28"), ranges["February (Pebrero)"]);
    }

    [Fact]
    public void Manila_today_is_utc_plus_8()
    {
        Assert.Equal(D("2026-11-18"), Manila.Today(new FixedTime(DateTimeOffset.Parse("2026-11-17T16:30:00Z"))));
        Assert.Equal(D("2026-11-17"), Manila.Today(new FixedTime(DateTimeOffset.Parse("2026-11-17T15:59:00Z"))));
    }

    [Fact]
    public void ToJson_has_iso_dates()
    {
        var json = JsonDocument.Parse(QuestionContext.Build(D("2026-11-18"), "Grab?", ["Grab"]).ToJson()).RootElement;

        Assert.Equal("2026-11-18", json.GetProperty("today").GetString());
        Assert.Equal("Wednesday", json.GetProperty("weekday").GetString());
        Assert.Equal(["2026-10-01", "2026-10-31"],
            json.GetProperty("ranges").GetProperty("last_month").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["Grab"], json.GetProperty("merchant_hints").EnumerateArray().Select(e => e.GetString()));
    }
}
