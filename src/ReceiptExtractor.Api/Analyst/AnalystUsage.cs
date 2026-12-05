namespace ReceiptExtractor.Api.Analyst;

public sealed record TierShare(string Tier, int Calls, double Share);

public sealed record UsageDay(DateOnly Date, int Calls, decimal CostUsd);

/// <summary>What the analyst cost over the last <see cref="Days"/> days (the Ask page's Usage section).</summary>
public sealed record UsageSummary(int Days, int Calls, int CacheHits, double CacheHitRate,
    IReadOnlyList<TierShare> ByTier, int Escalations, int Fallbacks, int Failures, decimal CostUsd,
    IReadOnlyList<UsageDay> PerDay);

/// <summary>
/// Sums the call log (spec section 4, Usage). Calls are the SQL and answer steps, cache hits included; judge calls
/// come from the eval, not from questions, and are left out. Days are Manila days, oldest first, with no gaps.
/// </summary>
public static class AnalystUsage
{
    public const int MaxDays = 365;

    /// <summary>The start of the first day counted, as an instant (Manila midnight).</summary>
    public static DateTimeOffset Since(DateOnly today, int days) =>
        new DateTimeOffset(today.AddDays(-(days - 1)).ToDateTime(TimeOnly.MinValue), Manila.Offset);

    public static UsageSummary Summarize(IEnumerable<LlmCall> calls, DateOnly today, int days)
    {
        var first = today.AddDays(-(days - 1));
        var counted = calls
            .Where(c => c.Task != LlmTask.Judge)
            .Select(c => (Call: c, Day: DateOnly.FromDateTime(c.At.ToOffset(Manila.Offset).DateTime)))
            .Where(c => c.Day >= first && c.Day <= today)
            .ToList();

        var cacheHits = counted.Count(c => c.Call.CacheHit);
        var modelCalls = counted.Where(c => !c.Call.CacheHit).ToList();
        var byTier = modelCalls
            .GroupBy(c => c.Call.Tier)
            .Select(g => new TierShare(g.Key, g.Count(), (double)g.Count() / modelCalls.Count))
            .OrderByDescending(t => t.Calls).ThenBy(t => t.Tier, StringComparer.Ordinal)
            .ToList();
        var perDay = Enumerable.Range(0, days)
            .Select(i => first.AddDays(i))
            .Select(day =>
            {
                var onDay = counted.Where(c => c.Day == day).ToList();
                return new UsageDay(day, onDay.Count, onDay.Sum(c => c.Call.CostUsd));
            })
            .ToList();

        return new UsageSummary(days, counted.Count, cacheHits,
            counted.Count == 0 ? 0 : (double)cacheHits / counted.Count, byTier,
            counted.Count(c => Starts(c.Call, "escalated")), counted.Count(c => Starts(c.Call, "fallback")),
            counted.Count(c => !c.Call.Success), counted.Sum(c => c.Call.CostUsd), perDay);
    }

    private static bool Starts(LlmCall call, string prefix) =>
        call.RoutingReason?.StartsWith(prefix, StringComparison.Ordinal) == true;
}
