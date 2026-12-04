# AI Analyst M5: 14B Tier, Fallback and Caches — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** When the local 8B fails three times or finds nothing, the question goes to a local 14B; a tier that's down is
skipped. A repeat question on unchanged data needs no model call. The eval compares 8B alone, 14B alone and the routed
chain, and that comparison picks the default 14B.

**Architecture:** `AnalystService` owns the routing. It walks `Analyst:Routing` (default `local`, `local-large`) and
starts a fresh conversation on each tier. `LlmGateway` resolves a tier name to its endpoint and logs every call with
its routing reason. `AnalystCache` keeps `sql_cache` and `answer_cache` in `analyst.db`, next to the call log. Cached
SQL always goes back through `SqlGuard` and runs on today's data; rows are never cached. The M3 review's deferred
gateway fixes come first, because routing leans on them: a tier that's down has to fail cleanly, and a cancellation
must not look like a tier that's down.

**Tech Stack:** .NET 10, Microsoft.Data.Sqlite, System.Security.Cryptography (SHA-256), xUnit 2.9; Python 3 stdlib.

**Spec:** `docs/superpowers/specs/2026-12-03-ai-analyst-design.md`. It covers Decisions 1, section 3 steps 4, 5 and 8,
section 4 (Tiers, Routing, Fallback, SQL cache, Answer cache, Call log) and Milestones item 5.

## Global Constraints

- **Tiers.** `local` = the 8B, which follows `Ollama:Model`/`Ollama:BaseUrl` unless `Analyst:Local` is set.
  `local-large` = the 14B, default `qwen3:14b` with `ReasoningEffort: "none"`. Without that setting qwen3 "thinks"
  first: about 24 s and 134 tokens for a one-line JSON reply, against under 1 s without. Its base URL also follows
  Ollama.
- **Escalation rules (spec).**
  - Escalate one tier after 3 failed attempts on a tier.
  - An odd result gets one escalation. If the next tier also finds nothing, or can't answer, the answer is "nothing
    found".
  - `cannot_answer` is final.
  - A provider error, timeout or missing model moves to the next tier without counting as an attempt.
  - When every tier is down, the answer is `ChatCompletionClient.NotRunning`.
- **Answer step.** Always the `local` tier (spec section 3 step 6), whatever tier wrote the SQL.
- **SQL cache key.** Normalized question + `schema_version` + `prompt_version` + today's Manila date. Normalized means
  lower-case (invariant), whitespace collapsed to single spaces, trimmed, and trailing `?`, `.` and `!` dropped.
- **Answer cache key.** Normalized question + executed SQL + a hash of the result rows (all of them) + unconfirmed and
  undated counts + `prompt_version`.
- **What gets cached.** Only answers that passed the number check; template answers are never cached. No fuzzy
  matching. Entries older than 30 days are deleted the first time the cache file is opened in a process.
- **Cache failures.** A cache read or write that fails is a miss, logged as a warning. It never fails the question.
- **Call log.** It never stores prompt, answer or SQL text. Cache hits are logged as calls with `cache_hit = 1`.
- **Cloud.** No cloud tier in this plan; see "Rulings made in this plan".
- **Working rules.** Commits carry no Co-Authored-By and no Claude attribution (user rule). Build and test with
  `dotnet test --artifacts-path <scratch>`. After a prompt change, re-run the eval and report the diff. This plan
  changes no prompt.

## Rulings made in this plan

- **Routing lives in `AnalystService`, not `LlmGateway`.** Escalation depends on attempts and odd results, which only
  the loop sees. The gateway does one call to one named tier.
  - Cost if wrong: none. It's internal and the spec's behaviour is unchanged.
- **Each tier starts a fresh conversation.** The 14B doesn't see the 8B's failed queries. A bad query in the history
  tends to be copied, and a fresh start keeps the tiers' eval numbers comparable.
  - Cost if wrong: the 14B repeats a mistake the 8B already got feedback on. The routed eval will show it.
- **`Attempts` is the total across tiers.** Each `AnalystAttempt` gains a `Tier`.
- **Caching is on by default and off in `--AnalystEval`.** The eval must measure the models; a cache hit from an earlier
  run would hide a prompt regression.
- **Purge on first open, not at app start.** "Deleted at startup" is met on the first question after start; the
  analyst has no hosted service to hang it on.
- **No cloud tier in M5.** The spec's cloud path needs a second prompt (no `find_merchant`, `LIKE` allowed), new
  privacy guards and a paid key to test. Only "if configured" is in M5's scope, and no key is configured. M5 keeps the
  `LlmTierOptions.Provider` wording fix, so a cloud tier slots in later.
  - Cost if wrong: one more milestone later.
- **The 14B comparison** runs `qwen3:14b`, which is installed. `qwen2.5-coder:14b` (about 9 GB) is pulled only if the
  user approves the download (Task 6). Without it the default stays `qwen3:14b`, and the README states that only one
  14B was compared.

## Review Focus

1. **The 14B isn't installed**, which is what the Docker setup gives you. The 8B failing then gives the 8B's own
   "I couldn't answer that. <last error>", never "The model qwen3:14b isn't installed". The routing list says the
   14B was unavailable. Test: `Missing_large_model_keeps_the_local_error` (Task 3).
2. **A corrupt or locked `analyst.db`, or one that's a directory.** Every cache call is a miss, and the question
   is still answered. Test: `Broken_cache_file_is_a_miss` (Task 4).
3. **Near-identical questions.** "Top 5 merchants?" and "top  5 merchants" share an entry; "top 3 merchants" doesn't.
   Test: `Normalize_keeps_numbers_and_words` (Task 4).
4. **Midnight in Manila.** The SQL cache key changes at Manila midnight, not UTC midnight: 23:30 and 00:30 local time
   miss each other. Test: `Sql_cache_misses_the_next_manila_day` (Task 5).
5. **Cancelling mid-escalation.** A cancelled question stops. It doesn't fall back to the next tier and isn't logged
   as a failed call. Tests: `Cancelled_call_is_not_logged` (Task 1) and `Cancellation_does_not_fall_back` (Task 3).

---

### Task 1: Gateway hardening (the deferred M3 minors)

**Files:**
- Modify: `src/ReceiptExtractor.Api/Analyst/ChatCompletionClient.cs`, `LlmGateway.cs`, `LlmCallLog.cs`,
  `AnalystOptions.cs`, `AnalystServices.cs`
- Test: `tests/ReceiptExtractor.Tests/ChatCompletionClientTests.cs`, `LlmGatewayTests.cs`

**Interfaces:**
- Produces:
  - `LlmTierOptions.ReasoningEffort: string?`: sent as `"reasoning_effort"` when set, omitted when null.
  - `LlmTierOptions.Provider: string`, default `"local"`.
  - `ChatCompletionClient(IHttpClientFactory factory)`, using the named client `"analyst"`.
  - `ChatCompletionClient.Unreachable(LlmTierOptions tier) -> string`: `NotRunning` when `Provider == "local"`, else
    `$"The {tier.Provider} model server couldn't be reached."`.

- [ ] **Step 1: Write the failing tests**
  - `ChatCompletionClientTests.Body_sends_reasoning_effort_only_when_set`: the request body has
    `"reasoning_effort":"none"` for a tier with `ReasoningEffort = "none"`, and no such key when it's null.
  - `ChatCompletionClientTests.Non_object_body_is_an_LlmException`: a 200 response whose body is `[]`, and another
    whose body is `"hi"`, each throw `LlmException` with "The model server's answer wasn't JSON."
  - `ChatCompletionClientTests.Unreachable_wording_depends_on_provider`: an `HttpRequestException` on
    `Provider = "local"` gives `NotRunning`; on `Provider = "openai"` it gives "The openai model server couldn't be
    reached."
  - `LlmGatewayTests.Cancelled_call_is_not_logged`: the handler waits until the caller's token is cancelled. The call
    throws `OperationCanceledException`, and `log.Since(MinValue)` is empty.
  - `LlmGatewayTests.Since_survives_a_broken_log`: write a non-SQLite file at the log path. `Since` returns `[]` and
    doesn't throw.
- [ ] **Step 2: Run them and watch them fail**
  - Run: `dotnet test --artifacts-path <scratch> --filter "FullyQualifiedName~ChatCompletionClientTests|FullyQualifiedName~LlmGatewayTests"`
  - Expected: the 5 new tests FAIL. Non_object fails with InvalidOperationException, and Cancelled fails because one
    row was logged.
- [ ] **Step 3: Implement**
  - **The client:**
    - Parse checks `root.ValueKind == JsonValueKind.Object` before reading properties, and turns
      InvalidOperationException into the same "wasn't JSON" `LlmException`.
    - Body adds `reasoning_effort` when it's set.
    - The `HttpRequestException` catch uses `Unreachable(tier)`.
    - The client takes `IHttpClientFactory` and calls `CreateClient("analyst")` per call, so the singleton gateway
      doesn't hold one HttpClient for ever.
  - **`AnalystServices`:** registers `AddHttpClient("analyst", h => h.Timeout = Timeout.InfiniteTimeSpan)` and
    `ChatCompletionClient` as a singleton.
  - **The gateway:** on `OperationCanceledException` when `ct.IsCancellationRequested`, rethrow without logging.
  - **`Since`:** catches `SqliteException`, logs a warning and returns `[]`.
  - **Existing tests:** update every test that constructs `ChatCompletionClient` directly to go through a tiny
    `IHttpClientFactory` stub over its handler. Put the stub in the test project.
- [ ] **Step 4: Run the whole suite**
  - Run: `dotnet test --artifacts-path <scratch>`
  - Expected: PASS (392 + 5 new; the 1 Ollama test still skipped).
- [ ] **Step 5: Commit**
  - Message: `Analyst gateway: non-object bodies, per-call HttpClient, provider wording, cancellations not logged, Since never throws`

### Task 2: The 14B tier and its config

**Files:**
- Modify: `AnalystOptions.cs`, `AnalystServices.cs`, `LlmGateway.cs`, `src/ReceiptExtractor.Api/appsettings.json`
- Test: `AnalystServicesTests.cs`, `LlmGatewayTests.cs`

**Interfaces:**
- Consumes: Task 1's `LlmTierOptions`.
- Produces:
  - `AnalystOptions.LocalLarge: LlmTierOptions`.
  - `AnalystOptions.Routing: List<string>`, default `["local", "local-large"]`.
  - `AnalystOptions.Tier(string name) -> LlmTierOptions`: `"local"` or `"local-large"`; anything else throws
    `ArgumentException("Unknown model tier '<name>'.")`.
  - `AnalystOptions.Cache: CacheOptions { bool Enabled = true; int MaxAgeDays = 30; }`.
  - `LlmRequest` gains `string? RoutingReason = null`, which the gateway writes to `llm_calls.routing_reason`.
  - `LlmResult.Tier` echoes the request's tier.
- **appsettings.json:** `"LocalLarge": { "Model": "qwen3:14b", "ReasoningEffort": "none", "TimeoutSeconds": 180 }`,
  `"Routing": ["local", "local-large"]` and `"Cache": { "Enabled": true }`. Note: the binder appends to a list
  default, so the C# default for `Routing` is set in PostConfigure only when the bound list is empty.

- [ ] **Step 1: Write the failing tests**
  - `AnalystServicesTests.Large_tier_follows_ollama_base_url`: `LocalLarge.BaseUrl == "<ollama>/v1"`, and Model is
    `qwen3:14b` from appsettings.
  - `AnalystServicesTests.Routing_defaults_to_local_then_large`: equals `["local", "local-large"]`, and isn't doubled
    by the binder.
  - `AnalystServicesTests.Bad_tier_settings_fail_at_startup`, a `[Theory]` with one setting per case. Each makes
    `IOptions<AnalystOptions>.Value` throw `OptionsValidationException`:
    - `Analyst:Local:BaseUrl=not a url`
    - `Analyst:LocalLarge:Model=` (blank)
    - `Analyst:Local:TimeoutSeconds=0`
    - `Analyst:Routing:0=cloud` (unknown tier)
    - `Analyst:Routing:0=local` plus `Analyst:Routing:1=local` (duplicate)
  - `LlmGatewayTests.Large_tier_uses_its_own_model_and_logs_the_reason`: a request with `Tier = "local-large"` and
    `RoutingReason = "escalated: 3 failed attempts"` posts `"model":"qwen3:14b"`. The log row has tier `local-large`
    and that reason.
- [ ] **Step 2: Run them and watch them fail**
  - Run: `dotnet test --artifacts-path <scratch> --filter "FullyQualifiedName~AnalystServicesTests|FullyQualifiedName~LlmGatewayTests"`
  - Expected: FAIL, because LocalLarge, Routing and RoutingReason don't exist yet. That's a compile error; add the
    bare properties first so the failure is the assertion.
- [ ] **Step 3: Implement**
  - **Validation:** a `Validate` (`AddOptions<AnalystOptions>().Validate(...)`) with these rules for each tier named
    in Routing:
    - BaseUrl is an absolute http or https URI.
    - Model isn't blank.
    - TimeoutSeconds is 1–600.
    - Routing isn't empty, has no duplicates and names only known tiers.
  - **The gateway** uses `settings.Tier(request.Tier)` and logs `request.RoutingReason`. It keeps throwing
    ArgumentException for unknown tiers, so the existing `Unknown_tier_is_rejected` still passes.
- [ ] **Step 4: Run the whole suite. Expected: PASS.**
- [ ] **Step 5: Commit**
  - Message: `Analyst: local-large (14B) tier, routing list and cache settings, validated at startup`

### Task 3: Routing and fallback in the loop

**Files:**
- Modify: `AnalystService.cs`, `tests/ReceiptExtractor.Tests/ScriptedGateway.cs`
- Test: `AnalystServiceTests.cs`

**Interfaces:**
- Consumes: `AnalystOptions.Routing`, `AnalystOptions.Tier`, `LlmRequest.RoutingReason` (Task 2).
- Produces:
  - `AnalystAttempt(string Tier, string Sql, string Verdict, string? Reason)`. Tier moves to first.
  - `AnalystAnswer` gains `IReadOnlyList<string> Routing` (after `Trace`). `SqlCached` and `AnswerCached` (both
    `bool`) are added in Task 5; add them now with `false` so the record changes once.
  - `ScriptedGateway` echoes `request.Tier`. Its model is `qwen3-vl:8b-instruct` for `local` and `qwen3:14b` for
    `local-large`.

The loop, as an algorithm (the tests pin it down, but the order matters):

```
reason = null; firstOdd = null; firstUnavailable = null; lastFailure = null
for each tier in Routing:
    if firstOdd != null and this is not the tier right after firstOdd's tier: break   # one escalation for odd
    outcome = RunTier(tier, fresh messages, reason)     # up to 3 attempts; find_merchant as today
    switch outcome:
        Unavailable(msg): routing += "{tier}:{model} unavailable: {msg}"; firstUnavailable ??= msg
                          reason = "fallback: {tier} unavailable"; continue   # no attempt counted
        Refused(text):    if firstOdd != null: use firstOdd; break             # escalated tier can't answer: nothing found
                          return refusal                                       # otherwise final
        Failed(err):      routing += "{tier}:{model} failed after 3 attempts: {err}"; lastFailure ??= err
                          reason = "escalated: 3 failed attempts"; continue
        Executed(sql, rows):
            if odd and firstOdd == null and a next tier exists:
                firstOdd = (sql, rows); routing += "{tier}:{model} found nothing"
                reason = "escalated: nothing found"; continue
            if odd and firstOdd != null: use firstOdd                         # bigger model found nothing too
            else use (sql, rows)
            break
if nothing executed: firstOdd → nothing-found answer
                     lastFailure → "I couldn't answer that. {lastFailure}"    # local's error wins over "not installed"
                     else → firstUnavailable (all down: the local tier's message, i.e. NotRunning)
```

- [ ] **Step 1: Write the failing tests** (in `AnalystServiceTests`, on the existing test DB)
  - `Escalates_after_three_failed_attempts`:
    - Script: 3 blocked queries on local, then a good query and an answer.
    - Tiers of the SQL requests are `[local, local, local, local-large]`.
    - The first local-large request has `RoutingReason == "escalated: 3 failed attempts"` and a 2-message history
      (a fresh conversation).
    - `Attempts == 4`, `Model == "local-large:qwen3:14b"`, and `Routing[0]` starts with
      `"local:qwen3-vl:8b-instruct failed after 3 attempts"`.
  - `Unavailable_tier_falls_back_without_counting_an_attempt`: local throws `LlmUnavailableException("down")`, then
    local-large gives a good query. `Attempts == 1`, `Routing[0] == "local:qwen3-vl:8b-instruct unavailable: down"`,
    and RoutingReason is `"fallback: local unavailable"`.
  - `All_tiers_down_says_start_ollama`: both tiers throw `LlmUnavailableException(ChatCompletionClient.NotRunning)`
    and the second message is "The model qwen3:14b isn't installed…". `Failed` is true and
    `Answer == ChatCompletionClient.NotRunning`.
  - `Missing_large_model_keeps_the_local_error` (Review Focus 1):
    - Script: 3 blocked queries on local, then local-large throws "isn't installed".
    - The answer starts with "I couldn't answer that. That query was blocked:".
    - `Routing[1]` contains "unavailable".
  - `Refusal_is_not_escalated`: a cannot_answer on local. Exactly 1 request, and `Refused` is true.
  - `Odd_result_escalates_once`: local's query returns no rows, local-large's returns a row. The answer uses
    local-large's rows and `Routing` contains `"local:qwen3-vl:8b-instruct found nothing"`.
  - `Odd_on_both_tiers_is_nothing_found`: the answer starts with `AnswerChecks.NothingFound`, and its interpretation
    line is local's.
  - `Odd_on_the_last_tier_is_not_escalated`: Routing `["local"]`, an odd result, 1 request.
  - `Answer_step_uses_the_local_tier`: after an escalation, the `LlmTask.Answer` request has `Tier == "local"`.
  - `Cancellation_does_not_fall_back` (Review Focus 5): local throws `OperationCanceledException` with the token
    cancelled. `AskAsync` throws `OperationCanceledException`, and no local-large request was made.
- [ ] **Step 2: Run them and watch them fail**
  - Run: `dotnet test --artifacts-path <scratch> --filter "FullyQualifiedName~AnalystServiceTests"`
  - Expected: the new tests FAIL (single tier today). The existing tests must still compile after the record changes.
- [ ] **Step 3: Implement the loop above in `AnalystService`**
  - Pull today's per-attempt body out into `RunTierAsync(string tier, string? reason, ...) -> TierOutcome`, a private
    record hierarchy: `Unavailable`, `Refused`, `Failed`, `Executed`.
  - Pass `RoutingReason` on the tier's first SQL request only.
  - Update `AnalystEvalRunner.Result` to write `"tier"` per attempt and a `"routing"` array.
- [ ] **Step 4: Run the whole suite. Expected: PASS** (also `AnalystEvalRunnerTests`).
- [ ] **Step 5: Commit**
  - Message: `Analyst: escalate to the 14B after 3 failures or nothing found, fall back past tiers that are down`

### Task 4: `AnalystCache`

**Files:**
- Create: `src/ReceiptExtractor.Api/Analyst/AnalystCache.cs`
- Modify: `AnalystServices.cs` (register it as a singleton on `Analyst:LogPath`)
- Test: `tests/ReceiptExtractor.Tests/AnalystCacheTests.cs`

**Interfaces:**
- Produces:
  - `AnalystCache(string path, TimeProvider time, IOptions<AnalystOptions> options, ILogger<AnalystCache> logger)`.
  - `static string AnalystCache.Normalize(string question)`.
  - `static string AnalystCache.SqlKey(string question, DateOnly today)`, which also includes
    `AnalystResources.SchemaVersion` and `PromptVersion`.
  - `static string AnalystCache.AnswerKey(string question, string sql, IReadOnlyList<string> columns, IReadOnlyList<object?[]> rows, int unconfirmed, int undated)`,
    which also includes `PromptVersion`. Rows are hashed as invariant text, with doubles in `"R"` format and NULL as
    a marker distinct from the string "null".
  - `CachedSql? TryGetSql(string key)` and `void PutSql(string key, CachedSql value)`, with
    `record CachedSql(string Sql, string? Interpretation, string Tier, string Model)`.
  - `string? TryGetAnswer(string key)` and `void PutAnswer(string key, string answer)`.
- **Storage:**
  - Tables `sql_cache(key TEXT PRIMARY KEY, sql, interpretation, tier, model, created_utc)` and
    `answer_cache(key TEXT PRIMARY KEY, answer, created_utc)`, in the same file as `llm_calls`.
  - Keys are lower-case SHA-256 hex of the parts joined with `"\n"`. Puts are upserts.
  - When `Cache.Enabled` is false, every get is a miss and every put does nothing; the file isn't touched.

- [ ] **Step 1: Write the failing tests**
  - `Normalize_keeps_numbers_and_words` (Review Focus 3):
    - `Normalize("  Top 5 Merchants?? ") == "top 5 merchants"`.
    - `Normalize("top\t5  merchants") == "top 5 merchants"`.
    - `Normalize("top 3 merchants") != Normalize("top 5 merchants")`.
    - `Normalize("Magkano sa Grab?") == "magkano sa grab"`.
  - `Sql_round_trip_and_key_parts`: put then get returns the same `CachedSql`. `SqlKey(q, 2026-11-18) !=
    SqlKey(q, 2026-11-19)`.
  - `Answer_key_changes_with_rows_and_counts`:
    - Same inputs give the same key.
    - A changed cell (12.5 → 12.51), an extra row, or `unconfirmed` 0 → 1 each give a different key.
    - `[null]` and `["null"]` differ.
  - `Old_entries_are_purged_on_first_open`:
    - Insert an entry through cache A with time = now − 31 days.
    - Open cache B (a new instance) with time = now: the entry is a miss.
    - An entry from 29 days ago survives.
  - `Disabled_cache_never_hits_or_creates_the_file`.
  - `Broken_cache_file_is_a_miss` (Review Focus 2): the path is a directory, and separately a file of random bytes.
    Gets return null, puts don't throw, and a warning was logged.
- [ ] **Step 2: Run them and watch them fail**
  - Run: `dotnet test --artifacts-path <scratch> --filter "FullyQualifiedName~AnalystCacheTests"`
  - Expected: FAIL (the type doesn't exist yet; add an empty class first so the failures are assertions).
- [ ] **Step 3: Implement `AnalystCache`**
  - Follow `LlmCallLog`'s pattern: a lock, `Pooling = false`, `DefaultTimeout = 1`, and create tables on first open.
  - The purge (`created_utc < now − MaxAgeDays`) runs in that same first open.
- [ ] **Step 4: Run the whole suite. Expected: PASS.**
- [ ] **Step 5: Commit**
  - Message: `Analyst: SQL and answer caches in analyst.db (exact keys, 30-day purge, failures are misses)`

### Task 5: Caches in the loop

**Files:**
- Modify: `AnalystService.cs` (constructor adds `AnalystCache cache, LlmCallLog log`), `AnalystEvalRunner.cs`
- Test: `AnalystServiceTests.cs`, `AnalystEvalRunnerTests.cs`

**Interfaces:**
- Consumes: Task 4's `AnalystCache`, Task 3's loop, and `LlmCallLog.Record`.
- Produces: `AnalystAnswer.SqlCached` and `AnswerCached` set for real.
- **Cache hits in the call log:** `LlmCall(task Sql|Answer, Tier: "cache", Provider: "cache", Model: <cached model or "">,
  0, 0, 0m, 0, CacheHit: true, RoutingReason: "cache hit", Success: true, Error: null)`.

**Flow:**
1. Before the routing loop, look up `SqlKey(question, Manila.Today(time))`.
2. On a hit, run the cached SQL through `SqlGuard` on this question's connection.
   - If it executes, use it as the executed query. Interpretation and Model come from the entry, routing is
     `["sql from cache"]`, and there are no SQL model calls.
   - If it's blocked, ignore the entry and run the loop.
3. After any executed final query that came from a model, `PutSql` it.
4. When the result isn't odd, look up `AnswerKey(...)`. A hit skips `WriteAnswerAsync`. A model answer that passed the
   number check gets `PutAnswer`. Template answers aren't stored.
5. Refusals and failures are never cached.

- [ ] **Step 1: Write the failing tests** (cache on a temp `analyst.db` per test)
  - `Repeat_question_needs_no_model_call`:
    - Ask once (script: 1 SQL and 1 answer), then ask "  HOW much at Jollibee last month?? " again. The scripted
      gateway has no replies left, so any model call throws.
    - The second answer equals the first, `SqlCached` and `AnswerCached` are both true, and the log has 2 rows with
      `cache_hit = 1`.
  - `Changed_data_gets_a_fresh_answer`:
    - Ask once, then insert a Confirmed Jollibee receipt in the range, then ask again.
    - The second run: `SqlCached` true, `AnswerCached` false, 1 answer request, and the new total in the rows.
  - `Sql_cache_misses_the_next_manila_day` (Review Focus 4):
    - Time 2026-11-18T23:30+08:00, then 2026-11-19T00:30+08:00 (which is still 11-18 in UTC, so a UTC key would hit).
    - The second ask makes a SQL request.
  - `Blocked_cached_sql_is_ignored`: put `DELETE FROM Receipts` under the question's key directly. The ask makes a SQL
    request and answers normally.
  - `Template_answers_are_not_cached`:
    - First ask: two answers with made-up numbers, which gives the template.
    - Second ask: an answer request is made.
  - `Refusals_are_not_cached`: ask twice, 2 SQL requests.
  - `AnalystEvalRunnerTests.Eval_runner_turns_the_cache_off`: the service built by the runner's provider has
    `Cache.Enabled == false`. Expose the provider construction as `internal static ServiceProvider Build(IConfiguration, DateOnly)`
    so this can be tested.
- [ ] **Step 2: Run them and watch them fail**
  - Run: `dotnet test --artifacts-path <scratch> --filter "FullyQualifiedName~AnalystServiceTests|FullyQualifiedName~AnalystEvalRunnerTests"`
  - Expected: the 7 new tests FAIL.
- [ ] **Step 3: Implement**
  - Implement the flow above.
  - Existing `AnalystServiceTests` build the service through one helper. It gets a temp `analyst.db` for the cache
    and the log, with the cache on, so the M4 tests keep passing unchanged.
  - `AnalystEvalRunner` adds `Analyst:Cache:Enabled=false` as the last config source, so a user setting can't turn it
    back on.
- [ ] **Step 4: Run the whole suite. Expected: PASS.**
- [ ] **Step 5: Commit**
  - Message: `Analyst: repeat questions on unchanged data answer from cache; cached SQL re-checked and re-run`

### Task 6: Eval per tier, pick the 14B, docs

**Files:**
- Modify: `AnalystEvalRunner.cs`, `eval/analyst/run.py`, `eval/analyst/test_run.py`, `AnalystEvalRunnerTests.cs`
- Create (by running): `eval/analyst/outputs/large.json`, `eval/analyst/outputs/routed.json`; refreshes `local.json`
- Docs: `CLAUDE.md`, `docs/development.md`, `ROADMAP.md` (check M5), `README.md` (only if its status line or known
  issues change)

**Interfaces:**
- `AnalystEval:Model` maps to `Analyst:Routing`: `local` gives `[local]`, `large` gives `[local-large]`, and `routed`
  gives `[local, local-large]`. Anything else exits 2.
  - Function: `internal static string[]? RoutingFor(string? model)`; null input means `local`.
- `run.py`:
  - `MODELS = ("local", "large", "routed")`.
  - `--large-model NAME` passes `--Analyst:LocalLarge:Model=NAME` and writes `runs/` only. It's for comparing
    candidates without overwriting `outputs/large.json`.
  - The report gains a per-tier line ("Answered by: local 13, local-large 2"), taken from each output's `model`
    prefix.

- [ ] **Step 1: Write the failing tests**
  - `AnalystEvalRunnerTests.Model_maps_to_routing`: the three mappings above, `null` gives `[local]`, and `"cloud"`
    gives null.
  - `test_run.RunTests.test_report_counts_answers_per_tier`: outputs with models `local:a`, `local:a` and
    `local-large:b` → the report contains `"Answered by: local 2, local-large 1"`.
  - `test_run.RunTests.test_runner_command_passes_large_model`: `runner_command(..., large_model="qwen2.5-coder:14b")`
    contains `--Analyst:LocalLarge:Model=qwen2.5-coder:14b`.
- [ ] **Step 2: Run and watch them fail**
  - Run: `dotnet test --artifacts-path <scratch> --filter FullyQualifiedName~AnalystEvalRunnerTests` and
    `.venv/Scripts/python -m unittest eval.analyst.test_run`.
  - Expected: FAIL.
- [ ] **Step 3: Implement, then run both suites. Expected: PASS.** Commit:
  - Message: `Analyst eval: --model local|large|routed, per-tier report`
- [ ] **Step 4: Run the eval**
  - Run, in order (Ollama running):
    - `python -m eval.analyst.run`
    - `python -m eval.analyst.run --model large`
    - `python -m eval.analyst.run --model routed`
  - If the user approved pulling `qwen2.5-coder:14b`, also run `python -m eval.analyst.run --model large --large-model qwen2.5-coder:14b`.
  - Expected:
    - local stays 14/15, with only `food-oct-vs-sep` failing (the gold is deferred to M6). Any other change gets
      reported as found.
    - Each run prints its pass rate, its per-tier line and its latency.
- [ ] **Step 5: Pick the default 14B and record it**
  - The pick: higher pass rate on `large`; on a tie, lower average latency.
  - If `qwen2.5-coder:14b` wins:
    - Change `Analyst:LocalLarge:Model` in appsettings (it needs no `ReasoningEffort`; remove that line).
    - Re-run `--model large` and `--model routed` so the committed outputs match the default.
  - Record the comparison table (pass rate, average latency, per tier) in `docs/development.md` under the analyst
    section. Write the numbers as measured.
- [ ] **Step 6: Docs**
  - **CLAUDE.md, AI analyst bullet:**
    - Tiers and `Analyst:Routing`.
    - The caches live in `analyst.db`, are off in the eval, and hold answer text (the call log still doesn't).
    - The 14B default is in `appsettings.json` only; Docker doesn't pull it, and a missing 14B is just skipped.
  - **docs/development.md:** the same, plus the 14B comparison.
  - **ROADMAP:** check M5.
  - **README:** "Last updated" if it changes.
- [ ] **Step 7: Run everything and commit**
  - Run: `dotnet test --artifacts-path <scratch>` and `.venv/Scripts/python -m unittest discover -s eval -p "test_*.py"`.
  - Expected: all PASS.
  - Commit the outputs and docs: `Analyst eval: 8B vs 14B vs routed; default 14B <name>; docs for routing and caches`
