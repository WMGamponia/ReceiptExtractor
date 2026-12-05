using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.Analyst;
using ReceiptExtractor.Api.Endpoints;
using ReceiptExtractor.Api.Extraction;
using ReceiptExtractor.Api.Validation;

namespace ReceiptExtractor.Api.LiveDemo;

/// <summary>GET /api/live: the demo site's "is the author's PC on?" check. Null limits are off.</summary>
public sealed record LiveStatus(string Model, int? PerVisitorPerHour, int? QuestionsPerVisitorPerHour);

/// <summary>
/// POST /api/extract: what the model read. Checks and flags are worked out in the browser (demoApi).
/// For Re-extract, the form's optional <c>hints</c> field is a <see cref="ReextractRequest"/> as JSON: the locked
/// fields are given to the model as correct and returned as the visitor sent them.
/// </summary>
public sealed record LiveReading(ReceiptFields Fields, string? Category, double ExtractionSeconds, Confidence? Confidence);

public static class LiveDemoEndpoints
{
    public const string VisitorPolicy = "visitor";
    public const string QuestionPolicy = "question";
    public const string AskPath = "/api/ask";

    /// <summary>The largest question taken in: 500 receipts as JSON fit with room to spare.</summary>
    public const long MaxAskBody = 256 * 1024;

    /// <summary>The largest request taken in: a photo at the upload limit plus the form around it.</summary>
    public const long MaxBody = UploadRules.MaxBytes + 64 * 1024;

    public const string Busy = "The author's PC is busy; try again in a minute.";
    public const string BudgetUsed = "The live demo has read all it will for now; try the sample receipts.";
    public const string TooSlow = "Reading took too long; try again.";
    public const string CouldntRead = "The model couldn't read this photo; try another.";

    public const string QuestionBudgetUsed = "The live demo has answered all it will for now; the example questions still work.";
    public const string AnswerTooSlow = "Answering took too long; try again.";

    public static string OverLimit(int perHour) =>
        $"You've reached the demo's limit of {perHour} receipts an hour; try again later.";

    public static string QuestionLimit(int perHour) =>
        $"You've reached the demo's limit of {perHour} questions an hour; try again later.";

    // Visitors show up in the log as a short code, not their address. The salt is new every run.
    private static readonly byte[] Salt = RandomNumberGenerator.GetBytes(16);

    public static IEndpointRouteBuilder MapLiveDemoEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/live", (IOptions<OllamaOptions> ollama, IOptions<LiveDemoOptions> live) =>
            new LiveStatus(ollama.Value.Model, OnOrNull(live.Value.PerVisitorPerHour), OnOrNull(live.Value.QuestionsPerVisitorPerHour)));

        app.MapPost("/api/extract", Extract)
            .DisableAntiforgery() // no cookies to protect; CORS decides which site may read the answer
            .RequireRateLimiting(VisitorPolicy)
            // Bigger uploads are cut off early; smaller ones are kept in memory (ASP.NET would spool them to a temp file).
            .WithMetadata(new RequestSizeLimitAttribute(MaxBody))
            .WithFormOptions(memoryBufferThreshold: (int)MaxBody, multipartBodyLengthLimit: MaxBody);

        // JSON is read from the request stream, never spooled to a temp file (only forms are).
        app.MapPost(AskPath, Ask)
            .RequireRateLimiting(QuestionPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxAskBody));

        return app;
    }

    private static int? OnOrNull(int perHour) => perHour > 0 ? perHour : null;

    /// <summary>
    /// POST /api/ask: the real analyst (the 8B), over only the receipts in the request, held in memory for this
    /// question. Waits in the photo line for the GPU. Logs counts, never the question, SQL, merchants or answer.
    /// </summary>
    private static async Task<IResult> Ask(
        LiveAskRequest request,
        AnalystService analyst,
        ReadGate gate,
        IOptions<LiveDemoOptions> options,
        TimeProvider time,
        ILoggerFactory logs,
        HttpContext http,
        CancellationToken ct)
    {
        var (input, errors) = request.Check(Manila.Today(time));
        if (input is null)
            return Results.ValidationProblem(errors);

        var (turn, refused) = await gate.WaitTurnAsync(ReadGate.Work.Question, ct);
        if (refused is ReadGate.Refusal.Busy)
            return Results.Problem(Busy, statusCode: StatusCodes.Status503ServiceUnavailable);
        if (refused is ReadGate.Refusal.BudgetUsed)
            return Results.Problem(QuestionBudgetUsed, statusCode: StatusCodes.Status429TooManyRequests);

        using var _ = turn;
        var log = logs.CreateLogger("LiveDemo");
        var visitor = Visitor(http);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.Value.AskTimeout);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var answer = await analyst.AskAsync(input.Question, () => AnalystConnection.FromReceipts(input.Receipts),
                timeout.Token, input.Today);
            log.LogInformation("Answered a question for visitor {Visitor} over {Count} receipts in {Seconds}s ({Attempts} attempts, refused {Refused}, failed {Failed}); {Left} of {Budget} questions left",
                visitor, input.Receipts.Count, Math.Round(stopwatch.Elapsed.TotalSeconds, 2), answer.Attempts,
                answer.Refused, answer.Failed, gate.Left(ReadGate.Work.Question), options.Value.QuestionBudget);
            return Results.Ok(AskResponse.From(answer));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Gave up on a question for visitor {Visitor} after {Seconds}s", visitor, Math.Round(stopwatch.Elapsed.TotalSeconds));
            return Results.Problem(AnswerTooSlow, statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (OperationCanceledException)
        {
            return Results.Empty; // the visitor went away; nobody is waiting for the answer
        }
    }

    private static async Task<IResult> Extract(
        IFormFile file,
        [FromForm] string? hints,
        IReceiptExtractor extractor,
        ReadGate gate,
        IOptions<LiveDemoOptions> options,
        ILoggerFactory logs,
        HttpContext http,
        CancellationToken ct)
    {
        if (file.Length is 0 or > UploadRules.MaxBytes)
            return Invalid($"File must be between 1 byte and {UploadRules.MaxBytes / 1024 / 1024} MB.");
        if (!UploadRules.AllowedFiles.ContainsKey(Path.GetExtension(file.FileName)))
            return Invalid("Only JPG and PNG photos can be read.");
        if (!await UploadRules.LooksLikeImageAsync(file, ct))
            return Invalid("That file isn't a valid JPG or PNG image.");

        Corrections? corrections = null;
        if (!string.IsNullOrEmpty(hints))
        {
            var (valid, errors) = ParseHints(hints);
            if (valid is null)
                return Results.ValidationProblem(errors);
            corrections = valid;
        }

        // In memory only: the photo is never written anywhere, and it's gone when this request ends.
        var image = new byte[file.Length];
        await using (var stream = file.OpenReadStream())
            await stream.ReadExactlyAsync(image, ct);

        var (turn, refused) = await gate.WaitTurnAsync(ReadGate.Work.Photo, ct);
        if (refused is ReadGate.Refusal.Busy)
            return Results.Problem(Busy, statusCode: StatusCodes.Status503ServiceUnavailable);
        if (refused is ReadGate.Refusal.BudgetUsed)
            return Results.Problem(BudgetUsed, statusCode: StatusCodes.Status429TooManyRequests);

        using var _ = turn;
        var log = logs.CreateLogger("LiveDemo");
        var visitor = Visitor(http);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.Value.ReadTimeout);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var locked = corrections?.Locked.ToHashSet() ?? [];
            var fieldHints = corrections is null ? [] : UserHints.Describe(corrections.Fields, corrections.Category, locked);
            var result = await extractor.ExtractAsync(image, fieldHints, timeout.Token);
            var seconds = Math.Round(stopwatch.Elapsed.TotalSeconds, 2);
            // How many fields were kept, never their values.
            log.LogInformation("Read a {Kb} KB photo for visitor {Visitor} in {Seconds}s ({Kept} fields kept); {Left} of {Budget} reads left",
                image.Length / 1024, visitor, seconds, locked.Count, gate.Left(ReadGate.Work.Photo), options.Value.Budget);
            var confidence = ConfidenceGate.WithLocked(result.Confidence ?? Confidence.None, locked);
            return corrections is null
                ? Results.Ok(new LiveReading(result.Fields, result.Category, seconds, confidence))
                : Results.Ok(new LiveReading(
                    UserHints.Keep(result.Fields, corrections.Fields, locked),
                    locked.Contains(UserHints.Category) ? corrections.Category : result.Category,
                    seconds,
                    confidence));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Gave up on a photo for visitor {Visitor} after {Seconds}s", visitor, Math.Round(stopwatch.Elapsed.TotalSeconds));
            return Results.Problem(TooSlow, statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (ExtractionException ex)
        {
            // The real reason names local addresses and setup steps: it's for my log, not for visitors.
            log.LogWarning("Couldn't read a photo for visitor {Visitor}: {Error}", visitor, ex.Message);
            return Results.Problem(CouldntRead, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static (Corrections? Valid, Dictionary<string, string[]> Errors) ParseHints(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize<ReextractRequest>(json, JsonSerializerOptions.Web) is { } request)
                return request.Check();
        }
        catch (JsonException)
        {
            // falls through to the message below
        }
        return (null, new() { ["hints"] = ["The corrected fields couldn't be read; try again."] });
    }

    private static IResult Invalid(string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = [message] });

    private static string Visitor(HttpContext http) =>
        http.Connection.RemoteIpAddress is { } ip
            ? Convert.ToHexString(HMACSHA256.HashData(Salt, ip.GetAddressBytes()))[..6]
            : "unknown";
}
