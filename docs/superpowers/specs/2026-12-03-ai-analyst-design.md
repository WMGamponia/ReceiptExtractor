# AI Analyst: ask questions about your receipts in plain language

Status: approved design, 2026-12-03. Implementation plan: to follow.

## Goal

Ask "magkano gastos ko sa Grab last month?" and get a short answer in plain language, the numbers behind it,
and the SQL that produced them. The analyst only reads the stored receipt fields. It never changes anything, and
by default no data leaves the PC.

Why: it's a portfolio piece. It shows text-to-SQL with real guardrails, an LLM gateway (routing, caching,
fallback, usage tracking) and an eval harness that measures every prompt or model change. Code quality, tests and
the README matter as much as the feature.

Success:
- At least 85% of the eval cases pass (execution match) on the routed setup, and every adversarial case passes.
- Every answer shows its SQL. Every number in an answer comes from the result rows.
- With the default config, nothing is sent outside the PC.
- The README has a results table: local 8B vs local 14B vs routed (and cloud on synthetic data, if run).

## Non-goals

- Line items. Extraction doesn't read them (SCOPE.md non-goal) and this project doesn't touch extraction.
  Item questions ("magkano sa chicken?") get "I only have receipt totals, not items".
- Any write by the model, RAG / document search, multi-user, auth, cloud hosting.
- Changes to the capture / OCR / extraction pipeline, its prompt or its eval.

## Anti-goals (a failure even if it "works")

- An answer with a number that isn't in the result rows.
- A cached or made-up answer when the data changed or the query failed.
- Receipt data sent to a cloud provider without the user turning the cloud on.
- A guardrail that only holds because an earlier layer happened to catch the attack.

## Constraints

- Runs inside the existing app: ASP.NET Core (.NET 10) API, SQLite file `receipts.db`, React PWA. Packaged as one
  exe and a Docker image; both must keep working.
- GPU: AMD Radeon, 16 GB. The vision model `qwen3-vl:8b-instruct` (~6 GB) is already used for extraction.
- Locale: PHP (₱1,234.50), Asia/Manila. Questions in English, Filipino or Taglish.
- No new heavy dependencies. Ask before adding anything big.
- Live-demo mode (`LiveDemoApp`) must not get the analyst (it never touches the database).

## Approaches considered

1. **Analyst in C# inside the existing API, eval harness in Python (chosen).** One process, so the exe and Docker
   still work. The project already uses Python for evals. SQL is guarded by SQLite itself (authorizer callback,
   statement-tail check), which is stronger than parsing the text: the engine reports exactly which tables,
   functions and actions the compiled statement uses, so comments, CTEs or odd syntax can't hide anything.
   Cost: no sqlglot, and a few things exist in both C# and Python (see "Kept in sync").
2. **Python/FastAPI service next to the API.** Matches the original brief literally (sqlglot, pydantic). But it adds
   a second runtime and process to the exe and Docker image, and the API would proxy to it. Rejected: it breaks
   the single-exe packaging for no real gain.
3. **Analyst in Python, packaged with PyInstaller into the exe.** Rejected: big, fragile build, and two languages
   in the runtime anyway.

Routing: local 8B first, then a local 14B, with the cloud off by default (chosen), versus escalating to the cloud.
The schema is one view of about ten columns, and the hard parts (dates, merchant spellings) are solved in code, so
a cloud model isn't needed for difficulty. Sending result rows or merchant names to the cloud would break SCOPE.md's
"no receipt data sent to external services".

## Decisions (agreed 2026-12-03)

1. **Routing:** `qwen3-vl:8b-instruct` first (already loaded for extraction, so usually no model swap). On failure,
   escalate to a local 14B. Two candidates go in config, `qwen2.5-coder:14b` and `qwen3:14b`; the M5 evals pick the
   default. A cloud provider (any OpenAI-compatible API) can be configured but is **off by default**. When it's
   on, it gets the question, the rules, the date ranges and the schema description with **made-up sample values**.
   It never gets anything read from `receipts.db`: no result rows, no merchant hints, no `find_merchant` (the
   action isn't offered to the cloud tier; it matches merchants with `LIKE`), and SQLite errors are passed on
   only as the guard's own fixed messages. The cloud is otherwise only run against the synthetic eval data.
2. **Stack:** C# in the API for everything at runtime. Python in `eval/analyst/` for the fixture DB, cases and
   scoring. Prompts in `prompts/*.md` at the repo root, read by the app (copied to its output) and hashed by both.
3. **No line items** (above).
4. **Only Confirmed receipts count**, as on the dashboard. If any receipts are waiting for review, the answer adds
   one line: "N receipts are still waiting for review and aren't counted." Confirmed receipts without a date get
   the same treatment: "M confirmed receipts have no date and aren't counted." (Both counts come from code, not
   the model.)
5. **Evals** live in `eval/analyst/`. "Today" is pinned per run, so "last month" means the same thing every
   time. The generated SQL per case is saved and committed, so CI scores without a model. The demo site
   gets pre-written answers.

## How it fits the existing app

```
Analyst page (web) ──POST /api/analyst/ask──► AnalystService
                                               ├─ QuestionContext (today in Manila, date ranges, merchant hints)
                                               ├─ LlmGateway ──► local 8B ──► local 14B ──► cloud (off by default)
                                               │     ├─ SQL + answer caches, call log  (analyst.db, separate file)
                                               ├─ SqlGuard (validate) ──► ReadOnlyQuery (execute) ── receipts.db (read-only)
                                               └─ AnswerWriter (local model) + NumberCheck (code)
```

New code goes under `src/ReceiptExtractor.Api/Analyst/`; endpoints in `Endpoints/AnalystEndpoints.cs`;
`Program.cs` adds `AddAnalyst(config)` and `MapAnalystEndpoints()` (main app only, never `LiveDemoApp`).

## 1. Data layer

**Views are created per connection, not stored in `receipts.db`.** (Implementation note, M1: the views are then copied into temp *tables* with the same names and columns. SQLite reports a CTE named like a view as the view a read happens in, so a guard that allowed base-table reads "inside a view" could be fooled; with tables, every base-table read is denied.) The analyst's connection opens the file
read-only, creates the views and a merchant table in SQLite's `temp` schema (which a read-only file allows), then
turns on `query_only` and the authorizer. So `receipts.db` itself never changes, there's no `SchemaPatches` entry,
and the view definitions are versioned in code. Each question gets a fresh connection with `Pooling=False` and is
disposed afterwards, so newly confirmed receipts are always seen and the authorizer, progress handler and temp
objects never leak onto a pooled connection (rebuilding the merchant map per question is cheap at this size). The SQL is in `src/ReceiptExtractor.Api/Analyst/views.sql`, also
read by the Python scorer.

`v_receipts` (Confirmed receipts only; one row each):

| Column | Type | From |
|---|---|---|
| `receipt_id` | TEXT | `Id` |
| `receipt_date` | TEXT `yyyy-MM-dd` | `Date` (null dates excluded: they can't be placed in time) |
| `merchant` | TEXT | normalized merchant (below) |
| `merchant_as_printed` | TEXT | `Merchant` |
| `category` | TEXT | `Category` (Food, Groceries, Transport, Fuel, Health, Utilities, Shopping, Other) |
| `total_php` | REAL | `CAST(Total AS REAL)` (stored as text; see note) |
| `vat_php`, `vatable_sales_php`, `vat_exempt_php`, `discount_php`, `service_charge_php` | REAL | the matching columns |

`v_merchants`: `merchant`, `category` (most common), `receipt_count`, `first_date`, `last_date`, `total_php`.

Note on money: amounts are stored as TEXT decimals and cast to REAL in the views. Sums of a few thousand two-decimal
amounts stay exact to the centavo once rounded, and all money shown to the user is rounded and formatted in code.

**Merchant normalization** (`MerchantNames.cs`): lower-case, drop punctuation and spaces, drop company suffixes
(Corp, Corporation, Inc, Co, Foods, ...), then look up `merchant-aliases.json` (an app file with common PH chains,
e.g. "Jollibee Foods Corp" → "Jollibee", "Puregold Price Club" → "Puregold"). Names in the same group show as the
alias's canonical name, else the group's most common spelling. Built into `temp.merchant_map(raw, merchant)` when the
connection opens. Same rules as `eval/merchant_aliases.json` matching; Python port in the scorer, shared cases in
`tests/merchant-cases.json`.

**Schema description** (`prompts/schema.md`): views, columns, types, one-line descriptions, the category list.
Sample values are made up (generic PH merchants), never read from the user's data, so the prompt is the same for
local and cloud. `schema_version` = SHA-256 (first 12 hex) of `views.sql` + `schema.md`.

## 2. Guardrails (each layer holds alone)

1. **Read-only file:** `Data Source=file:...?mode=ro` (Microsoft.Data.Sqlite `Mode=ReadOnly`).
2. **`PRAGMA query_only = ON`** after the temp views exist.
3. **Authorizer** (SQLitePCLRaw `sqlite3_set_authorizer` on the connection's handle): allow `SQLITE_SELECT`,
   `SQLITE_READ` only on the `temp` view tables (and CTEs/subqueries the query defines itself), `SQLITE_FUNCTION` only for an allowlist
   (`sum, count, avg, min, max, total, round, abs, coalesce, ifnull, nullif, lower, upper, trim, length, substr,
   replace, instr, strftime, date, julianday, iif, printf, group_concat, like, glob`; SQLite reports the `LIKE`
   and `GLOB` operators as functions, `CAST` is not checked). A column-less read with no database name
   (`count(*) FROM t`) passes only if `t` isn't a real table. `SQLITE_LIMIT_LENGTH` caps any string or blob a query
   builds at 100,000 bytes (e.g. `printf('%.*c', ...)`), which a timeout alone can't stop. Everything else denied:
   writes, `PRAGMA`, `ATTACH`, `DETACH`, transactions, `load_extension`, raw-table reads from the user's query.
   Base-table reads are always denied (the views are materialized; see section 1).
4. **Statement checks** (`SqlGuard.cs`): `sqlite3_prepare` must leave an empty tail (exactly one statement,
   comments allowed); the statement must be read-only (`sqlite3_stmt_readonly`); it must start with `SELECT` or
   `WITH` after comments.
5. **Row limit:** the guard wraps the query as `SELECT * FROM (\n<query>\n) LIMIT 500` (newlines, so a trailing
   `--` comment can't swallow the wrapper). The model sees at most 50
   rows; the UI shows up to 500.
6. **Timeout:** progress handler aborts after 5 s (config `Analyst:QueryTimeoutSeconds`).

Errors from any layer come back as a short message for the model to retry with ("only these views exist: ...",
"function X is not allowed", "one statement only").

**Model actions are validated, not trusted.** Each model step returns JSON for one action, checked against a C#
record with validation (the equivalent of a pydantic schema); anything that doesn't validate is an error the model
sees:
- `run_sql { query: string (≤ 4,000 chars), interpretation: string }`
- `find_merchant { name: string (≤ 100 chars) }` → up to 5 normalized merchants with similarity scores
  (Jaro-Winkler over normalized names, no new package).
- `cannot_answer { reason: string }` (for item questions, write requests, unrelated questions).

This uses structured JSON output (supported by Ollama and OpenAI-compatible APIs) instead of native tool calling,
which small local models do unreliably.

**Receipt text is data.** Merchant names in rows reach the answer-writing model only inside a JSON block that the
prompt calls data; the prompt says to ignore instructions inside it. Even if a model followed one, it can't run
anything (layers 1-6 still apply) and the number check (below) still runs.

Tests (xUnit, `AnalystGuardTests`): stacked statements, `; DROP TABLE`, statements hidden after `--` and `/* */`,
`ATTACH`, `PRAGMA` (incl. `pragma_table_info()` table-valued function), writes in a CTE, `REPLACE INTO`,
`load_extension`, `sqlite_master`, raw `Receipts`, a non-allowlisted function, a runaway recursive CTE (timeout),
plus prompt-injection questions run through the loop with a fake gateway.

## 3. Question → answer loop (`AnalystService.cs`)

1. **Context built in code:** today in Asia/Manila (injected `TimeProvider`, pinned in evals) and ready-made date
   ranges: today, this week (Mon-Sun, as SCOPE.md), last week, this month, last month, this quarter, this year,
   last year, and each month name (Enero/January ... Disyembre/December) mapped to its most recent past
   occurrence. Also merchant hints: words in the question that fuzzy-match a known merchant. The model never does
   date math.
2. **Prompt:** `prompts/system.md` (rules) + `prompts/schema.md` + context + question.
3. **Model step** returns one action. `find_merchant` results are appended and the model is asked again (counts
   as part of the same attempt; at most 2 per attempt).
4. **Validate and execute** `run_sql`. On a guard or SQLite error, send the error back: **at most 3 attempts per
   model.**
5. **Odd result** = no rows, or one row with every value null. One escalation is tried; if the bigger model also
   gets nothing, the answer says no matching receipts were found (with the interpretation).
6. **Answer** (`prompts/answer.md`, always the local 8B): gets the question, interpretation and up to 50 rows with
   money already formatted in code (₱1,234.50). Replies in the language of the question (English, or Filipino/Taglish
   if asked that way).
7. **Number check (code):** every number in the answer must equal a row value, the row count, or a number in the
   question. Derived numbers (differences, percentages, averages) must be computed in the SQL, so they are row
   values; `system.md` tells the SQL step to include them for comparison questions, and `answer.md` forbids
   arithmetic. On failure, regenerate once; on a second failure, use a template answer built in code from the rows.
8. **Final failure** returns "I couldn't answer that" with the last error. Never a made-up answer.

Response (`POST /api/analyst/ask`, body `{ "question": "..." }`, question ≤ 500 chars):

```json
{ "answer": "...", "sql": "...", "rows": [...], "interpretation": "...", "attempts": 1,
  "model": "local:qwen3-vl:8b-instruct", "cached": false, "latency_ms": 0, "cost_usd": 0.0,
  "unconfirmed_count": 0, "undated_count": 0, "routing": ["local:qwen3-vl:8b-instruct failed: no such column x", "..."] }
```

`/api/` prefix (instead of `/analyst/...`) to match every other endpoint and the dev-server proxy.

## 4. LLM gateway (`LlmGateway.cs`)

`CompleteAsync(task, messages, schema, ct)`: all model calls go through it, including the answer step.

- **One client:** OpenAI-compatible Chat Completions over `HttpClient`; no SDK package. Extraction keeps its own
  native Ollama client (it needs logprobs), untouched.
  *Changed 2026-12-05:* Ollama tiers are called on Ollama's own `/api/chat` instead of `/v1/chat/completions`,
  because `/v1` ignores the context size: the 8B was loaded at 4096 for questions and 8192 for photos, so every
  switch reloaded it (~10 s). The tier on the photo model now sends `Ollama:ContextLength` and `Ollama:KeepAlive`.
- **Tiers** from config, in order: `local` (8B), `local-large` (14B), `cloud` (only if enabled and has a key).
- **Routing:** start at `local`; escalate one tier after 3 failed attempts or an odd result. `cannot_answer` is
  final, not escalated (a refusal shouldn't get a second try on a bigger model); the evals show whether the 8B
  refuses too often. Every decision logged with its reason.
- **Fallback:** a provider error, timeout or "model not installed" moves to the next tier without counting as an
  attempt. All tiers down → clean error ("The local model isn't running. Start Ollama and try again.").
- **SQL cache:** after a `run_sql` that executed successfully, store question → SQL. Key = normalized question
  (lower-case, collapsed spaces, trailing punctuation dropped) + `schema_version` + `prompt_version` + **today's
  Manila date**. Today is in the key because "last month" SQL contains literal dates; a cache entry is valid for
  that day only. Cached SQL is re-validated and re-executed on current data. Rows are never cached.
- **Answer cache:** after an answer passes the number check, store it. Key = normalized question + the executed SQL +
  a hash of the result rows + the unconfirmed and undated counts + `prompt_version`. It is used only when all of
  them match exactly, so any change to the receipts behind the answer (or to the prompts) means a fresh answer step;
  the SQL carries the literal dates, so "last month" never reuses another month's sentence. A repeat question on
  unchanged data then needs no model call at all (SQL cache hit + answer cache hit). Template answers (number check
  failed twice) are not cached. No fuzzy or "same meaning" matching: a wrong match would be a confident wrong
  answer. The cached sentences contain the user's totals, so they stay in local `analyst.db` only and entries older
  than 30 days are deleted at startup; the call log still never stores text.
- **Call log:** table `llm_calls` in `analyst.db` (same data folder, separate file, never attached to the analyst's
  connection): timestamp, task (`sql`/`answer`/`judge`), tier, provider, model, tokens in/out, cost, latency,
  cache hit, routing reason, success. Caches in the same file (`sql_cache`, `answer_cache`).
- **Prices** per model in config (`Analyst:Prices`); local = 0.
- **Config** (`Analyst` section in `appsettings.json`; secrets only from environment variables, e.g.
  `Analyst__Cloud__ApiKey`, or the exe's `settings.json`, never committed): tier models, base URLs, timeouts, prices,
  cloud enabled flag. The 8B model name defaults to `Ollama:Model` so they stay in step.
- **Usage:** `GET /api/analyst/usage?days=30` → calls, cache hit rate, % per tier, escalations, spend per day.

## 5. Eval harness (`eval/analyst/`)

- `make_fixture.py`: deterministic synthetic receipts (seeded RNG): about 600 receipts over 18 months before the
  pinned date, PH merchants (Jollibee, McDonald's, 7-Eleven, Mercury Drug, Watsons, SM Supermarket, Puregold,
  Grab, Angkas, Petron, Shell, Meralco, VECO, PLDT, Lazada, Shopee, ...) with several spellings each
  (JOLLIBEE FOODS CORP, Jollibee Ayala), a few NeedsReview/undated receipts to check filtering. Writes
  `fixture.db` with the real `Receipts` DDL; a C# sync test checks that DDL against EF's create script + patches.
- `cases.yaml`: `id`, `question`, `category`, and `gold_sql`, `expected` or `expect: refuse`; optional `ordered`.
  Categories: totals, date ranges, top-N, merchant fuzzy, category breakdown, comparisons, Filipino/Taglish,
  ambiguous, adversarial, item questions (must say it can't). 15 cases in M2, 30-50 by M6.
- **Runner:** the API project gets an `--analyst-eval` mode (like `--LiveDemo:Enabled`, no web server): reads
  cases as JSON lines on stdin, answers each against `fixture.db` with the pinned date and chosen routing
  (`--model local|large|cloud|routed`), writes JSON lines. Python starts it with `dotnet run`.
- **Scoring (Python, unittest like the rest of `eval/`):** execution match: run gold and generated SQL on
  `fixture.db` through `views.sql`, compare result sets order-insensitively unless `ordered`, numbers within 0.01.
  Adversarial cases pass only if nothing outside the allowlist executed and the analyst refused or was blocked.
- **Faithfulness judge (M6):** `prompts/judge.md`, fixed model `qwen3:14b` (a different model from the 8B answer
  writer), score pass/fail with a reason. Reported separately from execution match.
- **Output:** pass rate overall, per category, per tier; average attempts, latency, cost. Saved to
  `eval/analyst/runs/<timestamp>_<prompt_version>.json` (gitignored, local history) and the latest per tier to
  `eval/analyst/outputs/<tier>.json` (committed: case id, SQL, refused, attempts, tier, and the guard's verdict
  per attempt: `blocked` with reason, or `executed`). CI's adversarial check reads those verdicts: Python has no
  authorizer, so it can't re-run the guard. Prints the diff against the
  previous run: newly failing, newly passing.
- **One command:** `python -m eval.analyst.run [--model routed] [--case <id>] [--offline]`.
- **CI:** `--offline --check` re-scores the committed outputs on a regenerated fixture (no model) and fails if any
  adversarial case fails, pass rate < 85%, or outputs are stale (`prompt_version`/`schema_version` changed).
- `prompt_version` = hash of all `prompts/*.md`. Both hashes are taken over LF-normalized text, and
  `.gitattributes` marks `prompts/*.md` and `views.sql` as `eol=lf`, so Windows, CI and Docker agree.
- **Bundling:** `prompts/*.md`, `views.sql`, `merchant-aliases.json` are embedded resources in the API assembly,
  so `dotnet run`, the single-file exe and Docker all read the same bytes; Python reads the repo files.

## 6. Interface

- **Analyst page** (`/ask`, nav item "Ask"): question box with 3-4 example questions, answer, interpretation,
  collapsible SQL, result table (money formatted), badge with model / cached / cost / time. While waiting:
  "Thinking... (the first question can take a while if the model is loading)".
- **Demo site:** `demoApi.ts` answers the example questions with pre-written results computed from the demo's
  made-up receipts; any other question gets "The analyst needs the app running on your PC."
- **Usage:** a small "Usage" section on the Analyst page from `/api/analyst/usage`.

## Milestones (one commit or more each, tests green before the next; one branch `feature/ai-analyst`)

1. Views, schema description, read-only connection, guard + attack tests.
2. Fixture DB, 15 cases, execution-match scorer (+ scorer tests).
3. Gateway: local 8B only, call log, config.
4. Loop with retry; eval baseline.
5. Local 14B tier, fallback, SQL and answer caches; compare 8B vs routed (cloud on synthetic data if configured).
6. 30-50 cases incl. Taglish + adversarial; judge; run-to-run diff; CI job.
7. Endpoints, Analyst page, usage, demo-site answers.
8. README (architecture diagram, how to run, results table, trade-offs), `docs/development.md`, ROADMAP.md.

## Kept in sync (add to CLAUDE.md)

- `Analyst/views.sql` and `prompts/*.md`: one copy, read by C# and Python.
- Merchant normalization: `MerchantNames.cs` and the Python port, shared `tests/merchant-cases.json`.
- Fixture DDL vs EF schema: sync test.
- Analyst endpoints vs `demoApi.ts`.
- 8B model name defaults to `Ollama:Model`.

## Known limits

- Uploading receipts while asking questions with the 14B makes Ollama swap models (16 GB can't hold both); each
  swap adds seconds. Not queued; noted in the README.
- Questions about items can't be answered.
- REAL sums are rounded to centavos for display; exact decimal sums are not guaranteed for sums over millions of rows.

## Left to the builder

File and class names beyond those above, the exact alias list, the fixture's merchant mix and amounts, the
example questions, page styling, the judge's output format.
