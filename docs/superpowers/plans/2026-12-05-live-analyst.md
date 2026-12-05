# Live Analyst Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** While the live demo runs, the demo site's Ask page answers any question over the visitor's own demo receipts,
with the app's AnalystService on an in-memory copy, keeping nothing on the PC.

**Architecture:** Two seams (`IAnalystCache`, `ILlmCallLog`) and a second connection source
(`AnalystConnection.FromReceipts`) let the one AnalystService run file-free. The live demo registers it through
`AddLiveAnalyst` (8B only, no files) and maps `POST /api/ask`, sharing ReadGate's GPU line with photos. The browser's
`demoApi.askAnalyst` sends questions there while the PC is on and falls back to `analystAnswers.ts` otherwise.

**Tech Stack:** ASP.NET Core (.NET 10) minimal APIs, Microsoft.Data.Sqlite, xUnit; React + TypeScript, vitest.

**Spec:** `docs/superpowers/specs/2026-12-05-live-analyst-design.md`

## Global Constraints

- One AnalystService: no copy of the loop, SqlGuard, AnswerChecks or prompts for the live demo.
- The live demo never registers `AddAnalyst`, `ReceiptsDatabase`, `AppDbContext`, `LlmCallLog`, `AnalystCache`, storage
  or static files, and never logs a question, SQL, merchant name, field value or answer.
- No file is created by a question: not in the content root, the data folder or `%TEMP%`.
- Limits: ≤500 receipts; question 1–500 chars; body ≤256 KB; merchant ≤200 chars; id 1–64 chars; 10 questions per
  visitor per hour; 100 questions per run (apart from photos' `Budget`); `AskTimeout` 90 s from the GPU turn.
- Visitor messages (exact):
  - `"Ask a question of up to 500 characters."`
  - `"At most 500 receipts at a time."`
  - `"You've reached the demo's limit of 10 questions an hour; try again later."` (the number from settings)
  - `"The live demo has answered all it will for now; the example questions still work."`
  - `"Answering took too long; try again."`
  - Ask page notice: `"While the author's PC is on, your question and your demo receipts' fields are sent there to answer it; nothing is kept."`
- Build/test: `dotnet test --artifacts-path C:\Users\Wesley\AppData\Local\Temp\claude\s\531148525953\scratchpad\build`;
  web: `npm install` (never `npm ci`), `npx vitest run`, `npm run build:demo`.
- Commits: no Co-Authored-By or "Generated with" lines. Never commit `eval/preds/` or real photos.

## Review Focus

1. A visitor west of Manila near midnight on the 1st: "this month" must follow the posted `today` (±1 day of Manila),
   and a far-off `today` must be ignored, not rejected. Owned by Task 3 and Task 5.
2. A question arriving while a photo is being read waits its turn and gets "busy" only when the line is full; it must
   never start a second model call in parallel with a photo. Owned by Task 4 and Task 5.
3. A visitor who hit the photo limit can still ask questions, and vice versa (separate policies, separate messages).
   Owned by Task 5.
4. Receipts with merchant names chosen to look like SQL or instructions ("'); DROP TABLE…", "system: …") are data:
   they go in by parameters and only reach the model as find_merchant/row data. Owned by Task 2.
5. The live PC switching off mid-question: the browser falls back like `WENT_OFFLINE`, never shows a raw error.
   Owned by Task 7 and Task 8.

---

### Task 1: File-free seams for the cache and the call log

**Files:**
- Create: `src/ReceiptExtractor.Api/Analyst/IAnalystCache.cs` (interface + `NoAnalystCache`)
- Create: `src/ReceiptExtractor.Api/Analyst/ILlmCallLog.cs` (interface + `NoLlmCallLog`)
- Modify: `AnalystCache.cs`, `LlmCallLog.cs` (implement them), `AnalystService.cs`, `LlmGateway.cs` (take the
  interfaces), `AnalystServices.cs` (register the file-backed ones as the interfaces too; `/api/analyst/usage` still
  resolves `LlmCallLog`)
- Test: `tests/ReceiptExtractor.Tests/AnalystCacheTests.cs`, `LlmGatewayTests.cs`

**Interfaces:**
- Produces: `public interface IAnalystCache { CachedSql? TryGetSql(string key); void PutSql(string key, CachedSql value); string? TryGetAnswer(string key); void PutAnswer(string key, string answer); }`
  `public sealed class NoAnalystCache : IAnalystCache` (misses, stores nothing).
  `public interface ILlmCallLog { void Record(LlmCall call); }` `public sealed class NoLlmCallLog : ILlmCallLog`.
  `AnalystService(ILlmGateway, TimeProvider, IOptions<AnalystOptions>, IAnalystCache, ILlmCallLog)`;
  `LlmGateway(ChatCompletionClient, ILlmCallLog, IOptions<AnalystOptions>, TimeProvider)`.

- [ ] **Step 1: Write failing tests** — `NoAnalystCache_never_hits`: after `PutSql("k", …)` and `PutAnswer("k", "a")`,
  `TryGetSql("k")` and `TryGetAnswer("k")` are null. `Gateway_with_NoLlmCallLog_creates_no_file`: an `LlmGateway` with
  `NoLlmCallLog` and a stub client completes a call; the test's temp folder stays empty.
- [ ] **Step 2: Run** `dotnet test … --filter "FullyQualifiedName~AnalystCacheTests|FullyQualifiedName~LlmGatewayTests"` — FAIL (types missing).
- [ ] **Step 3: Implement** the interfaces and change the constructors; `AddAnalyst` adds
  `services.AddSingleton<IAnalystCache>(sp => sp.GetRequiredService<AnalystCache>())` and the same for `ILlmCallLog`
  (keep the concrete registrations).
- [ ] **Step 4: Run the whole suite** — all PASS (existing tests construct with the concrete types, which still fit).
- [ ] **Step 5: Commit** `Analyst: cache and call log behind interfaces, with do-nothing versions`

### Task 2: `AnalystConnection.FromReceipts`

**Files:**
- Create: `src/ReceiptExtractor.Api/Analyst/AnalystReceipt.cs`
- Modify: `src/ReceiptExtractor.Api/Analyst/AnalystConnection.cs`
- Test: `tests/ReceiptExtractor.Tests/AnalystConnectionTests.cs`, `SqlGuardTests.cs`

**Interfaces:**
- Produces: `public sealed record AnalystReceipt(string Id, string Status, string? Merchant, DateOnly? Date, decimal? Total, decimal? VatAmount, decimal? VatableSales, decimal? VatExemptSales, decimal? Discount, decimal? ServiceCharge, string? Category);`
  `public static AnalystConnection AnalystConnection.FromReceipts(IReadOnlyList<AnalystReceipt> receipts)`.

- [ ] **Step 1: Write failing tests** in `AnalystConnectionTests`:
  - `FromReceipts_matches_Open`: the same receipts (confirmed, undated confirmed, NeedsReview, Failed, aliased merchants
    like "Jollibee"/"JOLLIBEE FOODS") written to an `AnalystTestDb` and passed to `FromReceipts` give equal rows from
    `SELECT * FROM v_receipts ORDER BY receipt_id` and `SELECT * FROM v_merchants ORDER BY merchant`, equal
    `UnconfirmedCount` and `UndatedCount`.
  - `FromReceipts_is_query_only`: `INSERT INTO temp.v_receipts …` on its connection throws `SqliteException`.
  - `FromReceipts_has_every_column_the_views_read`: every `r.<Column>` in `AnalystResources.ViewsSql` is a column of
    `main.Receipts` (`PRAGMA main.table_info(Receipts)`).
  - `Merchant_names_are_data`: a receipt with merchant `"'); DROP TABLE Receipts; --"` comes back unchanged in
    `v_receipts.merchant_as_printed`.
- [ ] **Step 2: In `SqlGuardTests`,** move the `Attack_is_blocked` inline cases into `public static TheoryData<string> Attacks`
  used by both `Attack_is_blocked` and a new `Attack_is_blocked_in_memory` (runs `SqlGuard.Run` on a `FromReceipts`
  connection with two receipts; asserts blocked, the row count of `v_receipts` unchanged and no `copy.db` in the
  current directory or the temp folder).
- [ ] **Step 3: Run** the two classes — FAIL (no `FromReceipts`).
- [ ] **Step 4: Implement.** `FromReceipts` opens `new SqliteConnection("Data Source=:memory:")` (no `Mode=Memory`, no
  shared cache), creates `main.Receipts` with columns `Id, Status, Merchant, Date, Total, VatAmount, VatableSales,
  VatExemptSales, Discount, ServiceCharge, Category` (TEXT, money as invariant-culture decimal strings like EF; dates
  `yyyy-MM-dd`), inserts with parameters in one transaction, then calls the same private `Prepare(connection)` that
  `Open` now uses for everything after `connection.Open()`.
- [ ] **Step 5: Run** — PASS; then the whole suite.
- [ ] **Step 6: Commit** `Analyst: an in-memory connection from posted receipts (same views, same guard)`

### Task 3: AnalystService over any connection, with an optional today

**Files:**
- Modify: `src/ReceiptExtractor.Api/Analyst/AnalystService.cs`
- Test: `tests/ReceiptExtractor.Tests/AnalystServiceTests.cs`

**Interfaces:**
- Consumes: Task 1 constructor, Task 2 `FromReceipts`.
- Produces: `Task<AnalystAnswer> AskAsync(string question, Func<AnalystConnection> open, CancellationToken ct, DateOnly? today = null)`;
  `AskAsync(string question, string databasePath, CancellationToken ct)` stays and calls it with `() => AnalystConnection.Open(databasePath)`.

- [ ] **Step 1: Write failing tests:**
  - `Answers_over_posted_receipts`: `ScriptedGateway` (a `run_sql` summing `total_php` for category Food, then an answer
    with the sum) over `FromReceipts` with two Food receipts (₱120.50, ₱79.50) and one NeedsReview; answer contains
    `₱200.00` and the review line "1 receipt is still waiting for review and isn't counted.", `Failed` false.
  - `Today_overrides_Manila`: with the clock pinned to 2026-12-01 00:30 Manila and `today: 2026-11-30`, the first
    request's user message contains `"today": "2026-11-30"`.
  - `File_free_service_creates_no_file`: with `NoAnalystCache`/`NoLlmCallLog` and the current directory set to an empty
    temp folder, a full ask leaves it empty.
- [ ] **Step 2: Run** — FAIL.
- [ ] **Step 3: Implement** the overload; `var today = todayOverride ?? Manila.Today(time)` (used for the context and the SQL cache key).
- [ ] **Step 4: Run** the class, then the whole suite — PASS.
- [ ] **Step 5: Commit** `Analyst: ask over any connection, with the asker's today`

### Task 4: ReadGate kinds

**Files:**
- Modify: `src/ReceiptExtractor.Api/LiveDemo/ReadGate.cs`, `LiveDemoOptions.cs`
- Test: `tests/ReceiptExtractor.Tests/ReadGateTests.cs`

**Interfaces:**
- Produces: `public enum Work { Photo, Question }`; `Task<Result> WaitTurnAsync(Work kind, CancellationToken ct)`
  (photo callers pass `Work.Photo`); `int Left(Work kind)`. `LiveDemoOptions`: `QuestionsPerVisitorPerHour = 10`,
  `QuestionBudget = 100`, `AskTimeout = TimeSpan.FromSeconds(90)`.

- [ ] **Step 1: Write failing tests:** `Questions_and_photos_share_one_line` (a held photo turn makes a question wait;
  releasing it lets the question in); `Each_kind_has_its_own_budget` (Budget 1, QuestionBudget 1: one photo then
  another photo → BudgetUsed, a question still gets a turn); `Waiting_counts_both_kinds` (MaxWaiting 1: photo reading,
  question waiting, a third of either kind → Busy).
- [ ] **Step 2: Run** — FAIL. **Step 3: Implement** (one semaphore and `_inLine`, a `_used` counter per kind).
- [ ] **Step 4: Run** ReadGateTests and LiveDemoTests — PASS. **Step 5: Commit** `Live demo: questions share the GPU line, with their own budget`

### Task 5: `POST /api/ask` on the live demo

**Files:**
- Create: `src/ReceiptExtractor.Api/LiveDemo/LiveAsk.cs` (request records + `Check`), `src/ReceiptExtractor.Api/LiveDemo/LiveAnalyst.cs` (`AddLiveAnalyst`)
- Modify: `LiveDemoApp.cs`, `LiveDemoEndpoints.cs`, `Analyst/AnalystServices.cs` (extract the local-tier `PostConfigure`
  into `internal static void UseOllamaForLocal(AnalystOptions o, OllamaOptions ollama)` used by both),
  `Endpoints/AnalystEndpoints.cs` (move the response mapping to `public static AskResponse AskResponse.From(AnalystAnswer)`)
- Test: `tests/ReceiptExtractor.Tests/LiveDemoTests.cs`, new `tests/ReceiptExtractor.Tests/LiveAskTests.cs`

**Interfaces:**
- Consumes: Tasks 1–4.
- Produces: `public sealed record LiveAskReceipt(string? Id, string? Status, string? Merchant, DateOnly? Date, decimal? Total, decimal? VatAmount, decimal? VatableSales, decimal? VatExemptSales, decimal? Discount, decimal? ServiceCharge, string? Category);`
  `public sealed record LiveAskRequest(string? Question, DateOnly? Today, IReadOnlyList<LiveAskReceipt>? Receipts) { (LiveAskInput? Valid, Dictionary<string,string[]> Errors) Check(DateOnly manilaToday); }`
  `public sealed record LiveAskInput(string Question, DateOnly Today, IReadOnlyList<AnalystReceipt> Receipts);`
  `IServiceCollection AddLiveAnalyst(this IServiceCollection, IConfiguration)`.
  `LiveStatus(string Model, int? PerVisitorPerHour, int? QuestionsPerVisitorPerHour)`.
  JSON names (camelCase): `question`, `today`, `receipts[].id/status/merchant/date/total/vatAmount/vatableSales/vatExemptSales/discount/serviceCharge/category`.

- [ ] **Step 1: Write failing `LiveAskTests` (pure `Check`)** — theory rows with the error key and exact message:
  empty/501-char question → `question`; 501 receipts → `receipts` "At most 500 receipts at a time."; duplicate id,
  empty id, 65-char id → `receipts`; status `"Deleted"` → `receipts`; confirmed with total 0, category "Toys",
  discount −1, 201-char merchant → `receipts`; a NeedsReview row with total −5 is accepted (fields ignored);
  confirmed with null date accepted; `today` 2 days off Manila → `Valid.Today == manilaToday`, 1 day off → kept;
  merchant `"  Jollibee   Ayala "` → `"Jollibee Ayala"` (MerchantRules).
- [ ] **Step 2: Write failing `LiveDemoTests`** (register a `ScriptedGateway`, or a held variant, as `ILlmGateway` in
  `configure`; helper `Ask(question, receipts, visitor, today)` posting JSON with the `Origin` header):
  - `Answers_a_question_over_the_posted_receipts` — 200, `answer` contains the summed total, `sql` not null.
  - `Rejects_receipts_the_app_would_reject` — 400 with the field's message, and no model request made.
  - `Questions_have_their_own_hourly_limit` — with `--LiveDemo:QuestionsPerVisitorPerHour=1`: 2nd question → 429 with
    the question message; a photo from the same visitor still 200; another visitor's question 200.
  - `Photo_limit_keeps_its_own_message` — `PerVisitorPerHour=1`: 2nd photo → the photo `OverLimit` text.
  - `Stops_answering_when_the_question_budget_is_used` — `QuestionBudget=1` → 429 with the budget message.
  - `Waits_for_a_photo_being_read` — extractor held: a question isn't answered until it's released (no gateway request
    before release); with `MaxWaiting=0` it's 503 `Busy`.
  - `Gives_up_on_a_slow_answer` — held gateway, `--LiveDemo:AskTimeout=00:00:01` → 504 "Answering took too long; try again."
  - `Preflight_allows_json_from_the_demo_site` — OPTIONS with `Access-Control-Request-Method: POST`,
    `Access-Control-Request-Headers: content-type` → allows the origin and `content-type`.
  - `A_question_keeps_nothing` — the real `LlmGateway` with the `analyst` HttpClient stubbed (`StubHttpClientFactory`)
    answering run_sql then answer: after the question, `_root` is empty, no new `ASPNETCORE_*.tmp` and no `*.db` in
    the temp folder; services resolve no `ReceiptsDatabase`, `AppDbContext`, `LlmCallLog`, `AnalystCache`.
  - `Logs_no_question_text` — with a capturing logger provider: the log has the visitor code and receipt count, and
    neither the question nor the merchant name.
  - `Says_the_question_limit` — `GET /api/live` has `questionsPerVisitorPerHour: 10`.
  - Keep `Analyst_ask_is_not_there` and `Nothing_else_is_there` (`/api/analyst/*` still 404).
- [ ] **Step 3: Run** both classes — FAIL.
- [ ] **Step 4: Implement.**
  - `AddLiveAnalyst`: `TimeProvider` (TryAdd), `AnalystOptions` from config with `PostConfigure`:
    `Routing = ["local"]`, `Cache.Enabled = false`, `UseOllamaForLocal`; the options validator; named `analyst`
    HttpClient with infinite timeout; `ChatCompletionClient`; `ILlmCallLog → NoLlmCallLog`;
    `IAnalystCache → NoAnalystCache`; `LlmGateway` as `ILlmGateway`; `AnalystService`.
  - CORS policy adds `.WithHeaders("content-type")`.
  - Rate limiter: policy `LiveDemoEndpoints.QuestionPolicy` keyed by visitor IP with `QuestionsPerVisitorPerHour`;
    `OnRejected` picks the message by `context.HttpContext.Request.Path` (`/api/ask` → `QuestionLimit(n)`, else
    the existing photo branch).
  - Endpoint `MapPost("/api/ask", Ask).RequireRateLimiting(QuestionPolicy).WithMetadata(new RequestSizeLimitAttribute(256 * 1024))`:
    `Check` → `gate.WaitTurnAsync(Work.Question)` (Busy 503 / budget 429) → timeout token
    `CancelAfter(AskTimeout)` → `analyst.AskAsync(q, () => AnalystConnection.FromReceipts(rows), timeout.Token, today)`
    → `Ok(AskResponse.From(answer))`; `OperationCanceledException` when not the visitor's → 504; visitor gone → `Empty`.
    Log: `"Answered a question for visitor {Visitor} over {Count} receipts in {Seconds}s ({Attempts} attempts, refused {Refused}, failed {Failed}); {Left} of {Budget} questions left"`.
  - Startup console line also names the question budget.
- [ ] **Step 5: Run** LiveDemoTests, LiveAskTests, AnalystEndpointsTests, then the whole suite — PASS.
- [ ] **Step 6: Commit** `Live demo: POST /api/ask answers questions over the visitor's receipts, keeping nothing`

### Task 6: Real-model check of the live ask

- [ ] **Step 1:** With Ollama running, start `dotnet run --project src/ReceiptExtractor.Api -- --urls http://localhost:5090 --LiveDemo:Enabled=true`
  in the background and POST a question with ~20 made-up receipts (e.g. "How much did I spend on food this month?").
  Expected: 200, `failed: false`, a peso figure equal to the sum of those receipts; no new files in the API folder,
  data folder or `%TEMP%` (compare listings before/after). Stop the process. Not committed; report the result.

### Task 7: `liveReader.ask`

**Files:** Modify `web/src/demo/liveReader.ts`; Test `web/src/demo/liveReader.test.ts`

**Interfaces:**
- Produces: `LiveStatus.questionsPerVisitorPerHour?: number | null`;
  `export interface LiveReceipt { id: string; status: ReceiptStatus; merchant?: string | null; date?: string | null; total?: number | null; vatAmount?: number | null; vatableSales?: number | null; vatExemptSales?: number | null; discount?: number | null; serviceCharge?: number | null; category?: Category | null }`;
  `LiveReader.ask(question: string, receipts: LiveReceipt[], today: string, signal?: AbortSignal): Promise<AnalystAnswer>`;
  `export class LiveRejected extends Error` (thrown for a 400, so demoApi can fall back).

- [ ] **Step 1: Failing tests:** posts JSON `{question, today, receipts}` to `${base}/api/ask`; returns the parsed
  answer; a 429 throws the service's `detail`; a 400 throws `LiveRejected`; a network error throws `WENT_OFFLINE` and
  makes `status()` return null; a non-JSON 502 throws `WENT_OFFLINE`.
- [ ] **Step 2: Run** `npx vitest run src/demo/liveReader.test.ts` — FAIL. **Step 3: Implement** (reuse `reason`).
- [ ] **Step 4: Run** — PASS. **Step 5: Commit** `Demo site: the live reader can ask the author's PC`

### Task 8: `demoApi.askAnalyst` routing

**Files:** Modify `web/src/demo/demoApi.ts`; Test `web/src/demo/demo.test.ts`

**Interfaces:** Consumes Task 7. Produces `export const liveAsks = async (): Promise<boolean>` (true when `liveStatus()` is non-null and `'questionsPerVisitorPerHour' in status` — the key is there, null or not, only on a PC that has `/api/ask`).

- [ ] **Step 1: Failing tests:**
  - live on: `askAnalyst("Where did I spend most?")` sends to `reader.ask`; the payload has confirmed receipts with
    fields, a NeedsReview receipt as `{id, status}` only, and no `live`, `model`, `readyAt`, `imageUrl` keys; `today`
    is `todayIso()`; the PC's answer is returned.
  - live off: an example question gets `demoAnswer`'s answer; another question gets `NEEDS_APP`.
  - `WENT_OFFLINE` or `LiveRejected` → same as off.
  - another error (e.g. the limit message) on a non-example → rejects with that message; on an example → `demoAnswer`.
  - a PC without `/api/ask` (status lacks `questionsPerVisitorPerHour`) → off path.
- [ ] **Step 2: Run** `npx vitest run src/demo/demo.test.ts` — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** `Demo site: any question goes to the author's PC while it's on`

### Task 9: Ask page notice and banner

**Files:** Modify `web/src/pages/AskPage.tsx`, `web/src/demo/DemoParts.tsx`, export a hook `useLiveAsks()` from
`DemoParts.tsx` (`liveAsks()` once on mount); Test: `web/src/ask.test.ts` if it covers page text, else none.

- [ ] **Step 1:** On the demo, while `useLiveAsks()` is true, render the Global Constraints notice above the question
  box and an empty state saying any question works; otherwise the current example-only text. Usage stays `!IS_DEMO`.
  Banner (live on) adds that questions are answered on the author's PC too.
- [ ] **Step 2:** `npx tsc -b` and `npx vitest run` — PASS; `npm run build:demo` succeeds.
- [ ] **Step 3:** Preview the demo build with a stub live server is not needed; check the off state renders as before
  in the browser preview (`npm run dev:demo` or the existing launch config) and screenshot it.
- [ ] **Step 4: Commit** `Demo site: the Ask page says when questions go to the author's PC`

### Task 10: Docs and rules

**Files:** `docs/live-demo.md` (what visitors can ask, what's sent, limits, known issue: the fake "system:" note
gets "nothing found" without the 14B), `docs/development.md`, `README.md` (demo-site section, "Last updated"),
`CLAUDE.md` (AddAnalyst rule → "AddAnalyst is for the app only; the live demo uses AddLiveAnalyst, which has no files
(analyst.db, the call log and the caches are files)"; `/api/ask` and demoApi sync; `liveAsks`), `ROADMAP.md`
(new checked item under the live demo), `scripts/live-demo.ps1` header comment.

- [ ] **Step 1:** Edit the files. **Step 2:** Full `dotnet test` and `npx vitest run` — PASS.
- [ ] **Step 3: Commit** `Docs: the live demo answers questions`

### Task 11: PR

- [ ] Push `feature/live-analyst` (`git push -u origin feature/live-analyst`), open the PR (no attribution lines),
  bind it, turn on Auto-fix.
