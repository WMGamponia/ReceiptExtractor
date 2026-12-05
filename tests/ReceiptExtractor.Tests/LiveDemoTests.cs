using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.Analyst;
using ReceiptExtractor.Api.Data;
using ReceiptExtractor.Api.Endpoints;
using ReceiptExtractor.Api.Extraction;
using ReceiptExtractor.Api.LiveDemo;
using ReceiptExtractor.Api.Validation;
using static ReceiptExtractor.Tests.ScriptedGateway;

namespace ReceiptExtractor.Tests;

/// <summary>The live demo's service, started in memory with a fake model. See docs/superpowers/specs/2026-09-28-live-demo-design.md.</summary>
public sealed partial class LiveDemoTests : IAsyncLifetime
{
    private const string DemoSite = "https://receipt-tracker-demo.pages.dev";
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

    private readonly string _root = Directory.CreateTempSubdirectory("live-demo-").FullName;
    private readonly FakeExtractor _extractor = new();
    private WebApplication? _app;
    private HttpClient _http = null!;

    /// <summary>The analyst's model for questions (none: the real gateway, which has no Ollama to reach in tests).</summary>
    private ILlmGateway? _gateway;

    /// <summary>More test services, e.g. a stubbed "analyst" HttpClient or a capturing logger.</summary>
    private Action<WebApplicationBuilder>? _configure;

    private const string FoodSql = "SELECT round(sum(total_php),2) AS total FROM v_receipts WHERE category = 'Food'";
    private const string Question = "How much did I spend on food?";

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _extractor.Release();
        if (_app is not null) await _app.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private async Task Start(params string[] settings)
    {
        _app = LiveDemoApp.Build(["--LiveDemo:Enabled=true", .. settings], _root, b =>
        {
            b.WebHost.UseTestServer();
            b.Services.AddSingleton<IReceiptExtractor>(_extractor);
            if (_gateway is not null)
                b.Services.AddSingleton(_gateway);
            _configure?.Invoke(b);
        });
        await _app.StartAsync();

        // Requests arrive from Tailscale on this PC (loopback), with the visitor's address in X-Forwarded-For.
        _http = new HttpClient(_app.GetTestServer().CreateHandler(c => c.Connection.RemoteIpAddress = IPAddress.Loopback))
        {
            BaseAddress = new Uri("http://localhost"),
        };
    }

    private Task<HttpResponseMessage> Send(
        string fileName = "receipt.jpg", byte[]? bytes = null, string visitor = "203.0.113.7", HttpContent? content = null,
        string? hints = null)
    {
        var photo = content ?? new ByteArrayContent(bytes ?? Jpeg);
        photo.Headers.ContentType = new("image/jpeg");
        var form = new MultipartFormDataContent { { photo, "file", fileName } };
        if (hints is not null)
            form.Add(new StringContent(hints), "hints");
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/extract") { Content = form };
        request.Headers.Add("X-Forwarded-For", visitor);
        request.Headers.Add("Origin", DemoSite);
        return _http.SendAsync(request);
    }

    private Task<HttpResponseMessage> Ask(string question = Question, object[]? receipts = null,
        string visitor = "203.0.113.7", DateOnly? today = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/ask")
        {
            Content = JsonContent.Create(new { question, today, receipts = receipts ?? FoodReceipts }),
        };
        request.Headers.Add("X-Forwarded-For", visitor);
        request.Headers.Add("Origin", DemoSite);
        return _http.SendAsync(request);
    }

    /// <summary>A receipt as the demo site posts it (the JSON names of <see cref="LiveAskReceipt"/>).</summary>
    private static object Posted(string id, string status = "Confirmed", string? merchant = "Bayanihan Bakery",
        decimal? total = 120.50m, string? category = "Food", string? date = "2026-12-01") =>
        new { id, status, merchant, date, total, vatAmount = (decimal?)null, vatableSales = (decimal?)null,
              vatExemptSales = (decimal?)null, discount = (decimal?)null, serviceCharge = (decimal?)null, category };

    private static readonly object[] FoodReceipts =
    [
        Posted("a1", merchant: "Bayanihan Bakery", total: 120.50m),
        Posted("a2", merchant: "Kalye Grill", total: 79.50m),
        Posted("a3", status: "NeedsReview", merchant: null, total: null, category: null, date: null),
    ];

    /// <summary>The model's replies for one answered question over <see cref="FoodReceipts"/>.</summary>
    private static string[] FoodAnswer => [Sql(FoodSql, "Total spent on food."), Answer("You spent ₱200.00 on food.")];

    private static async Task<string?> Detail(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString();

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition());
    }

    [Fact]
    public void Starts_only_when_asked()
    {
        Assert.True(LiveDemoApp.IsRequested(["--LiveDemo:Enabled=true"]));
        Assert.False(LiveDemoApp.IsRequested([]));
    }

    [Fact]
    public async Task Says_which_model_is_reading()
    {
        await Start();

        var status = await _http.GetFromJsonAsync<JsonElement>("/api/live");

        Assert.Equal("qwen3-vl:8b-instruct", status.GetProperty("model").GetString());
        Assert.Equal(20, status.GetProperty("perVisitorPerHour").GetInt32());
    }

    [Fact]
    public async Task Says_the_question_limit()
    {
        await Start();

        var status = await _http.GetFromJsonAsync<JsonElement>("/api/live");

        Assert.Equal(10, status.GetProperty("questionsPerVisitorPerHour").GetInt32());
    }

    [Fact]
    public async Task Says_no_question_limit_when_it_is_off()
    {
        await Start("--LiveDemo:QuestionsPerVisitorPerHour=0");

        var status = await _http.GetFromJsonAsync<JsonElement>("/api/live");

        Assert.Equal(JsonValueKind.Null, status.GetProperty("questionsPerVisitorPerHour").ValueKind);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/api/receipts")]
    [InlineData("/api/receipts/export.csv")]
    [InlineData("/api/summary")]
    [InlineData("/api/analyst/usage")]
    public async Task Nothing_else_is_there(string path)
    {
        await Start();

        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task Analyst_ask_is_not_there()
    {
        await Start();

        var response = await _http.PostAsync("/api/analyst/ask",
            new StringContent("{\"question\":\"How much did I spend?\"}", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("receipt.jpg")]
    [InlineData("IMG_0001.JPG")]
    [InlineData("scan.jpeg")]
    public async Task Reads_a_photo_and_returns_the_fields(string fileName)
    {
        await Start();

        var response = await Send(fileName);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reading = await response.Content.ReadFromJsonAsync<JsonElement>();
        var fields = reading.GetProperty("fields");
        Assert.Equal("Bayanihan Supermarket", fields.GetProperty("merchant").GetString());
        Assert.Equal("2026-09-01", fields.GetProperty("date").GetString());
        Assert.Equal(1124.46m, fields.GetProperty("total").GetDecimal());
        Assert.Equal(120.48m, fields.GetProperty("vatAmount").GetDecimal());
        Assert.Equal("Groceries", reading.GetProperty("category").GetString());
        Assert.True(reading.GetProperty("extractionSeconds").GetDouble() >= 0);
        Assert.Equal(Jpeg, Assert.Single(_extractor.Images));
    }

    [Fact]
    public async Task Re_extract_tells_the_model_the_corrected_fields_and_keeps_them()
    {
        await Start();
        const string hints = """
            {"fields": {"merchant": "Wrong Name", "date": "2026-09-02", "total": 1200, "vatAmount": null, "vatableSales": null,
                        "vatExemptSales": null, "discount": null, "category": "health"},
             "locked": ["total", "category"]}
            """;

        var response = await Send(hints: hints);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reading = await response.Content.ReadFromJsonAsync<JsonElement>();
        var fields = reading.GetProperty("fields");
        Assert.Equal(1200m, fields.GetProperty("total").GetDecimal()); // kept
        Assert.Equal("Health", reading.GetProperty("category").GetString());
        Assert.Equal("Bayanihan Supermarket", fields.GetProperty("merchant").GetString()); // not locked: the model's
        Assert.Equal("2026-09-01", fields.GetProperty("date").GetString());
        Assert.Equal([new FieldHint("total", "1200.00"), new FieldHint("category", "Health")], Assert.Single(_extractor.Hints));
    }

    [Fact]
    public async Task Returns_the_confidence_score()
    {
        await Start();

        var reading = await (await Send()).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(0.62, reading.GetProperty("confidence").GetProperty("overall").GetDouble());
        Assert.Equal(0.62, reading.GetProperty("confidence").GetProperty("fields").GetProperty("total").GetDouble());
    }

    [Fact]
    public async Task Fields_the_visitor_kept_count_as_sure()
    {
        await Start();
        const string hints = """{"fields": {"total": 1200}, "locked": ["total"]}""";

        var reading = await (await Send(hints: hints)).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(0.99, reading.GetProperty("confidence").GetProperty("overall").GetDouble());
        Assert.Equal(1.0, reading.GetProperty("confidence").GetProperty("fields").GetProperty("total").GetDouble());
    }

    [Theory]
    [InlineData("""{"fields": {"total": 5}, "locked": ["tip"]}""", "locked")]
    [InlineData("""{"fields": {"total": 0}, "locked": ["total"]}""", "total")]
    [InlineData("""{"fields": {}, "locked": []}""", "locked")]
    [InlineData("not json", "hints")]
    public async Task Rejects_corrections_the_app_would_reject(string hints, string field)
    {
        await Start();

        var response = await Send(hints: hints);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _));
        Assert.Empty(_extractor.Images);
    }

    [Theory]
    [InlineData("receipt.jpg", new byte[] { 0x68, 0x69 }, "That file isn't a valid JPG or PNG image.")]
    [InlineData("receipt.pdf", new byte[] { 0x25, 0x50, 0x44, 0x46 }, "Only JPG and PNG photos can be read.")]
    public async Task Rejects_what_isnt_a_photo(string fileName, byte[] bytes, string message)
    {
        await Start();

        var response = await Send(fileName, bytes);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(message, problem.GetProperty("errors").GetProperty("file")[0].GetString());
        Assert.Empty(_extractor.Images);
    }

    [Fact]
    public async Task Rejects_a_photo_over_15_MB()
    {
        await Start();
        var bytes = new byte[15 * 1024 * 1024 + 1];
        Jpeg.CopyTo(bytes, 0);

        Assert.Equal(HttpStatusCode.BadRequest, (await Send(bytes: bytes)).StatusCode);
        Assert.Empty(_extractor.Images);
    }

    [Fact]
    public async Task Tells_visitors_a_plain_reason_when_the_model_fails()
    {
        await Start();
        _extractor.Throw = new ExtractionException(
            "Can't reach Ollama at http://localhost:11434. Start Ollama (with Docker: docker compose --profile ai up), then use Try again.");

        var response = await Send();

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(LiveDemoEndpoints.CouldntRead, body);
        Assert.DoesNotContain("11434", body);
    }

    [Fact]
    public async Task Gives_up_on_a_slow_read()
    {
        await Start("--LiveDemo:ReadTimeout=00:00:00.2");
        _extractor.Hold();

        var response = await Send();

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal(LiveDemoEndpoints.TooSlow, await Detail(response));
    }

    [Fact]
    public async Task Only_the_demo_site_may_read_the_answers()
    {
        await Start();

        var fromDemo = await Send();
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/live");
        request.Headers.Add("Origin", "https://someone-else.example");
        var fromElsewhere = await _http.SendAsync(request);

        Assert.Equal(DemoSite, fromDemo.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.False(fromElsewhere.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Each_visitor_gets_their_own_hourly_limit()
    {
        await Start("--LiveDemo:PerVisitorPerHour=2");

        Assert.Equal(HttpStatusCode.OK, (await Send(visitor: "203.0.113.7")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(visitor: "203.0.113.7")).StatusCode);
        var third = await Send(visitor: "203.0.113.7");
        var someoneElse = await Send(visitor: "198.51.100.9");

        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Equal(LiveDemoEndpoints.OverLimit(2), await Detail(third));
        Assert.Equal(DemoSite, third.Headers.GetValues("Access-Control-Allow-Origin").Single()); // the site can show why
        Assert.Equal(HttpStatusCode.OK, someoneElse.StatusCode);
    }

    [Fact]
    public async Task Stops_reading_when_the_budget_is_used()
    {
        await Start("--LiveDemo:Budget=1");

        Assert.Equal(HttpStatusCode.OK, (await Send()).StatusCode);
        var second = await Send(visitor: "198.51.100.9");

        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal(LiveDemoEndpoints.BudgetUsed, await Detail(second));
    }

    [Fact]
    public async Task Says_busy_when_too_many_are_waiting()
    {
        await Start("--LiveDemo:MaxWaiting=1");
        _extractor.Hold();
        var gate = _app!.Services.GetRequiredService<ReadGate>();

        var reading = Send(visitor: "203.0.113.1");
        var waiting = Send(visitor: "203.0.113.2");
        await WaitFor(() => gate.InLine == 2);
        var third = await Send(visitor: "203.0.113.3");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, third.StatusCode);
        Assert.Equal(LiveDemoEndpoints.Busy, await Detail(third));
        _extractor.Release();
        Assert.Equal(HttpStatusCode.OK, (await reading).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await waiting).StatusCode);
    }

    [Fact]
    public async Task Keeps_nothing()
    {
        await Start();

        (await Send()).EnsureSuccessStatusCode();
        var status = await _http.GetAsync("/api/live");

        Assert.Null(_app!.Services.GetService<AppDbContext>());
        Assert.Null(_app.Services.GetService<LlmCallLog>()); // analyst.db would be a file
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories));
        Assert.True(status.Headers.CacheControl!.NoStore);
    }

    [Fact]
    public async Task Never_writes_the_photo_to_disk()
    {
        await Start();
        _extractor.Hold();
        var photo = new byte[200_003]; // a phone photo is far over the 64 KB ASP.NET keeps in memory by default
        Jpeg.CopyTo(photo, 0);
        var temp = Environment.GetEnvironmentVariable("ASPNETCORE_TEMP") is { Length: > 0 } dir ? dir : Path.GetTempPath();
        string[] Spooled() => Directory.GetFiles(temp, "ASPNETCORE_*.tmp"); // (their size reads 0 while open)
        var before = Spooled();

        var reading = Send(bytes: photo);
        await WaitFor(() => _extractor.Images.Count == 1); // uploaded, and now with the model
        var onDisk = Spooled().Except(before).Any();
        _extractor.Release();

        Assert.Equal(HttpStatusCode.OK, (await reading).StatusCode);
        Assert.False(onDisk);
    }

    [Fact]
    public async Task Stops_taking_in_a_body_far_over_the_limit()
    {
        await Start();
        var huge = new CountedPhoto(Jpeg, 40 * 1024 * 1024);

        var response = await Send(content: huge);

        Assert.False(response.IsSuccessStatusCode);
        Assert.InRange(huge.Sent, 0, UploadRules.MaxBytes + 2 * 1024 * 1024); // not all 40 MB
        Assert.Empty(_extractor.Images);
    }

    [Fact]
    public async Task Says_busy_before_taking_a_photo_when_too_many_are_sending()
    {
        await Start("--LiveDemo:MaxWaiting=1"); // one read, one waiting, one more on its way at most
        var slow = Enumerable.Range(1, 3).Select(_ => new SlowPhoto(Jpeg)).ToList();
        var sending = slow.Select((p, i) => Send(content: p, visitor: $"203.0.113.{i + 1}")).ToList();
        try
        {
            await Task.WhenAll(slow.Select(p => p.Started)).WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);

            var another = await Send(visitor: "203.0.113.9");

            Assert.Equal(HttpStatusCode.ServiceUnavailable, another.StatusCode);
            Assert.Equal(LiveDemoEndpoints.Busy, await Detail(another));
        }
        finally
        {
            slow.ForEach(p => p.Finish());
            await Task.WhenAll(sending);
        }
    }

    [Fact]
    public async Task Stops_itself_after_StopAfter()
    {
        await Start("--LiveDemo:StopAfter=00:00:00.2");

        await WaitFor(() => _app!.Lifetime.ApplicationStopping.IsCancellationRequested);
    }

    [Fact]
    public async Task Answers_a_question_over_the_posted_receipts()
    {
        var gateway = new ScriptedGateway(FoodAnswer);
        _gateway = gateway;
        await Start();
        var today = Manila.Today(TimeProvider.System).AddDays(-1); // a visitor west of Manila, still on yesterday

        var response = await Ask(today: today);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(DemoSite, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        var answer = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("₱200.00", answer.GetProperty("answer").GetString());
        Assert.Equal(FoodSql, answer.GetProperty("sql").GetString());
        Assert.Equal(1, answer.GetProperty("unconfirmedCount").GetInt32());
        Assert.Equal(["local"], gateway.Requests.Select(r => r.Tier).Distinct()); // the 8B alone
        Assert.Contains($"\"today\":\"{today:yyyy-MM-dd}\"", gateway.Requests[0].Messages[1].Content.Replace(" ", ""));
    }

    [Fact]
    public async Task Answers_carry_the_receipts()
    {
        _gateway = new ScriptedGateway(FoodAnswer);
        await Start();

        var answer = await (await Ask()).Content.ReadFromJsonAsync<JsonElement>();

        var receipts = answer.GetProperty("receipts");
        Assert.Equal("₱200.00", receipts.GetProperty("sum").GetString());
        Assert.Equal(receipts.GetProperty("count").GetInt32(), receipts.GetProperty("items").GetArrayLength());
    }

    public static TheoryData<string, object[], string, string> BadQuestions => new()
    {
        { Question, [Posted("a1", total: 0)], "receipts", "Total is required and must be more than zero." },
        { Question, [Posted("a1", status: "Deleted")], "receipts", LiveAsk.BadStatus },
        { Question, [Posted("a1", merchant: new string('m', 201))], "receipts", LiveAsk.LongMerchant },
        { Question, Enumerable.Range(0, 501).Select(i => Posted($"r{i}")).ToArray(), "receipts", "At most 500 receipts at a time." },
        { new string('?', 501), [], "question", "Ask a question of up to 500 characters." },
    };

    [Theory]
    [MemberData(nameof(BadQuestions))]
    public async Task Rejects_receipts_the_app_would_reject(string question, object[] receipts, string field, string message)
    {
        var gateway = new ScriptedGateway(FoodAnswer);
        _gateway = gateway;
        await Start();

        var response = await Ask(question, receipts);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(message, problem.GetProperty("errors").GetProperty(field)[0].GetString());
        Assert.Empty(gateway.Requests);
    }

    [Fact]
    public async Task Questions_have_their_own_hourly_limit()
    {
        _gateway = new ScriptedGateway([.. FoodAnswer, .. FoodAnswer]);
        await Start("--LiveDemo:QuestionsPerVisitorPerHour=1");

        Assert.Equal(HttpStatusCode.OK, (await Ask(visitor: "203.0.113.7")).StatusCode);
        var second = await Ask(visitor: "203.0.113.7");
        var photo = await Send(visitor: "203.0.113.7");
        var someoneElse = await Ask(visitor: "198.51.100.9");

        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal(LiveDemoEndpoints.QuestionLimit(1), await Detail(second));
        Assert.Equal("You've reached the demo's limit of 1 questions an hour; try again later.", LiveDemoEndpoints.QuestionLimit(1));
        Assert.Equal(DemoSite, second.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal(HttpStatusCode.OK, photo.StatusCode);
        Assert.Equal(HttpStatusCode.OK, someoneElse.StatusCode);
    }

    [Fact]
    public async Task Photo_limit_keeps_its_own_message()
    {
        _gateway = new ScriptedGateway(FoodAnswer);
        await Start("--LiveDemo:PerVisitorPerHour=1");

        Assert.Equal(HttpStatusCode.OK, (await Send()).StatusCode);
        var second = await Send();
        var question = await Ask();

        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal(LiveDemoEndpoints.OverLimit(1), await Detail(second));
        Assert.Equal(HttpStatusCode.OK, question.StatusCode); // questions are counted apart
    }

    [Fact]
    public async Task Stops_answering_when_the_question_budget_is_used()
    {
        _gateway = new ScriptedGateway([.. FoodAnswer, .. FoodAnswer]);
        await Start("--LiveDemo:QuestionBudget=1");

        Assert.Equal(HttpStatusCode.OK, (await Ask()).StatusCode);
        var second = await Ask(visitor: "198.51.100.9");
        var photo = await Send(visitor: "198.51.100.9");

        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal(LiveDemoEndpoints.QuestionBudgetUsed, await Detail(second));
        Assert.Equal("The live demo has answered all it will for now; the example questions still work.",
            LiveDemoEndpoints.QuestionBudgetUsed);
        Assert.Equal(HttpStatusCode.OK, photo.StatusCode); // photos have their own budget
    }

    [Fact]
    public async Task Waits_for_a_photo_being_read()
    {
        var gateway = new ScriptedGateway(FoodAnswer);
        _gateway = gateway;
        await Start();
        _extractor.Hold();
        var gate = _app!.Services.GetRequiredService<ReadGate>();

        var reading = Send(visitor: "203.0.113.1");
        await WaitFor(() => _extractor.Images.Count == 1);
        var asking = Ask(visitor: "203.0.113.2");
        await WaitFor(() => gate.InLine == 2);
        await Task.Delay(100);

        Assert.False(asking.IsCompleted);
        Assert.Empty(gateway.Requests); // the model isn't asked while the GPU reads the photo
        _extractor.Release();
        Assert.Equal(HttpStatusCode.OK, (await reading).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await asking).StatusCode);
    }

    [Fact]
    public async Task Says_busy_when_the_line_is_full()
    {
        var gateway = new ScriptedGateway(FoodAnswer);
        _gateway = gateway;
        await Start("--LiveDemo:MaxWaiting=0");
        _extractor.Hold();

        var reading = Send(visitor: "203.0.113.1");
        await WaitFor(() => _extractor.Images.Count == 1);
        var asked = await Ask(visitor: "203.0.113.2");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, asked.StatusCode);
        Assert.Equal(LiveDemoEndpoints.Busy, await Detail(asked));
        Assert.Empty(gateway.Requests);
        _extractor.Release();
        Assert.Equal(HttpStatusCode.OK, (await reading).StatusCode);
    }

    [Fact]
    public async Task Gives_up_on_a_slow_answer()
    {
        var gateway = new HeldGateway();
        _gateway = gateway;
        await Start("--LiveDemo:AskTimeout=00:00:01");

        var response = await Ask();

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal("Answering took too long; try again.", await Detail(response));
        Assert.Equal(1, gateway.Calls);
        Assert.Equal(0, _app!.Services.GetRequiredService<ReadGate>().InLine); // the GPU is free again
    }

    [Fact]
    public async Task Preflight_allows_json_from_the_demo_site()
    {
        await Start();
        var request = new HttpRequestMessage(HttpMethod.Options, "/api/ask");
        request.Headers.Add("Origin", DemoSite);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "content-type");

        var response = await _http.SendAsync(request);

        Assert.Equal(DemoSite, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("content-type", response.Headers.GetValues("Access-Control-Allow-Headers").Single(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_question_keeps_nothing()
    {
        UseStubbedModel(FoodAnswer);
        await Start();
        var temp = Environment.GetEnvironmentVariable("ASPNETCORE_TEMP") is { Length: > 0 } dir ? dir : Path.GetTempPath();
        string[] TempFiles() =>
        [
            .. Directory.GetFiles(temp, "ASPNETCORE_*.tmp"), .. Directory.GetFiles(temp, "*.db"),
            .. Directory.GetFiles(temp, "etilqs_*"), // SQLite's own temp files
        ];
        var before = TempFiles();

        var response = await Ask();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("₱200.00", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("answer").GetString());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories));
        Assert.Empty(TempFiles().Except(before));
        Assert.Null(_app!.Services.GetService<ReceiptsDatabase>());
        Assert.Null(_app.Services.GetService<AppDbContext>());
        Assert.Null(_app.Services.GetService<LlmCallLog>());
        Assert.Null(_app.Services.GetService<AnalystCache>());
        Assert.IsType<LlmGateway>(_app.Services.GetRequiredService<ILlmGateway>()); // the real one, stubbed only at HTTP
    }

    [Fact]
    public async Task A_question_loads_the_model_the_way_a_photo_does()
    {
        // Ollama reloads a model asked for with another context size (~10 s per switch); /v1 can't send one.
        var http = UseStubbedModel(FoodAnswer);
        await Start();

        (await Ask()).EnsureSuccessStatusCode();

        var ollama = _app!.Services.GetRequiredService<IOptions<OllamaOptions>>().Value;
        Assert.Equal(2, http.Requests.Count); // the SQL, then the answer sentence
        Assert.All(http.Requests, request =>
        {
            Assert.Equal(ollama.BaseUrl.TrimEnd('/') + "/api/chat", request.Url.ToString());
            var body = JsonDocument.Parse(request.Body).RootElement;
            Assert.Equal(ollama.Model, body.GetProperty("model").GetString());
            Assert.Equal(ollama.ContextLength, body.GetProperty("options").GetProperty("num_ctx").GetInt32());
            Assert.Equal(ollama.KeepAlive, body.GetProperty("keep_alive").GetString());
        });
    }

    [Fact]
    public async Task Logs_no_question_text()
    {
        UseStubbedModel(FoodAnswer);
        var logs = new CapturingLogs();
        _configure += b => b.Logging.AddProvider(logs);
        await Start();

        (await Ask(question: "How much did I spend at Kalye Grill on food?")).EnsureSuccessStatusCode();

        var line = Assert.Single(logs.Entries, e => e.Message.StartsWith("Answered a question"));
        Assert.Matches("^[0-9A-F]{6}$", line.Values["Visitor"]?.ToString());
        Assert.Equal(3, line.Values["Count"]);
        Assert.Contains("over 3 receipts", line.Message);
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains("Kalye", StringComparison.OrdinalIgnoreCase)
            || e.Message.Contains("Bayanihan", StringComparison.OrdinalIgnoreCase)
            || e.Message.Contains("spend", StringComparison.OrdinalIgnoreCase)
            || e.Message.Contains("SELECT", StringComparison.OrdinalIgnoreCase)
            || e.Message.Contains("₱", StringComparison.Ordinal)
            || e.Message.Contains("203.0.113.7", StringComparison.Ordinal));
    }

    /// <summary>The real analyst gateway, with Ollama's HTTP replies scripted.</summary>
    private ScriptedHttp UseStubbedModel(params string[] replies)
    {
        var handler = new ScriptedHttp(replies);
        _configure += b => b.Services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(handler));
        return handler;
    }

    private sealed class ScriptedHttp(string[] replies) : HttpMessageHandler
    {
        private int _next;

        /// <summary>Each request's URL and body.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<(Uri Url, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Enqueue((request.RequestUri!, await request.Content!.ReadAsStringAsync(ct)));
            var content = replies[Interlocked.Increment(ref _next) - 1];
            var body = JsonSerializer.Serialize(new
            {
                message = new { role = "assistant", content }, // Ollama's own /api/chat answer
                prompt_eval_count = 100,
                eval_count = 10,
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed record LogEntry(string Message, IReadOnlyDictionary<string, object?> Values);

    /// <summary>Every log line the app writes, with its structured values.</summary>
    private sealed class CapturingLogs : ILoggerProvider
    {
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get { lock (_entries) return [.. _entries]; }
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose() { }

        private sealed class Logger(CapturingLogs owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? pairs.ToDictionary(p => p.Key, p => p.Value)
                    : new Dictionary<string, object?>();
                lock (owner._entries)
                    owner._entries.Add(new LogEntry(formatter(state, exception) + " " + exception, values));
            }
        }
    }

    /// <summary>A photo of <c>length</c> bytes, sent in chunks, counting how many the service took.</summary>
    private sealed class CountedPhoto(byte[] start, long length) : HttpContent
    {
        public long Sent { get; private set; }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var chunk = new byte[64 * 1024];
            start.CopyTo(chunk, 0);
            try
            {
                while (Sent < length)
                {
                    await stream.WriteAsync(chunk);
                    Sent += chunk.Length;
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // the service stopped reading
            }
        }

        protected override bool TryComputeLength(out long length_)
        {
            length_ = length;
            return true;
        }
    }

    /// <summary>A photo on a slow connection: the first bytes, then the rest once <see cref="Finish"/> is called.</summary>
    private sealed class SlowPhoto : HttpContent
    {
        private readonly byte[] _bytes;
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SlowPhoto(byte[] bytes)
        {
            _bytes = bytes;
            Headers.ContentType = new("image/jpeg");
        }

        public Task Started => _started.Task;

        public void Finish() => _finish.TrySetResult();

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(_bytes.AsMemory(0, 3));
            await stream.FlushAsync();
            _started.TrySetResult();
            await _finish.Task;
            await stream.WriteAsync(_bytes.AsMemory(3));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }
    }

    /// <summary>Answers like the model would, optionally holding reads until <see cref="Release"/>.</summary>
    private sealed class FakeExtractor : IReceiptExtractor
    {
        private TaskCompletionSource _held = Open();

        public List<byte[]> Images { get; } = [];
        public List<IReadOnlyList<FieldHint>> Hints { get; } = [];
        public Exception? Throw { get; set; }

        public ExtractionResult Result { get; } = new(
            new ReceiptFields("Bayanihan Supermarket", new DateOnly(2026, 9, 1), 1124.46m, 120.48m, 1003.98m),
            "Groceries",
            "{}",
            new Confidence(0.62, new Dictionary<string, double> { ["date"] = 0.99, ["total"] = 0.62 }));

        public void Hold() => _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _held.TrySetResult();

        public async Task<ExtractionResult> ExtractAsync(byte[] image, IReadOnlyList<FieldHint> hints, CancellationToken ct)
        {
            lock (Images)
            {
                Images.Add(image);
                Hints.Add(hints);
            }
            await _held.Task.WaitAsync(ct);
            return Throw is null ? Result : throw Throw;
        }

        public Task<ExtractionResult> ExtractAsync(string imagePath, IReadOnlyList<FieldHint> hints, CancellationToken ct) =>
            throw new NotSupportedException("The live demo never reads from a file.");

        private static TaskCompletionSource Open()
        {
            var open = new TaskCompletionSource();
            open.SetResult();
            return open;
        }
    }
}
