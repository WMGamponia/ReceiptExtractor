# AI Analyst M3: LLM Gateway (local 8B), Call Log, Config — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** One `LlmGateway` that every analyst model call goes through: it calls the local 8B over Ollama's
OpenAI-compatible Chat Completions endpoint, turns failures into clear messages, and logs every call (tokens, cost,
latency, success; never the content) to `analyst.db`.

**Architecture:** `ChatCompletionClient` (HTTP only: request shape, response parsing, errors, timeout) under
`LlmGateway` (tier choice, cost, logging) writing to `LlmCallLog` (its own SQLite file, raw Microsoft.Data.Sqlite,
no EF). Config in the existing `Analyst` section. M3 has one tier, `local`; the request already carries a tier name so
M5 adds `local-large` and `cloud` (plus fallback and the SQL and answer caches) without changing callers. Nothing calls the
gateway yet (M4 does); it's registered in the main app only.

**Tech Stack:** .NET 10, `HttpClient` + `System.Text.Json` (no SDK package), Microsoft.Data.Sqlite, xUnit 2.9.

**Spec:** `docs/superpowers/specs/2026-12-03-ai-analyst-design.md` (section 4 "LLM gateway", Constraints, Milestones item 3).

## Global Constraints

- No new packages. OpenAI-compatible Chat Completions over `HttpClient` (`POST {BaseUrl}/chat/completions`);
  extraction keeps its own native Ollama client, untouched.
- Local 8B model name defaults to `Ollama:Model`, base URL to `Ollama:BaseUrl` + `/v1`, so they stay in step.
- All tiers down → "The local model isn't running. Start Ollama and try again." (spec wording, verbatim).
- Call log: table `llm_calls` in `analyst.db` (same data folder as `receipts.db`, separate file, never attached to the
  analyst's connection): timestamp, task (`sql`/`answer`/`judge`), tier, provider, model, tokens in/out, cost,
  latency, cache hit, routing reason, success. **No prompt or answer text** (it contains receipt data).
- Prices per model in config (`Analyst:Prices`); local = 0. Secrets (API keys) only from environment variables or the
  exe's `settings.json`, never committed.
- `LiveDemoApp` never registers the analyst.
- Commits: no Co-Authored-By or Claude attribution (user rule). Build/test with
  `dotnet test --artifacts-path <scratch>` (the user's running API locks `bin/`).

## Rulings made in this plan

- **Temperature 0 for every task.** The SQL step should be repeatable run to run, and the eval diff (M6) is only
  meaningful if it is. Cost if wrong: answers read a little flat; M4 can raise it for `answer` only.
- **Structured output via `response_format: {"type": "json_schema", ...}`** when the caller passes a schema; Ollama's
  OpenAI endpoint supports it. The gateway returns the text; parsing and validating it is M4's job.
- **Timeouts per tier with our own token, not `HttpClient.Timeout`** (set to infinite), so a timeout gives its own
  message instead of a generic `TaskCanceledException`. Local default 120 s (the first call loads the model).
- **A failure to write the call log never fails the call**; it's logged as a warning.
- **Unknown or unconfigured tier** → `ArgumentException` (a programming error, not a user-facing one).
- **`analyst.db` path** = `Analyst:LogPath`, default `analyst.db`, resolved with `DesktopMode.InDataRoot` like
  `receipts.db` (so the exe and Docker keep it in their data folder).

## Review Focus

1. Ollama not running (connection refused) → `LlmUnavailableException` with the spec's exact message, and a failed row
   in the log — Task 1 `Connection_refused_says_start_ollama`, Task 2 `Failed_call_is_logged`.
2. Model not pulled (Ollama answers 404 `model "x" not found`) → message naming `ollama pull <model>` — Task 1
   `Missing_model_says_how_to_pull_it`.
3. A hung model → stops at the tier timeout with "took too long", not after 100 s or never — Task 1
   `Slow_model_times_out`.
4. The call log can't be written (folder missing, file locked) → the completion is still returned — Task 2
   `Log_failure_does_not_fail_the_call`.
5. Receipt text in prompts or answers must never reach `analyst.db` — Task 2 `Log_never_contains_message_text`.

---

### Task 1: Options and the Chat Completions client

**Files:**
- Create: `src/ReceiptExtractor.Api/Analyst/ChatCompletionClient.cs`, `src/ReceiptExtractor.Api/Analyst/LlmTypes.cs`
- Modify: `src/ReceiptExtractor.Api/Analyst/AnalystOptions.cs`
- Test: `tests/ReceiptExtractor.Tests/ChatCompletionClientTests.cs`

**Interfaces:**
- Produces (in `LlmTypes.cs`, namespace `ReceiptExtractor.Api.Analyst`):
  - `enum LlmTask { Sql, Answer, Judge }` (logged lower-case: `sql`, `answer`, `judge`)
  - `sealed record ChatMessage(string Role, string Content)` — roles `system`, `user`, `assistant`
  - `sealed record ChatCompletion(string Content, int TokensIn, int TokensOut)`
  - `sealed class LlmUnavailableException(string message) : Exception(message)` — the provider can't be used
    (not running, model missing, timeout, 5xx). M5's fallback moves on to the next tier on this.
  - `sealed class LlmException(string message) : Exception(message)` — the provider answered but unusably
    (empty choices, null content, unparseable body).
- Produces (in `AnalystOptions.cs`): `sealed class LlmTierOptions { string BaseUrl; string Model; string? ApiKey;
  int TimeoutSeconds = 120; }`; `AnalystOptions` gains `LlmTierOptions Local { get; set; } = new();`,
  `string LogPath { get; set; } = "analyst.db";`, `Dictionary<string, ModelPrice> Prices { get; set; } = new();`
  and `sealed class ModelPrice { decimal InputPerMillion; decimal OutputPerMillion; }`.
- Produces: `sealed class ChatCompletionClient(HttpClient http)` with
  `Task<ChatCompletion> CompleteAsync(LlmTierOptions tier, IReadOnlyList<ChatMessage> messages,
  JsonElement? schema, CancellationToken ct)`.

- [ ] **Step 1: Write `ChatCompletionClientTests`** with a capturing stub `HttpMessageHandler` (same style as
  `OllamaRequestTests.CapturingHandler`; it records the request URI, headers and body, and answers with a given status
  and body, or throws, or waits):
  - `Sends_openai_chat_request`: tier `{ BaseUrl = "http://ollama:11434/v1", Model = "qwen3-vl:8b-instruct" }`,
    two messages, a schema `{"type":"object"}` → POST to `http://ollama:11434/v1/chat/completions`; body JSON has
    `model`, `messages` (role/content in order), `temperature` = 0, `stream` = false, and
    `response_format.type` = `"json_schema"` with `response_format.json_schema.schema` equal to the schema and
    `response_format.json_schema.name` = `"answer"`.
  - `No_schema_means_no_response_format`: schema `null` → body has no `response_format`.
  - `Api_key_goes_in_the_bearer_header`: `ApiKey = "k"` → `Authorization: Bearer k`; no key → no header.
  - `Reads_content_and_usage`: answer `{"choices":[{"message":{"content":"hi"}}],"usage":{"prompt_tokens":12,"completion_tokens":3}}`
    → `ChatCompletion("hi", 12, 3)`.
  - `Missing_usage_counts_zero_tokens`: no `usage` → tokens 0, 0.
  - `Empty_answer_is_an_llm_exception`: `{"choices":[]}` and `{"choices":[{"message":{"content":null}}]}` →
    `LlmException`.
  - `Connection_refused_says_start_ollama`: handler throws `HttpRequestException` →
    `LlmUnavailableException` with message exactly `"The local model isn't running. Start Ollama and try again."`.
  - `Missing_model_says_how_to_pull_it`: 404 with `{"error":"model \"qwen3-vl:8b-instruct\" not found, try pulling it first"}`
    → `LlmUnavailableException` whose message contains `ollama pull qwen3-vl:8b-instruct`.
  - `Server_error_is_unavailable`: 500 → `LlmUnavailableException` (message names the status code).
  - `Slow_model_times_out`: handler waits 10 s (honouring its token); `TimeoutSeconds = 1` →
    `LlmUnavailableException` containing `"took too long"`, within 3 s.
  - `Caller_cancellation_is_not_a_timeout`: caller's token cancelled → `OperationCanceledException`, not
    `LlmUnavailableException`.
- [ ] **Step 2: Run** `dotnet test --artifacts-path <scratch> --filter ChatCompletionClientTests` — Expected: FAIL
  (types missing, build error).
- [ ] **Step 3: Implement** `LlmTypes.cs`, the options additions and `ChatCompletionClient`. Timeout: a linked
  `CancellationTokenSource` with `CancelAfter(tier.TimeoutSeconds)`; if it fires and the caller's token didn't, throw
  the timeout `LlmUnavailableException` ("The model took too long to answer (over N s)."). The client builds the
  absolute URL from `tier.BaseUrl` (trailing slash tolerated) so one `HttpClient` serves every tier.
- [ ] **Step 4: Run** the filter — Expected: PASS.
- [ ] **Step 5: Commit** `Analyst: OpenAI-compatible chat client with clear errors and per-tier timeout`.

### Task 2: Call log and gateway

**Files:**
- Create: `src/ReceiptExtractor.Api/Analyst/LlmCallLog.cs`, `src/ReceiptExtractor.Api/Analyst/LlmGateway.cs`
- Test: `tests/ReceiptExtractor.Tests/LlmGatewayTests.cs`, `tests/ReceiptExtractor.Tests/OllamaFactAttribute.cs`

**Interfaces:**
- Consumes: Task 1's types, options and `ChatCompletionClient`.
- Produces:
  - `sealed record LlmCall(DateTimeOffset At, LlmTask Task, string Tier, string Provider, string Model, int TokensIn,
    int TokensOut, decimal CostUsd, int LatencyMs, bool CacheHit, string? RoutingReason, bool Success, string? Error)`
  - `sealed class LlmCallLog(string path, ILogger<LlmCallLog> logger)`: `void Record(LlmCall call)` (creates the file
    and `llm_calls` table on first use; swallows and logs write errors); `IReadOnlyList<LlmCall> Since(DateTimeOffset
    from)` (for tests now, `/api/analyst/usage` in M7). Table columns: `id INTEGER PRIMARY KEY, at_utc TEXT, task TEXT,
    tier TEXT, provider TEXT, model TEXT, tokens_in INTEGER, tokens_out INTEGER, cost_usd REAL, latency_ms INTEGER,
    cache_hit INTEGER, routing_reason TEXT, success INTEGER, error TEXT`. `error` holds only the gateway's own
    exception messages (fixed text plus model name/status code), never content.
  - `sealed record LlmRequest(LlmTask Task, IReadOnlyList<ChatMessage> Messages, JsonElement? Schema = null,
    string Tier = "local")`
  - `sealed record LlmResult(string Content, string Tier, string Provider, string Model, int TokensIn, int TokensOut,
    decimal CostUsd, int LatencyMs)`
  - `sealed class LlmGateway(ChatCompletionClient client, LlmCallLog log, IOptions<AnalystOptions> options,
    TimeProvider time)`: `Task<LlmResult> CompleteAsync(LlmRequest request, CancellationToken ct)`. Tier `"local"` →
    `options.Local`, provider `"local"`; any other tier → `ArgumentException`. Cost = tokens × `Prices[model]` per
    million (missing price = 0). Logs one `LlmCall` per call, success or failure (failure: tokens 0, `Error` =
    exception message), then rethrows. `RoutingReason` = null in M3.

- [ ] **Step 1: Write `LlmGatewayTests`** (temp folder per test for `analyst.db`, a fake `TimeProvider` or
  `FakeTimeProvider`-style stub only if needed for `At`; the client gets a stub handler):
  - `Successful_call_returns_content_and_logs_it`: stub answers content `"SELECT 1"`, usage 100/20 →
    result content, tier `"local"`, model from options; `log.Since(...)` has one row with task `Sql`, tokens 100/20,
    cost 0, `Success` true, `CacheHit` false.
  - `Cost_uses_the_price_table`: `Prices["m"] = { InputPerMillion = 1.0m, OutputPerMillion = 2.0m }`, usage
    1_000_000/500_000, model `"m"` → `CostUsd` 2.0 in result and log.
  - `Failed_call_is_logged`: stub throws `HttpRequestException` → `LlmUnavailableException` reaches the caller;
    log row `Success` false, `Error` = the spec message.
  - `Log_never_contains_message_text`: user message `"SECRET-RECEIPT-TEXT"`, answer `"SECRET-ANSWER"` → the bytes
    of `analyst.db` (read after the call, plus `-wal` if present) contain neither string.
  - `Log_failure_does_not_fail_the_call`: `LlmCallLog` path inside a folder that is a *file* (can't be created) →
    `CompleteAsync` still returns the content.
  - `Unknown_tier_is_rejected`: `Tier = "cloud"` → `ArgumentException`, no HTTP call made.
- [ ] **Step 2: Run** `--filter LlmGatewayTests` — Expected: FAIL (build error).
- [ ] **Step 3: Implement `LlmCallLog` and `LlmGateway`.** `LlmCallLog` opens a new `SqliteConnection`
  (`Pooling=False`) per write with `CREATE TABLE IF NOT EXISTS` once per instance; `at_utc` stored ISO 8601 round-trip
  (`"O"`). Latency measured with `time.GetTimestamp()`/`GetElapsedTime`.
- [ ] **Step 4: Run** the filter — Expected: PASS.
- [ ] **Step 5: Real-model smoke test.** Add `OllamaFactAttribute : FactAttribute` that sets `Skip = "Set
  ANALYST_OLLAMA=1 to run against a local Ollama"` unless that environment variable is `1`, and
  `LlmGatewayTests.Local_8b_answers_with_json` (`[OllamaFact]`): real `HttpClient`, tier
  `http://localhost:11434/v1` / `qwen3-vl:8b-instruct`, schema `{"type":"object","properties":{"sql":{"type":"string"}},"required":["sql"]}`,
  question "Write SQL that counts the rows of table t." → content parses as JSON with a non-empty `sql`, tokens > 0.
  Run once with `$env:ANALYST_OLLAMA=1` — Expected: PASS (record the latency in the ledger); without it — Expected:
  skipped, suite green.
- [ ] **Step 6: Commit** `Analyst: LLM gateway (local tier) with call log in analyst.db`.

### Task 3: Wiring, config and docs

**Files:**
- Create: `src/ReceiptExtractor.Api/Analyst/AnalystServices.cs`, `tests/ReceiptExtractor.Tests/AnalystServicesTests.cs`
- Modify: `src/ReceiptExtractor.Api/Program.cs`, `src/ReceiptExtractor.Api/appsettings.json`, `CLAUDE.md`,
  `docs/development.md`, `ROADMAP.md`

**Interfaces:**
- Consumes: everything above; `OllamaOptions`; `DesktopMode.InDataRoot(dataRoot, path)`.
- Produces: `static IServiceCollection AddAnalyst(this IServiceCollection services, IConfiguration configuration,
  string dataRoot)` registering `AnalystOptions` (section `Analyst`), a `PostConfigure` that fills `Local.Model` from
  `Ollama:Model` and `Local.BaseUrl` from `Ollama:BaseUrl` + `/v1` when they're empty and resolves `LogPath` with
  `InDataRoot`; `AddHttpClient<ChatCompletionClient>` with `Timeout = Timeout.InfiniteTimeSpan`; singletons
  `LlmCallLog` and `LlmGateway`; `TimeProvider.System` via `TryAddSingleton`.

- [ ] **Step 1: Write `AnalystServicesTests`:**
  - `Local_tier_follows_ollama_settings`: config `Ollama:Model = "x:1b"`, `Ollama:BaseUrl = "http://h:1"`, no
    `Analyst:Local` → resolved `Local.Model == "x:1b"`, `Local.BaseUrl == "http://h:1/v1"`.
  - `Explicit_local_settings_win`: `Analyst:Local:Model = "y"` → `"y"`.
  - `Log_lives_in_the_data_folder`: `dataRoot = <temp>` → `LogPath == Path.Combine(<temp>, "analyst.db")`.
  - `Gateway_resolves`: provider builds and resolves `LlmGateway`.
  - `Live_demo_has_no_analyst`: build `LiveDemoApp` the way `LiveDemoTests` does → `GetService<LlmGateway>()` is null.
- [ ] **Step 2: Run** `--filter AnalystServicesTests` — Expected: FAIL (build error).
- [ ] **Step 3: Implement `AddAnalyst`**; `Program.cs` calls `builder.Services.AddAnalyst(builder.Configuration,
  dataRoot)` after `AddOllamaExtractor`. `appsettings.json` `Analyst` section gains `"LogPath": "analyst.db"`,
  `"Local": { "TimeoutSeconds": 120 }` (model and URL left out on purpose: they follow `Ollama`), `"Prices": {}`.
- [ ] **Step 4: Run** the full suite (`dotnet test --artifacts-path <scratch>`) and the eval tests
  (`.venv/Scripts/python -m unittest discover -s eval -p "test_*.py"`) — Expected: all PASS.
- [ ] **Step 5: Docs.** CLAUDE.md "AI analyst" bullet: all model calls go through `LlmGateway` (OpenAI-compatible
  `/v1/chat/completions`, local 8B follows `Ollama:Model`); calls are logged to `analyst.db` without any prompt or
  answer text; `ANALYST_OLLAMA=1` runs the real-model smoke test. `docs/development.md`: `analyst.db` in the data
  folder and what it holds; the smoke-test command. ROADMAP section 11: M3 checked.
- [ ] **Step 6: Commit** `Analyst: register the gateway in the app (not the live demo), config and docs`.
