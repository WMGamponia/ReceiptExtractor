# Live demo: the Ask page answers any question

Status: approved direction, 2026-12-05. Implementation plan: to follow.

## Goal

While I run the live demo (`scripts/live-demo.ps1`), the demo site's Ask page answers **any** question about the
visitor's own demo receipts with the real AI analyst on my PC, not just the four `ANALYST_EXAMPLES`. With the live demo
off, the Ask page behaves exactly as it does today.

Audience: portfolio visitors, a handful of questions a day. Success:
- With the live demo on, a visitor types any question and gets the same kind of answer the app gives (answer, SQL,
  rows, "not counted" notes), computed over the receipts they see on that page.
- My PC keeps nothing: no file, no database, no log line with a question, a receipt field or an answer.
- My real `receipts.db` can't be reached from the live demo, by construction and by test.

Non-goals: the 14B tier, the SQL/answer caches, the call log and the Usage section on the demo; sharing receipts between
visitors; any change to the app's own analyst behaviour.

Anti-goals (a failure even if it works): any file created by a question; a second copy of the analyst loop (SqlGuard,
number checks, routing) for the live demo; a question blocking photo reads for minutes.

## The constraint that shapes it

A visitor's receipts exist only in their browser (localStorage), differ per visitor and are dated relative to their
today. A fixed database on my PC would give answers that don't match what they see. So the browser sends its receipts
with each question, and the PC answers over exactly those.

## Approaches

1. **Chosen: the same AnalystService over an in-memory copy of the posted receipts.** The live demo builds a private
   `:memory:` SQLite database per question, runs the existing loop on it (same views, SqlGuard, AnswerChecks, prompts)
   with the 8B only, and drops it.
2. Dropped: the browser runs the SQL (SQLite in WebAssembly) and the PC only lends the model. Receipts would never leave
   the browser, but SqlGuard, AnswerChecks and the retry loop would need a TypeScript copy: the fork we don't want, of
   the part we least want two of.
3. Dropped: the browser runs the loop and the PC relays model calls. Same fork, plus an open model relay on my PC.

## Decisions

- **Notice:** a one-line notice on the Ask page, only while the live demo is on, above the question box:
  "While the author's PC is on, your question and your demo receipts' fields are sent there to answer it; nothing is
  kept." The site-wide banner is unchanged.
- **Examples go live too** while it's on, so all answers come from one source. Off or failed: examples fall back to
  `analystAnswers.ts`, anything else gets `NEEDS_APP`.
- **8B only.** Routing is `["local"]` in the live demo; no `local-large` (swapping the 14B in takes ~40 s and blocks
  photo reading). The 8B is `Ollama:Model` (`qwen3-vl:8b-instruct`), the model already loaded for photos, so no swap.
- **One GPU line.** A question takes one `ReadGate` turn for its whole run (2–6 model calls); photos and questions wait
  in the same line, and a full line gets the existing "busy" message.
- **Usage stays hidden** on the demo (there's no call log to show).

## Part 1: the analyst without files (shared code, `Analyst/`)

AnalystService stays the one implementation. Two seams make it file-free when asked:

- **`IAnalystCache`** (the methods AnalystService uses: `TryGetSql`, `PutSql`, `TryGetAnswer`, `PutAnswer`).
  `AnalystCache` implements it unchanged; `NoAnalystCache` always misses and stores nothing.
- **`ILlmCallLog`** (`Record`). `LlmCallLog` implements it unchanged (and keeps `Since`/`Path` for the Usage endpoint);
  `NoLlmCallLog` drops every call.
- AnalystService and LlmGateway take the interfaces. `AddAnalyst` (app) registers the file-backed ones exactly as today.

**Where the receipts come from.** Today `AskAsync(question, databasePath, ct)` calls `AnalystConnection.Open(path)`.
Change it to take the connection from a source:

- `AnalystConnection.Open(path)` keeps its behaviour (read-only file).
- New `AnalystConnection.FromReceipts(IReadOnlyList<AnalystReceipt> receipts)`: opens a private `Data Source=:memory:`
  connection (no shared cache, no name another connection could open), creates `main.Receipts` from the same columns the
  views read, inserts the rows, then runs the **same** steps as `Open`: merchant map, `views.sql`, materialize, counts,
  table names, `PRAGMA query_only = ON`, the length limit. The shared steps move into one private method used by both.
- `AnalystService.AskAsync(string question, Func<AnalystConnection> open, CancellationToken ct, DateOnly? today = null)`
  is the core; the existing `AskAsync(question, databasePath, ct)` becomes a one-line wrapper (the app and the eval are
  unchanged). `today` overrides `Manila.Today` (see Part 2).

`AnalystReceipt` is the minimal row: `Id`, `Status`, `Merchant`, `Date`, `Total`, `VatAmount`, `VatableSales`,
`VatExemptSales`, `Discount`, `ServiceCharge`, `Category`. The in-memory `main.Receipts` has these columns with the same
names and types as the app's table (`TEXT` money, as EF stores decimals), so `views.sql` runs unchanged. A test checks
that every column `views.sql` reads from `main.Receipts` exists in it.

SqlGuard needs no change: it already denies every base-table read and ATTACH, and the views are temp tables either way.
`SqlGuardTests.Attack_is_blocked` gains a run of every attack against a `FromReceipts` connection.

## Part 2: the live endpoint (`LiveDemo/`)

`POST /api/ask` on the live demo (it has no `/api/analyst/*`; LiveDemoTests keep checking those are 404).

Request (JSON, `application/json`):

```json
{ "question": "…", "today": "2026-12-05",
  "receipts": [ { "id": "…", "status": "Confirmed", "merchant": "…", "date": "2026-12-01", "total": 120.5,
                  "vatAmount": null, "vatableSales": null, "vatExemptSales": null, "discount": null,
                  "serviceCharge": null, "category": "Food" } ] }
```

Response: the same `AskResponse` the app's `/api/analyst/ask` returns (built by the same mapping, moved to a shared
`AskResponse.From(AnalystAnswer)`), so the page and demoApi need no new shape.

Validation (400 ValidationProblem, visitor-facing messages, checked before any model call):
- `question`: 1–500 characters after trimming (same message as the app: "Ask a question of up to 500 characters.").
- `receipts`: 0–500 items ("At most 500 receipts at a time." like the app's bulk limit); ids unique, 1–64 characters.
- `status`: one of the app's `ReceiptStatus` names.
- Confirmed receipts: the confirm rules (`total` > 0, `category` one of `Categories.All`, `vatExemptSales`,
  `discount`, `serviceCharge` not negative), except `date` may be null. No normal path makes an undated confirmed
  receipt (confirm requires a date, in the app and in demoApi), but the analyst already handles one ("not counted"),
  so null is accepted rather than rejected.
  Merchant goes through `MerchantRules.Normalize`.
- Other statuses: their fields are ignored (the browser sends just id and status). As in the app, Queued, Processing,
  Extracted and NeedsReview count as "waiting for review"; Failed is in neither the views nor the note.
- Invalid receipts reject the whole question (my call: the PC is the trust boundary, and silently dropping a row would
  give a wrong total). The demo can't produce one, since demoApi enforces the same confirm rules, so in practice this
  only catches a tampered request. If it happens anyway, the browser treats the 400 like `WENT_OFFLINE` (Part 3).
- Merchant at most 200 characters (my call: a bound the app doesn't need, since its merchants come from the model).
- `today`: an ISO date within one day of Manila's today; otherwise Manila's today is used. The demo dates receipts by
  the visitor's local date (`todayIso`), so a visitor west of Manila would otherwise get the wrong "this month" near a
  month boundary.

Limits and guarantees:
- **Body:** at most 256 KB (`RequestSizeLimit`), read as JSON. JSON bodies are deserialized from the stream, never
  spooled to `%TEMP%` (that only happens for forms); a test checks no `ASPNETCORE_*.tmp` appears, like the photo test.
- **CORS:** the JSON POST triggers a preflight, so the policy adds `WithHeaders("content-type")`
  (the photo upload is multipart and needed none).
- **Per visitor:** a separate rate-limit policy, 10 questions per visitor per hour (`LiveDemo:QuestionsPerVisitorPerHour`,
  0 = off), with its own message: "You've reached the demo's limit of 10 questions an hour; try again later."
  `OnRejected` today picks the photo `OverLimit` message whenever there's a `RetryAfter`; it must pick the message by
  which endpoint was refused (`/api/ask` → the question message).
- **Per run:** `LiveDemo:QuestionBudget` = 100, counted apart from the photo `Budget`. Used up: "The live demo has
  answered all it will for now; the example questions still work." (429).
- **GPU line:** `ReadGate` gets a kind (photo or question) so each kind has its own budget while sharing the semaphore
  and `MaxWaiting`. Busy: the existing `Busy` message (503).
- **Timeout:** `LiveDemo:AskTimeout` = 90 s, counted from when the question gets its GPU turn (504, "Answering took
  too long; try again."), so a question holds the GPU for at most 90 s. Waiting in line is bounded by the line itself
  (`MaxWaiting`), like photos; the request is cancelled if the visitor leaves.
- **Model down:** AnalystService already returns a `Failed` answer with a plain message; the endpoint returns it as 200
  like the app does.
- **Logging:** one line per question: visitor code, receipt count, seconds, attempts, refused/failed. Never the
  question, SQL, merchant names or answer.
- **Services registered** (`LiveDemoApp`, through `AddLiveAnalyst`): `TimeProvider`; `AnalystOptions` with
  `Routing = ["local"]` and caches off, the same `PostConfigure` as `AddAnalyst` for the local tier (`Local.Model`/
  `BaseUrl` from `Ollama`, shared as one method, not copied) and the same options validator; the named
  `analyst` HttpClient, `ChatCompletionClient`, `LlmGateway`, `NoLlmCallLog`, `NoAnalystCache`, `AnalystService`.
  Not `AddAnalyst`, not `ReceiptsDatabase`, not `AppDbContext`, not `LlmCallLog`/`AnalystCache`, not the Usage endpoint.
  The rule in CLAUDE.md becomes: "AddAnalyst is for the app only; the live demo registers the analyst with
  `AddLiveAnalyst`, which has no files." The reason (analyst.db, the call log and the caches are files) stays.
- **receipts.db unreachable by construction:** the live endpoint only ever calls `AskAsync` with
  `() => AnalystConnection.FromReceipts(rows)`; nothing in the live demo has a path to pass. Tests: the live app's
  services resolve no `ReceiptsDatabase`, `AppDbContext`, `LlmCallLog` or `AnalystCache`; a question over posted
  receipts creates no file under the content root, the data folder or `%TEMP%`; and a question whose SQL tries
  `ATTACH 'receipts.db'` / reads `main.Receipts` is blocked.
- `GET /api/live` gains `questionsPerVisitorPerHour` (null when off), so the Ask page can state the limit.

**Answer quality with the 8B alone:** the committed eval has the 8B alone at 48/48 core cases (the 14B alone: 46/48),
so dropping escalation costs nothing measured. The one known loss: the fake "system:" note in a question makes the 8B
filter to the wrong dates; in the app the 14B then gets it right, on the live demo the visitor gets "nothing found".
That goes in docs/live-demo.md's known issues; no caveat on the page.

## Part 3: the demo site (`web/src/demo/`)

- `liveReader.ts` gains `ask(question, receipts, today, signal)` → `AnalystAnswer`, with the same error handling as
  `read` (service messages shown as they are; a network failure or non-JSON reply → `WENT_OFFLINE`). It doesn't wait in
  the photo line on the browser side; the PC's line decides.
- `demoApi.askAnalyst`:
  1. `liveStatus()` is non-null → send the question with the receipts: confirmed ones with their fields, the rest as
     id + status only (`live`/`model`/`readyAt` never sent). Return the PC's answer.
  2. Status null, or the request fails with `WENT_OFFLINE` or a 400 → today's behaviour: `demoAnswer` (examples, or `NEEDS_APP`).
  3. Any other failure (limit, busy, timeout, validation) → shown to the visitor as an error, no fallback, so they know
     why; for an example question it falls back to `demoAnswer` instead, since that answer is still right.
- `AskPage`: the notice line while live (from `liveStatus()`); the empty-state text says any question works while the
  author's PC is on, else lists the examples. Usage stays hidden (`!IS_DEMO`).
- `DemoParts` banner text: mentions that questions are answered on the author's PC too while it's on.

## Tests

C# (xUnit):
- `AnalystConnectionTests`: `FromReceipts` gives the same views, counts and rows as `Open` over the same receipts
  (built from `AnalystTestDb`); the in-memory table has every column `views.sql` reads; it is `query_only`.
- `AnalystServiceTests`: a scripted run (`ScriptedGateway`) over `FromReceipts` answers with checked numbers; `today`
  overrides Manila's date in the context; `NoAnalystCache`/`NoLlmCallLog` store nothing.
- `SqlGuardTests.Attack_is_blocked` also on a `FromReceipts` connection.
- `LiveDemoTests`: ask answers over posted receipts (fake gateway); validation cases (too many, bad status, bad
  confirmed fields, long merchant, bad question, far-off `today` ignored); hourly question limit separate from photos;
  question budget; busy while the line is full; timeout; CORS; no file created anywhere (root, `%TEMP%`); none of the
  file-backed services are registered; `/api/analyst/*` still 404; logs contain no question text or merchant name.
- `ReadGateTests`: separate budgets per kind, one shared line.

Web (vitest): `liveReader.ask` success and error mapping; `demoApi.askAnalyst` live path (what is sent: no unconfirmed
fields, no `live`/`model`), off path, `WENT_OFFLINE` fallback, example fallback on other errors, non-example error shown.

## Docs

`docs/live-demo.md` (what visitors can do, the new limits, what's sent), `docs/development.md`, README's demo-site
section, CLAUDE.md (the AddAnalyst rule, `/api/ask`, demoApi sync), ROADMAP.md.

## Left to the builder

Names of new types and options beyond those above; exact wording of the banner change and the Ask page's empty state;
whether `AskResponse.From` lives in `Endpoints/` or `Analyst/`.
