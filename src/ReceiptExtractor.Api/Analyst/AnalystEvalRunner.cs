using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ReceiptExtractor.Api.Extraction;

namespace ReceiptExtractor.Api.Analyst;

/// <summary>
/// <c>--AnalystEval:Enabled=true</c>: the analyst without a web server, for <c>python -m eval.analyst.run</c>. Reads
/// one <c>{"id","question"}</c> JSON line per case on stdin and writes one result line per case on stdout. Today is
/// pinned (<c>AnalystEval:Today</c>, noon in Manila) so the eval's gold dates hold; the database is only read.
/// </summary>
public static class AnalystEvalRunner
{
    private static readonly JsonWriterOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static bool IsRequested(string[] args) =>
        new ConfigurationBuilder().AddEnvironmentVariables().AddCommandLine(args).Build().GetValue<bool>("AnalystEval:Enabled");

    public static async Task<int> MainAsync(string[] args)
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true)
            .AddEnvironmentVariables()
            .AddCommandLine(args)
            .Build();

        Console.OutputEncoding = new UTF8Encoding(false);
        Console.InputEncoding = new UTF8Encoding(false);

        if (config.GetValue<bool>("AnalystEval:Judge"))
        {
            // Judge mode reads no database: each line carries the data the answer was written from.
            await using var judges = Build(config, DateOnly.FromDateTime(DateTime.Today), ["local"]);
            await RunJudgeAsync(Console.In, Console.Out, judges.GetRequiredService<AnalystJudge>(), CancellationToken.None);
            return 0;
        }

        var database = config["AnalystEval:Database"];
        if (string.IsNullOrWhiteSpace(database) || !File.Exists(database))
            return Usage($"AnalystEval:Database must be an existing receipts database (got '{database}').");
        if (!DateOnly.TryParseExact(config["AnalystEval:Today"], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var today))
            return Usage("AnalystEval:Today must be a date like 2026-11-18.");
        if (RoutingFor(config["AnalystEval:Model"]) is not { } routing)
            return Usage($"AnalystEval:Model must be local, large or routed (got '{config["AnalystEval:Model"]}').");

        await using var provider = Build(config, today, routing);

        await RunAsync(Console.In, Console.Out, provider.GetRequiredService<AnalystService>(), database,
            CancellationToken.None);
        return 0;
    }

    /// <summary>The tiers an eval model name means: local (the 8B), large (the 14B) or routed (8B then 14B).</summary>
    public static string[]? RoutingFor(string? model) => model switch
    {
        null or "local" => ["local"],
        "large" => ["local-large"],
        "routed" => ["local", "local-large"],
        _ => null,
    };

    /// <summary>
    /// The analyst as the eval runs it: today pinned to noon in Manila, no log output, no caches, and exactly these
    /// tiers (set in code: config lists merge by index, so a key could only add to appsettings' list).
    /// </summary>
    public static ServiceProvider Build(IConfiguration config, DateOnly today, IReadOnlyList<string> routing)
    {
        var services = new ServiceCollection();
        services.AddLogging(); // no providers: stdout is the protocol
        services.AddSingleton(config);
        services.AddSingleton<TimeProvider>(new FixedTime(
            new DateTimeOffset(today.ToDateTime(new TimeOnly(12, 0)), Manila.Offset)));
        services.AddOllamaExtractor(config);
        services.AddAnalyst(config, Directory.GetCurrentDirectory());
        // Last, so no setting can turn it back on: a cache hit from an earlier run would hide a prompt regression.
        services.PostConfigure<AnalystOptions>(o =>
        {
            o.Cache.Enabled = false;
            o.Routing = [.. routing];
        });
        return services.BuildServiceProvider();
    }

    /// <summary>One output line per input line (blank lines skipped), flushed as it's written.</summary>
    public static async Task RunAsync(TextReader input, TextWriter output, AnalystService service, string database,
        CancellationToken ct)
    {
        while (await input.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            string? id = null, question = null;
            try
            {
                using var json = JsonDocument.Parse(line);
                id = json.RootElement.GetProperty("id").GetString();
                question = json.RootElement.GetProperty("question").GetString();
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
            {
            }

            var text = id is null || question is null
                ? """{"id":null,"error":"bad input line"}"""
                : Result(id, question, await service.AskAsync(question, database, ct));
            await output.WriteLineAsync(text);
            await output.FlushAsync(ct);
        }
    }

    /// <summary>
    /// <c>--AnalystEval:Judge=true</c>: reads one <c>{"id","question","data","answer"}</c> line per judged case and
    /// writes one <c>{"id","verdict","reason","model","latency_ms"}</c> line each (blank lines skipped).
    /// </summary>
    public static async Task RunJudgeAsync(TextReader input, TextWriter output, AnalystJudge judge, CancellationToken ct)
    {
        while (await input.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            string? id = null, question = null, data = null, answer = null;
            try
            {
                using var json = JsonDocument.Parse(line);
                id = json.RootElement.GetProperty("id").GetString();
                question = json.RootElement.GetProperty("question").GetString();
                data = json.RootElement.GetProperty("data").GetString();
                answer = json.RootElement.GetProperty("answer").GetString();
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
            {
            }

            string text;
            if (id is null || question is null || data is null || answer is null)
                text = """{"id":null,"error":"bad input line"}""";
            else
            {
                var started = Environment.TickCount64;
                var verdict = await judge.JudgeAsync(question, data, answer, ct);
                text = Verdict(id, verdict, (int)(Environment.TickCount64 - started));
            }
            await output.WriteLineAsync(text);
            await output.FlushAsync(ct);
        }
    }

    private static string Verdict(string id, JudgeVerdict verdict, int latencyMs)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, Relaxed))
        {
            json.WriteStartObject();
            json.WriteString("id", id);
            json.WriteString("verdict", verdict.Verdict);
            json.WriteString("reason", verdict.Reason);
            json.WriteString("model", verdict.Model);
            json.WriteNumber("latency_ms", latencyMs);
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>The answer without the lines about uncounted receipts, which the judge can't check against rows.</summary>
    public static string AnswerBody(AnalystAnswer answer)
    {
        var review = AnswerChecks.ReviewLines(answer.UnconfirmedCount, answer.UndatedCount);
        return review.Length > 0 && answer.Answer.EndsWith("\n\n" + review, StringComparison.Ordinal)
            ? answer.Answer[..^(review.Length + 2)]
            : answer.Answer;
    }

    private static string Result(string id, string question, AnalystAnswer answer)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, Relaxed))
        {
            json.WriteStartObject();
            json.WriteString("id", id);
            json.WriteString("question", question);
            json.WriteString("sql", answer.Sql);
            json.WriteBoolean("refused", answer.Refused);
            json.WriteBoolean("failed", answer.Failed);
            json.WriteString("answer", answer.Answer);
            json.WriteString("interpretation", answer.Interpretation);
            json.WriteStartArray("attempts");
            foreach (var attempt in answer.Trace)
            {
                json.WriteStartObject();
                json.WriteString("tier", attempt.Tier);
                json.WriteString("sql", attempt.Sql);
                json.WriteString("verdict", attempt.Verdict);
                json.WriteString("reason", attempt.Reason);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteStartArray("routing");
            foreach (var step in answer.Routing) json.WriteStringValue(step);
            json.WriteEndArray();
            json.WriteNumber("attempt_count", answer.Attempts);
            json.WriteString("model", answer.Model);
            json.WriteNumber("latency_ms", answer.LatencyMs);
            json.WriteNumber("tokens_in", answer.TokensIn);
            json.WriteNumber("tokens_out", answer.TokensOut);
            json.WriteNumber("cost_usd", answer.CostUsd);
            json.WriteString("prompt_version", AnalystResources.PromptVersion);
            json.WriteString("schema_version", AnalystResources.SchemaVersion);
            var body = AnswerBody(answer);
            json.WriteString("answer_body", body);
            json.WriteBoolean("judgeable", !answer.Refused && !answer.Failed && answer.Sql is not null
                && !body.StartsWith(AnswerChecks.NothingFound, StringComparison.Ordinal));
            json.WriteString("data", answer.Sql is null ? null
                : AnswerChecks.RowsJson(answer.Columns, answer.Rows, answer.Truncated));
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static int Usage(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
