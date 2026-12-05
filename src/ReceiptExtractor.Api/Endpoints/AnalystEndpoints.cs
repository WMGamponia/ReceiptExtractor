using Microsoft.AspNetCore.Http.HttpResults;
using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Api.Endpoints;

/// <summary>Where receipts.db is: the analyst opens the file itself, read-only, once per question.</summary>
public sealed record ReceiptsDatabase(string Path);

public sealed record AskRequest(string? Question);

/// <summary>One receipt behind an answer; <see cref="Value"/> is its value of the list's measure, formatted.</summary>
public sealed record AskReceiptItem(string Id, string? Date, string? Merchant, string? Category, string Value);

/// <summary>
/// The receipts behind an answer (<see cref="AnswerReceipts"/>), with money formatted like the rows. Items may be fewer
/// than Count (at most 200).
/// </summary>
public sealed record AskReceipts(int Count, string Measure, string Sum, string Order, IReadOnlyList<AskReceiptItem> Items)
{
    public static AskReceipts? From(AnswerReceipts? receipts) => receipts is null ? null : new(receipts.Count,
        receipts.Measure, AnswerChecks.Format(receipts.Measure, receipts.Sum), receipts.Order,
        receipts.Items.Select(i => new AskReceiptItem(i.Id, i.Date, i.Merchant, i.Category,
            AnswerChecks.Format(receipts.Measure, i.Value))).ToList());
}

/// <summary>
/// One answer for the Ask page. Rows are already formatted the way the answer step saw them (money as ₱1,234.50),
/// so the page needs no copy of that rule.
/// </summary>
public sealed record AskResponse(string Answer, string? Sql, string? Interpretation, IReadOnlyList<string> Columns,
    IReadOnlyList<string[]> Rows, bool Truncated, int Attempts, string? Model, bool SqlCached, bool AnswerCached,
    int LatencyMs, decimal CostUsd, int UnconfirmedCount, int UndatedCount, IReadOnlyList<string> Routing, bool Refused,
    bool Failed, AskReceipts? Receipts = null)
{
    /// <summary>The page's view of an answer (also the live demo's POST /api/ask).</summary>
    public static AskResponse From(AnalystAnswer answer)
    {
        var rows = answer.Rows
            .Select(row => answer.Columns.Select((column, i) => AnswerChecks.Format(column, row[i])).ToArray())
            .ToList();
        return new AskResponse(answer.Answer, answer.Sql, answer.Interpretation, answer.Columns, rows,
            answer.Truncated, answer.Attempts, answer.Model, answer.SqlCached, answer.AnswerCached, answer.LatencyMs,
            answer.CostUsd, answer.UnconfirmedCount, answer.UndatedCount, answer.Routing, answer.Refused,
            answer.Failed, AskReceipts.From(answer.Receipts));
    }
}

/// <summary>The AI analyst's endpoints (spec sections 3, 4 and 6). Main app only, never the live demo.</summary>
public static class AnalystEndpoints
{
    public const string TooLong = "Ask a question of up to 500 characters.";

    public static IEndpointRouteBuilder MapAnalystEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/analyst/ask", Ask)
            .WithTags("Analyst")
            .WithSummary("Answers a question about your confirmed receipts, with the SQL it ran and the rows it got.");
        app.MapGet("/api/analyst/usage", Usage)
            .WithTags("Analyst")
            .WithSummary("Model calls, cache hits, tiers and cost per day over the last N days (Manila days).");
        return app;
    }

    private static async Task<Results<Ok<AskResponse>, ValidationProblem, EmptyHttpResult>> Ask(AskRequest request,
        AnalystService analyst, ReceiptsDatabase database, CancellationToken ct)
    {
        var question = request.Question?.Trim() ?? "";
        if (question.Length == 0 || question.Length > AnalystService.MaxQuestionLength)
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["question"] = [TooLong] });

        AnalystAnswer answer;
        try
        {
            answer = await analyst.AskAsync(question, database.Path, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return TypedResults.Empty; // the page went away; nobody is waiting for the answer
        }

        return TypedResults.Ok(AskResponse.From(answer));
    }

    /// <param name="days">How many days back, today included (1-365, default 30)</param>
    private static Results<Ok<UsageSummary>, ValidationProblem> Usage(LlmCallLog log, TimeProvider time, int days = 30)
    {
        if (days is < 1 or > AnalystUsage.MaxDays)
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
                { ["days"] = [$"'days' must be between 1 and {AnalystUsage.MaxDays}."] });
        var today = Manila.Today(time);
        return TypedResults.Ok(AnalystUsage.Summarize(log.Since(AnalystUsage.Since(today, days)), today, days));
    }
}
