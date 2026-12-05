# AI Analyst M7 (endpoints, Ask page, usage, demo answers) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** People can ask the analyst questions from the web app (page `/ask`, nav item "Ask"). They can see what it costs in a Usage section, and the demo site answers the example questions.

**Architecture:**
- **Endpoints:** two minimal-API endpoints in `Endpoints/AnalystEndpoints.cs` wrap the existing `AnalystService` and `LlmCallLog`. They are mapped in `Program.cs` next to `AddAnalyst`, and never in `LiveDemoApp`.
- **Usage summary:** a pure `AnalystUsage.Summarize` turns call-log rows into the usage summary.
- **Web:** the web app adds `api.askAnalyst` / `api.getAnalystUsage` and an `AskPage`.
- **Demo site:** `demoApi` answers the four example questions in the browser from the demo's confirmed receipts (`demo/analystAnswers.ts`). Any other question gets the "needs the app" reply.

**Tech Stack:** .NET 10 minimal APIs + xUnit (TestServer), React 19 + TypeScript + Vite, vitest.

**Spec:** `docs/superpowers/specs/2026-12-03-ai-analyst-design.md` (sections 3 response, 4 Usage, 6 Interface; milestone 7).

## Global Constraints

- Map `MapAnalystEndpoints()` in `Program.cs` only, never in `LiveDemoApp` (spec: "main app only, never `LiveDemoApp`").
- `POST /api/analyst/ask`, body `{ "question": "..." }`, question ≤ 500 chars (`AnalystService.MaxQuestionLength`).
- `GET /api/analyst/usage?days=30`: calls, cache hit rate, % per tier, escalations, spend per day.
- Page: question box with 3-4 example questions, answer, interpretation, collapsible SQL, result table (money formatted), and a badge with model / cached / cost / time. While waiting, it shows exactly: `Thinking... (the first question can take a while if the model is loading)`.
- Demo: any other question gets exactly `The analyst needs the app running on your PC.`
- Never log question or answer text (the call log already stores none; endpoints add no logging of fields).
- Don't touch the capture/OCR/extraction pipeline or the prompts: M7 changes no `prompts/*.md`, so there's no eval re-run.
- `npm install`, never `npm ci`. Build/test: `dotnet test --artifacts-path C:/Users/Wesley/AppData/Local/Temp/claude/s/107437575416/scratchpad/build`, `cd web && npm test && npm run build && npm run build:demo && npm run lint`.

## Decisions this plan makes (flag at review)

1. **camelCase JSON.** The spec's response example is snake_case (`latency_ms`). Every other endpoint and `api.ts` use ASP.NET's default camelCase, so the analyst endpoints do too (`latencyMs`, `costUsd`).
2. **Rows come formatted from the server.** `rows` are strings made by `AnswerChecks.Format` (the same ₱1,234.50 the answer step sees), and `columns` are the raw names. This avoids a second copy of the money rule in TS that would need keeping in sync.
3. **Cache flags.** `sqlCached` and `answerCached` are separate. The badge says "cached" when both are true (no model call), and "SQL cached" when only the SQL was.
4. **Status codes.** An empty or too-long question is a 400 ValidationProblem on `question`. Everything else is 200 with `failed`/`refused` flags, including "model not running", so the page shows the analyst's own message.
5. **Example questions** come from eval cases that pass on the 8B:
   - "How much did I spend last month?"
   - "What are my top 5 merchants by spending?"
   - "Break down my spending by category last month"
   - "Magkano ang ginastos ko sa pagkain ngayong taon?"
6. **Demo answers are computed, not frozen.** Demo receipts are dated relative to today and visitors can edit them, so frozen numbers would go wrong. `analystAnswers.ts` computes each example's rows from the current confirmed receipts, using the SQL a real run would show, and writes the answer from a template.
7. **Usage on the demo:** `demoApi.getAnalystUsage` returns an empty summary, and the page hides the Usage section on the demo.
8. **The usage endpoint ignores judge calls.** They come from the eval, not from questions asked in the app.

## Review Focus

- **Navigating away mid-question:** the request is cancelled, and nothing throws into the log as an unhandled error. The test cancels the HttpClient call; the server returns no 500 and the next question still works.
- **Ollama down:** the page shows "The local model isn't running…" as an answer marked failed, not a generic "Request failed (500)". Endpoint test with `LlmUnavailableException` on every tier.
- **Empty or unreadable call log** (fresh install, `analyst.db` missing): usage is all zeros, not a 500. Endpoint test with no log file.
- **Days across Manila midnight:** a call at 2026-12-04T17:30Z counts on 2026-12-05 in Manila. Unit test in `AnalystUsageTests`.
- **Answer text with newlines:** the review lines (unconfirmed/undated) are separated by "\n\n" and must show as separate paragraphs, not one run-on line. The page splits on blank lines. Checked by eye in the browser.

---

### Task 1: `POST /api/analyst/ask`

**Files:**
- Create: `src/ReceiptExtractor.Api/Endpoints/AnalystEndpoints.cs`
- Modify: `src/ReceiptExtractor.Api/Program.cs` (register `ReceiptsDatabase`, map endpoints)
- Modify: `src/ReceiptExtractor.Api/Analyst/AnalystServices.cs` (only if `ReceiptsDatabase` is registered there; keep `AddAnalyst`'s signature)
- Test: `tests/ReceiptExtractor.Tests/AnalystEndpointsTests.cs`, `tests/ReceiptExtractor.Tests/LiveDemoTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record ReceiptsDatabase(string Path)`, a singleton. `Program.cs` builds it from `connection.DataSource`.
  - `public sealed record AskRequest(string? Question)`.
  - `public sealed record AskResponse(string Answer, string? Sql, string? Interpretation, IReadOnlyList<string> Columns, IReadOnlyList<string[]> Rows, bool Truncated, int Attempts, string? Model, bool SqlCached, bool AnswerCached, int LatencyMs, decimal CostUsd, int UnconfirmedCount, int UndatedCount, IReadOnlyList<string> Routing, bool Refused, bool Failed)`.
  - `AnalystEndpoints.MapAnalystEndpoints(this IEndpointRouteBuilder)`.

- [ ] **Step 1: Write the failing tests.** `AnalystEndpointsTests` starts a TestServer the way `ReceiptEndpointsTests` does:
  - an `AnalystTestDb` file with receipts;
  - `ScriptedGateway` registered as `ILlmGateway`;
  - `AnalystService`, `AnalystCache`, `LlmCallLog` on a temp `analyst.db`;
  - `ReceiptsDatabase`, and a pinned `TimeProvider`.

  Tests:
  - `Answers_with_sql_rows_and_badge_fields`:
    - The script is `Sql("SELECT round(sum(total_php),2) AS total_php FROM v_receipts")` plus an answer JSON containing the formatted total.
    - Assert 200; `answer` equals the scripted answer; `sql` is the query; `columns == ["total_php"]`; `rows[0][0]` starts with "₱"; `model == "local:qwen3-vl:8b-instruct"`; `refused`/`failed` false.
    - Assert the JSON property names are camelCase (`latencyMs` present, `latency_ms` absent).
  - `Empty_or_too_long_question_is_a_validation_problem`: `""`, `"   "` and 501 × "a" each give 400 with an `errors.question` entry. No gateway request is made.
  - `Model_not_running_is_an_answer_not_an_error`: every reply is `new LlmUnavailableException("The local model isn't running. Start Ollama and try again.")`. Assert 200, `failed == true`, and the answer contains "isn't running".
  - `Refusal_is_marked_refused`: the script is `Cannot("I can only answer questions about your receipts.")`. Assert `refused == true` and `sql == null`.
  - `Cancelled_request_leaves_the_app_working`: the gateway's first call waits on the token. Cancel the client request after 100 ms, then the next ask (fresh scripted reply) returns 200.
  - In `LiveDemoTests.Nothing_else_is_there`, add `[InlineData("/api/analyst/usage")]` (GET). In the same class, add `Analyst_ask_is_not_there`: POST `/api/analyst/ask` returns 404.

- [ ] **Step 2: Run, expect FAIL.** Run `dotnet test … --filter "AnalystEndpointsTests|LiveDemoTests"`. Expect a compile error: `AnalystEndpoints`, `AskRequest` and `ReceiptsDatabase` don't exist yet. (The LiveDemo cases already pass; they guard against regressions.)

- [ ] **Step 3: Implement.**
  - Validate the question: trim it; if it's empty or longer than `MaxQuestionLength`, return `TypedResults.ValidationProblem` with key `question` and message `"Ask a question of up to 500 characters."`.
  - Then call `service.AskAsync(question, db.Path, ct)` and map `AnalystAnswer` to `AskResponse`. Each row becomes `AnswerChecks.Format(columns[i], row[i])`, with the full row set (≤ 500, as SqlGuard limits).
  - Catch `OperationCanceledException` when `ct.IsCancellationRequested` and return an empty result (the client is gone). Nothing else is caught.
  - Use `.WithTags("Analyst")` and a summary.
  - In `Program.cs`, after `AddAnalyst`, add `builder.Services.AddSingleton(new ReceiptsDatabase(connection.DataSource))`, and next to `MapSummaryEndpoints` add `app.MapAnalystEndpoints()`.

- [ ] **Step 4: Run, expect PASS**, then the full `dotnet test`. Expect everything passes (444 + new).

- [ ] **Step 5: Commit** `Analyst: POST /api/analyst/ask (main app only)`.

### Task 2: `GET /api/analyst/usage`

**Files:**
- Create: `src/ReceiptExtractor.Api/Analyst/AnalystUsage.cs`
- Modify: `src/ReceiptExtractor.Api/Endpoints/AnalystEndpoints.cs`
- Test: `tests/ReceiptExtractor.Tests/AnalystUsageTests.cs`, `AnalystEndpointsTests.cs`

**Interfaces:**
- Consumes: `LlmCallLog.Since(DateTimeOffset)`, `LlmCall`, `Manila.Today(TimeProvider)` (existing).
- Produces:
  - `public sealed record UsageSummary(int Days, int Calls, int CacheHits, double CacheHitRate, IReadOnlyList<TierShare> ByTier, int Escalations, int Fallbacks, int Failures, decimal CostUsd, IReadOnlyList<UsageDay> PerDay)`
  - `public sealed record TierShare(string Tier, int Calls, double Share)`
  - `public sealed record UsageDay(DateOnly Date, int Calls, decimal CostUsd)`
  - `public static UsageSummary AnalystUsage.Summarize(IEnumerable<LlmCall> calls, DateOnly today, int days)`

  What each field counts:
  - **Calls:** every `sql`/`answer` row, cache hits included. Judge rows are ignored.
  - **CacheHits:** rows with `CacheHit`. `CacheHitRate` = CacheHits / Calls, or 0 when there are no calls.
  - **ByTier:** non-cache rows grouped by `Tier`, with Share = tier calls / non-cache calls, ordered by calls descending.
  - **Escalations / Fallbacks:** `RoutingReason` starting `"escalated"` / `"fallback"`.
  - **Failures:** `!Success`.
  - **PerDay:** one entry per Manila date from `today - (days-1)` to `today`, zeros included, oldest first.

- [ ] **Step 1: Write the failing tests.** In `AnalystUsageTests`:
  - `Counts_cache_hits_tiers_escalations_and_cost`: 6 calls are 2 local sql, 1 local-large sql with reason "escalated: nothing found", 1 cache hit, 1 local answer, and 1 failed local sql with reason "fallback: local-large unavailable". Assert Calls 6, CacheHits 1, rate ≈ 1/6, ByTier local 4 (share 0.8) then local-large 1, Escalations 1, Fallbacks 1, Failures 1, and the cost sum.
  - `Judge_calls_are_not_usage`.
  - `Days_are_Manila_days`: a call at `2026-12-04T17:30:00Z` with today 2026-12-05 lands on 2026-12-05.
  - `Every_day_is_listed_even_without_calls`: days=7 gives 7 entries ending today.

  In `AnalystEndpointsTests`:
  - `Usage_with_no_log_file_is_zeros`.
  - `Usage_counts_an_asked_question`: ask once, then usage shows Calls ≥ 2 (sql + answer).
  - `Usage_days_out_of_range_is_a_validation_problem`: `days=0` and `days=366` give 400 on `days`. The default is 30.

- [ ] **Step 2: Run, expect FAIL.** Compile error: `AnalystUsage` doesn't exist yet.

- [ ] **Step 3: Implement.**
  - `Summarize` is as defined above. Manila date = `TimeZoneInfo.ConvertTime(at, Manila zone)`; reuse the zone the `Manila` helper already uses.
  - The endpoint reads `log.Since(start of the first day in Manila, as UTC)` and returns `Summarize(...)`.
  - `days` must be 1..365.

- [ ] **Step 4: Run, expect PASS**, then the full `dotnet test`.

- [ ] **Step 5: Commit** `Analyst: GET /api/analyst/usage`.

### Task 3: Ask page and usage section (web)

**Files:**
- Modify: `web/src/api.ts`: types `AnalystAnswer`, `AnalystUsage`, `ANALYST_EXAMPLES`, `askAnalyst`, `getAnalystUsage`.
- Create: `web/src/pages/AskPage.tsx`
- Modify: `web/src/App.tsx` (route `/ask`, NavLink "Ask" between Receipts and + Add), `web/src/index.css` (`.ask-*` styles in the file's existing style).
- Modify: `web/src/demo/demoApi.ts`: stubs so `typeof httpApi` still type-checks. `askAnalyst` returns the needs-the-app answer and `getAnalystUsage` returns empty; Task 4 replaces the stubs.

**Interfaces:**
- Produces, in `api.ts`:
  - `export const ANALYST_EXAMPLES: readonly string[]`, the 4 questions in Decision 5, in that order.
  - `export interface AnalystAnswer`, mirroring `AskResponse` in camelCase.
  - `export interface AnalystUsage`, mirroring `UsageSummary` with dates as `YYYY-MM-DD` strings.
  - `askAnalyst(question: string, signal?: AbortSignal): Promise<AnalystAnswer>`
  - `getAnalystUsage(days = 30): Promise<AnalystUsage>`

- [ ] **Step 1: Write the failing test.** In a new `web/src/ask.test.ts`, test `answerParagraphs(text)`, which splits on blank lines and trims: `"A\n\nB"` gives `["A","B"]`, and `"A"` gives `["A"]`. Also test `analystBadge(a)`:
  - `{model:'local:qwen3-vl:8b-instruct', sqlCached:true, answerCached:true, costUsd:0, latencyMs:1234}` gives `"qwen3-vl:8b-instruct · cached · $0.00 · 1.2 s"`;
  - with only `sqlCached`, the text contains `SQL cached`;
  - with neither, it contains no "cached".

  The badge format is: model without the tier prefix, then the cache text if any, then `$<cost to 2 dp>`, then seconds to 1 dp.

  Both helpers go in `web/src/ask.ts`.

- [ ] **Step 2: Run `npm test`, expect FAIL.** `ask.ts` doesn't exist yet.

- [ ] **Step 3: Implement.**
  - `ask.ts` helpers.
  - `api.ts` client methods: POST JSON, abortable.
  - `AskPage`:
    - A form with a textarea (maxLength 500) and an Ask button (disabled while empty or waiting).
    - Example buttons fill the box and ask.
    - While waiting, the exact Thinking line.
    - The answer as paragraphs, with "failed"/"refused" styled as a notice (`notice-warn`).
    - The interpretation in a muted line ("I looked for: …").
    - `<details><summary>SQL</summary><pre>` for the SQL.
    - The result table (columns as headers, at most 500 rows, "first 500 rows" note when `truncated`).
    - The badge.
    - An abort on unmount.
  - Usage section (hidden when `IS_DEMO`), fetched on mount and after each answer. It shows calls, cache hit %, the per-tier shares, escalations, and total cost, plus a per-day row of small bars like the Dashboard history (CSS bars, no chart library).
  - Demo stubs in `demoApi.ts`.

- [ ] **Step 4: Run** `npm test && npm run lint && npm run build && npm run build:demo`, expect all green.

- [ ] **Step 5: Check in the browser.** Start the API (Development, :5036) and `npm run dev`, then open `/ask` in the preview.
  - Ask an example question (Ollama running) and read the answer, SQL, table and badge.
  - Ask a question with Ollama stopped (or with `Analyst:Local:BaseUrl` pointing at a dead port) and see the failed notice.
  - Check that Usage updates.
  - Take a screenshot as proof.

  If Ollama isn't available, record that in the ledger and check only the failed path.

- [ ] **Step 6: Commit** `Analyst: Ask page with SQL, results table and usage`.

### Task 4: Demo-site answers

**Files:**
- Create: `web/src/demo/analystAnswers.ts`, `web/src/demo/analystAnswers.test.ts`
- Modify: `web/src/demo/demoApi.ts` (replace the Task 3 stubs)

**Interfaces:**
- Consumes: `ANALYST_EXAMPLES`, `AnalystAnswer` (Task 3), `periodFor`/`addDays` (`demo/periods.ts`), `formatPeso`, `todayIso`.
- Produces:
  - `export const NEEDS_APP = 'The analyst needs the app running on your PC.'`
  - `export function demoAnswer(question: string, receipts: Receipt[], today: string): AnalystAnswer`

  The question is matched after trimming, lower-casing and dropping trailing punctuation, like `AnalystCache`'s normalization. Only Confirmed receipts with a date count.

  Each example gets fixed SQL over `v_receipts` (what the analyst would write), an interpretation, formatted rows, and a template answer:
  1. Last month total. Columns `total_php`, `receipt_count`.
  2. Top 5 merchants. Columns `merchant`, `total_php`, ordered by total descending, then merchant.
  3. Last month by category. Columns `category`, `total_php`, descending.
  4. Food this year. Columns `total_php`, answered in Filipino ("Ngayong taon, ₱X ang nagastos mo sa Food.").

  `model: 'demo'` and every other badge field zero/false. An unknown question gives `failed: true`, `answer: NEEDS_APP`, and empty rows. With no matching receipts, the answer is the analyst's `I didn't find any receipts matching that.` and empty rows.

- [ ] **Step 1: Write the failing tests** in `analystAnswers.test.ts`, using a fixed receipt list and `today = '2026-12-05'`:
  - each of the 4 examples gives the expected rows (hand-computed in the test);
  - case and trailing "?" don't matter;
  - NeedsReview and undated receipts are ignored;
  - an unknown question gives `NEEDS_APP` with `failed`;
  - an empty month gives the nothing-found answer;
  - `ANALYST_EXAMPLES.every(q => demoAnswer(q, …).failed === false)`, which keeps the page's examples and the demo in sync.

- [ ] **Step 2: Run `npm test`, expect FAIL** (no module).

- [ ] **Step 3: Implement** `analystAnswers.ts`. Wire `demoApi.askAnalyst` to `later(() => demoAnswer(q, load(), todayIso()))`, using the existing `later` delay helper.

- [ ] **Step 4: Run** `npm test && npm run lint && npm run build:demo`. Then check `/ask` in the demo build (`npm run preview` after `build:demo`): an example answers, a free question gives NEEDS_APP, and Usage is hidden. Take a screenshot.

- [ ] **Step 5: Commit** `Demo site: the Ask page answers its example questions`.

### Task 5: Docs and sync notes

**Files:** `docs/development.md` (endpoints, Ask page, demo answers, project structure entries), `CLAUDE.md` (analyst bullet: endpoints + `demo/analystAnswers.ts` kept in step with `ANALYST_EXAMPLES`, never in LiveDemo), `ROADMAP.md` (check M7), `README.md` (status line + "Last updated"; the full analyst write-up is M8).

- [ ] **Step 1:** Write the docs changes. Run `dotnet test` and `cd web && npm test` one last time.
- [ ] **Step 2: Commit** `Analyst M7: docs, roadmap`.
