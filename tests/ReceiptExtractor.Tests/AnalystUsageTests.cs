using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>The usage numbers on the Ask page, from the call log.</summary>
public sealed class AnalystUsageTests
{
    private static readonly DateOnly Today = new(2026, 12, 5);
    private static readonly DateTimeOffset Noon = new(2026, 12, 5, 4, 0, 0, TimeSpan.Zero); // noon in Manila

    private static LlmCall Call(string tier, LlmTask task = LlmTask.Sql, decimal cost = 0m, string? reason = null,
        bool success = true, DateTimeOffset? at = null) =>
        new(at ?? Noon, task, tier, tier == "cache" ? "cache" : "local", "m", 10, 5, cost, 100, tier == "cache", reason,
            success, success ? null : "boom");

    [Fact]
    public void Counts_cache_hits_tiers_escalations_and_cost()
    {
        var calls = new[]
        {
            Call("local", cost: 0.01m), Call("local"),
            Call("local-large", cost: 0.02m, reason: "escalated: nothing found"),
            Call("cache"),
            Call("local", LlmTask.Answer),
            Call("local", reason: "fallback: local-large unavailable", success: false),
        };

        var usage = AnalystUsage.Summarize(calls, Today, 30);

        Assert.Equal(30, usage.Days);
        Assert.Equal(6, usage.Calls);
        Assert.Equal(1, usage.CacheHits);
        Assert.Equal(1.0 / 6, usage.CacheHitRate, 6);
        Assert.Equal(["local", "local-large"], usage.ByTier.Select(t => t.Tier));
        Assert.Equal(4, usage.ByTier[0].Calls);
        Assert.Equal(0.8, usage.ByTier[0].Share, 6);
        Assert.Equal(1, usage.ByTier[1].Calls);
        Assert.Equal(1, usage.Escalations);
        Assert.Equal(1, usage.Fallbacks);
        Assert.Equal(1, usage.Failures);
        Assert.Equal(0.03m, usage.CostUsd);
    }

    [Fact]
    public void No_calls_is_all_zeros()
    {
        var usage = AnalystUsage.Summarize([], Today, 30);

        Assert.Equal(0, usage.Calls);
        Assert.Equal(0, usage.CacheHitRate);
        Assert.Empty(usage.ByTier);
        Assert.Equal(30, usage.PerDay.Count);
    }

    [Fact]
    public void Judge_calls_are_not_usage()
    {
        var usage = AnalystUsage.Summarize([Call("judge", LlmTask.Judge, cost: 1m), Call("local")], Today, 30);

        Assert.Equal(1, usage.Calls);
        Assert.Equal(0m, usage.CostUsd);
        Assert.Equal(["local"], usage.ByTier.Select(t => t.Tier));
    }

    [Fact]
    public void Days_are_Manila_days()
    {
        var lateUtc = new DateTimeOffset(2026, 12, 4, 17, 30, 0, TimeSpan.Zero); // 01:30 on Dec 5 in Manila

        var usage = AnalystUsage.Summarize([Call("local", cost: 0.5m, at: lateUtc)], Today, 2);

        Assert.Equal([new UsageDay(new DateOnly(2026, 12, 4), 0, 0m), new UsageDay(Today, 1, 0.5m)], usage.PerDay);
    }

    [Fact]
    public void Every_day_is_listed_even_without_calls()
    {
        var usage = AnalystUsage.Summarize([Call("local")], Today, 7);

        Assert.Equal(7, usage.PerDay.Count);
        Assert.Equal(new DateOnly(2026, 11, 29), usage.PerDay[0].Date);
        Assert.Equal(Today, usage.PerDay[^1].Date);
        Assert.Equal(1, usage.PerDay.Sum(d => d.Calls));
    }

    [Fact]
    public void Calls_before_the_first_day_are_left_out()
    {
        var old = new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero);

        var usage = AnalystUsage.Summarize([Call("local", at: old), Call("local")], Today, 7);

        Assert.Equal(1, usage.Calls);
    }

    [Fact]
    public void First_day_starts_at_Manila_midnight()
    {
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 16, 0, 0, TimeSpan.Zero), AnalystUsage.Since(Today, 7));
    }
}
