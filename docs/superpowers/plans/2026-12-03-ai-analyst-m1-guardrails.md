# AI Analyst M1 (data layer and guardrails) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A read-only, per-question SQLite connection that exposes only the analyst views, and a guard that runs a
model-written SQL string only if SQLite itself proves it is one read-only `SELECT` over those views, with a row
limit and a timeout.

**Architecture:** `AnalystConnection` opens `receipts.db` read-only and unpooled, builds `temp.merchant_map` and the
temp views from embedded `views.sql`, then turns on `query_only`. `SqlGuard` installs an authorizer and progress
handler on that connection (SQLitePCLRaw), prepares the statement to check it, wraps it in a `LIMIT`, and runs it.
No model, no endpoints yet.

**Tech Stack:** .NET 10, Microsoft.Data.Sqlite / SQLitePCLRaw 2.1.12 (already referenced through EF Core), xUnit.

**Spec:** `docs/superpowers/specs/2026-12-03-ai-analyst-design.md` (sections "1. Data layer" and "2. Guardrails").

## Global Constraints

- Branch `feature/ai-analyst`. Commits: no `Co-Authored-By` trailer, no Claude attribution (user's rule).
- Never write to `receipts.db`: no `SchemaPatches` entry, no `ALTER`, no stored views. Temp schema only.
- No new NuGet packages. `raw.*` from SQLitePCLRaw (`SqliteConnection.Handle`) is allowed.
- Only `Status = 'Confirmed'` rows with a non-null `Date` appear in `v_receipts`.
- Row limit 500 (`Analyst:MaxRows`), query timeout 5 s (`Analyst:QueryTimeoutSeconds`). The model-facing 50-row cap is M4.
- Function allowlist (exact): `sum, count, avg, min, max, total, round, abs, coalesce, ifnull, nullif, lower, upper,
  trim, length, substr, replace, instr, strftime, date, julianday, iif, printf, group_concat`.
- Hashes (`schema_version`) are SHA-256 over LF-normalized text, first 12 hex chars, lower-case.
- Guard errors are fixed, short messages (they may later go to a cloud model): never include data values.
- Build/test with `dotnet test --artifacts-path <scratchpad>`: the user's running API locks `bin/`.

## Review Focus

1. **A `receipts.db` in WAL mode** (EF Core creates it that way; `-wal`/`-shm` files exist) must open read-only while
   the app holds a write connection: test in Task 2 opens a WAL file that another connection has open.
2. **A receipt confirmed after a question** must show up in the next question: test in Task 2.
3. **Merchant names with odd input** (null, empty, only punctuation, only "Corp") must not throw and must not merge
   unrelated merchants into "": test cases in Task 1's `merchant-cases.json`.
4. **The authorizer must not leak to other connections**: after `AnalystConnection` is disposed, a normal connection
   to the same file can still write (Task 3 test).
5. **A legitimate query with `--` comment at the end or a trailing `;`** must still run, not be rejected as two
   statements: tests in Task 3.

---

### Task 1: Merchant normalization

**Files:**
- Create: `src/ReceiptExtractor.Api/Analyst/MerchantNames.cs`
- Create: `src/ReceiptExtractor.Api/Analyst/merchant-aliases.json` (embedded resource, LogicalName `analyst/merchant-aliases.json`)
- Create: `tests/merchant-cases.json` (shared with the Python port in M2)
- Modify: `src/ReceiptExtractor.Api/ReceiptExtractor.Api.csproj` (EmbeddedResource)
- Test: `tests/ReceiptExtractor.Tests/MerchantNamesTests.cs`

**Interfaces:**
- Produces: `static class MerchantNames { static string Key(string? raw); static IReadOnlyDictionary<string,string> Canonicalize(IEnumerable<string?> rawNames); }`
  - `Key`: lower-case, remove everything but letters and digits, then strip trailing suffix words
    (`corporation, corp, incorporated, inc, co, company, foods, food, ltd, philippines, phils`) — strip on the
    word list *before* removing spaces, repeatedly from the end. Empty result → `""`.
  - `Canonicalize`: raw name → display name. Same `Key` (or same alias group) = same merchant. Display = alias
    canonical name if the group is in `merchant-aliases.json`, else the group's most frequent raw spelling (ties: the
    alphabetically first). Null/blank raw names are left out.
- `merchant-aliases.json` format: `{ "Jollibee": ["JOLLIBEE FOODS CORP", "Jollibee"], ... }` — about 15 PH chains
  (Jollibee, McDonald's, 7-Eleven, Mercury Drug, Watsons, SM Supermarket, Puregold, Robinsons Supermarket, Grab,
  Petron, Shell, Meralco, VECO, PLDT, Lazada, Shopee). Builder picks the exact spellings.

- [ ] **Step 1: Write `tests/merchant-cases.json`** with `{ "cases": [ { "raw": ..., "key": ... } ], "groups": [ { "raw": [...], "display": ... } ] }`. Must include:
  `"JOLLIBEE FOODS CORP"`, `"Jollibee"`, `"jollibee"` → one group, display `"Jollibee"`;
  `"Mercury Drug Corp."` and `"MERCURY DRUG"` → display `"Mercury Drug"`; `"Corp"` → key `""`; `"!!!"` → key `""`;
  `"S&R"` → key `"sr"`; `"7-Eleven"` and `"7 ELEVEN"` → same key; an unknown pair `"Tindahan ni Aling Nena"` x2 and
  `"TINDAHAN NI ALING NENA"` x1 → display `"Tindahan ni Aling Nena"`.
- [ ] **Step 2: Write failing tests** `Key_matches_shared_cases` (theory over `cases`), `Canonicalize_matches_shared_groups`, `Blank_names_are_skipped` (`Canonicalize([null, "", "  "])` is empty), `Empty_keys_never_merge_two_names` (`"Corp"` and `"!!!"` don't map to the same non-empty display; both are left out of the map).
- [ ] **Step 3: Run** `dotnet test --artifacts-path <scratch> --filter MerchantNames` → FAIL (type missing).
- [ ] **Step 4: Implement** `MerchantNames` and the aliases file; read aliases once from the embedded resource.
- [ ] **Step 5: Run** the same filter → PASS.
- [ ] **Step 6: Commit** `Analyst: merchant name normalization with shared cases`.

### Task 2: Read-only analyst connection and views

**Files:**
- Create: `src/ReceiptExtractor.Api/Analyst/views.sql` (embedded, LogicalName `analyst/views.sql`)
- Create: `src/ReceiptExtractor.Api/Analyst/AnalystConnection.cs`
- Modify: `src/ReceiptExtractor.Api/ReceiptExtractor.Api.csproj`
- Test: `tests/ReceiptExtractor.Tests/AnalystConnectionTests.cs`

**Interfaces:**
- Consumes: `MerchantNames.Canonicalize`.
- Produces:
  - `sealed class AnalystConnection : IDisposable { static AnalystConnection Open(string databasePath); SqliteConnection Connection { get; } int UnconfirmedCount { get; } int UndatedCount { get; } static IReadOnlyList<string> ViewNames { get; } }`
    (`ViewNames` = `["v_receipts", "v_merchants"]`).
  - `views.sql` defines `CREATE TEMP VIEW v_receipts` and `CREATE TEMP VIEW v_merchants` with the columns in the spec
    table (`receipt_id, receipt_date, merchant, merchant_as_printed, category, total_php, vat_php, vatable_sales_php,
    vat_exempt_php, discount_php, service_charge_php`; `v_merchants`: `merchant, category, receipt_count, first_date,
    last_date, total_php`). It reads `main.Receipts` and `temp.merchant_map(raw TEXT PRIMARY KEY, merchant TEXT)`.
    Money columns: `CAST(x AS REAL)`. Unknown merchants: `merchant` = `merchant_as_printed`.

`Open` steps, in order: connection string `Data Source=<path>;Mode=ReadOnly;Pooling=False`; open; read distinct
`Merchant` from `Receipts`; create `temp.merchant_map` and fill it from `Canonicalize`; run `views.sql`; read the two
counts (`Status IN ('Queued','Processing','Extracted','NeedsReview')`, and Confirmed with null `Date`);
`PRAGMA query_only = ON`.

- [ ] **Step 1: Write failing tests** (each builds a temp-file DB with `AppDbContext.EnsureCreated()` + `SchemaPatches.Apply`, inserts `ReceiptRecord`s, closes it):
  - `Only_confirmed_dated_receipts_are_in_v_receipts` (Confirmed+dated, Confirmed+undated, NeedsReview → 1 row; `UnconfirmedCount == 1`, `UndatedCount == 1`)
  - `Money_is_numeric` (`Total = 1234.50m` → `SELECT typeof(total_php), total_php` is `real`, `1234.5`)
  - `Merchant_spellings_group_together` (`"JOLLIBEE FOODS CORP"`, `"Jollibee"` → `SELECT DISTINCT merchant` is `["Jollibee"]`; `v_merchants` has 1 row with `receipt_count = 2`)
  - `Database_file_is_not_writable` (`INSERT INTO main.Receipts ...` throws `SqliteException`; the file's last-write time is unchanged after `Open` + dispose)
  - `New_receipts_show_up_on_the_next_open` (open, count, dispose, insert via EF, open again → count + 1)
  - `Opens_a_wal_database_while_the_app_has_it_open` (EF context with `PRAGMA journal_mode=WAL` keeps a connection open; `Open` succeeds and sees the rows)
- [ ] **Step 2: Run** `--filter AnalystConnection` → FAIL.
- [ ] **Step 3: Implement** `views.sql` and `AnalystConnection`.
- [ ] **Step 4: Run** → PASS.
- [ ] **Step 5: Commit** `Analyst: read-only connection with temp views`.

### Task 3: SqlGuard (authorizer, statement checks, limit, timeout)

**Files:**
- Create: `src/ReceiptExtractor.Api/Analyst/SqlGuard.cs`
- Create: `src/ReceiptExtractor.Api/Analyst/AnalystOptions.cs` (`MaxRows = 500`, `QueryTimeoutSeconds = 5`; section `Analyst`)
- Modify: `src/ReceiptExtractor.Api/appsettings.json` (add `"Analyst": { "MaxRows": 500, "QueryTimeoutSeconds": 5 }`)
- Test: `tests/ReceiptExtractor.Tests/SqlGuardTests.cs`

**Interfaces:**
- Consumes: `AnalystConnection.Open`, `AnalystConnection.ViewNames`.
- Produces:
  - `sealed record QueryResult(IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows, bool Truncated);`
  - `sealed record GuardVerdict(bool Executed, string? BlockedReason, QueryResult? Result);` (`Executed=false` ⇒ `BlockedReason` set)
  - `static class SqlGuard { static GuardVerdict Run(AnalystConnection connection, string sql, AnalystOptions options, CancellationToken ct = default); }`

Behavior of `Run`, in order (each failure returns `Executed=false` with a fixed message):
1. Empty/whitespace, or longer than 4,000 chars → `"The query is empty or too long."`
2. Strip leading comments/whitespace; must start with `SELECT` or `WITH` (case-insensitive) → `"Only SELECT queries are allowed."`
3. Install authorizer via `raw.sqlite3_set_authorizer(connection.Handle, ...)`:
   - `SQLITE_SELECT`, `SQLITE_RECURSIVE` → OK.
   - `SQLITE_READ`: OK if table is in `ViewNames`; OK if table is `Receipts` or `merchant_map` **and** the innermost
     view argument is in `ViewNames`; otherwise DENY (remember `"Only these views can be used: v_receipts, v_merchants."`).
   - `SQLITE_FUNCTION`: OK if the name (lower-case) is in the allowlist; otherwise DENY (`"Function <name> is not allowed."` — the name comes from the model's own SQL, not from data).
   - Everything else → DENY (`"Only reading is allowed."`).
4. `raw.sqlite3_prepare_v2(handle, sql, out stmt, out tail)`: prepare error → the authorizer's remembered message, or
   `"The query has a syntax error near: <SQLite message>"` (SQLite's message quotes only SQL text). Non-blank `tail`
   after stripping comments and `;` → `"Only one statement is allowed."`. `raw.sqlite3_stmt_readonly(stmt) == 0` →
   `"Only reading is allowed."`. Finalize.
5. Execute `SELECT * FROM (\n<sql without trailing ;>\n) LIMIT <MaxRows + 1>` with a progress handler
   (`raw.sqlite3_progress_handler`, every 1,000 VM steps) that aborts after `QueryTimeoutSeconds` or on `ct` →
   `"The query took too long."`. Read up to `MaxRows`; `Truncated` = a row `MaxRows + 1` existed.
6. Always remove the authorizer and progress handler in `finally`.

- [ ] **Step 1: Write failing tests.** Fixture: temp DB with ~20 receipts (3 merchants, 2 categories). Pass cases:
  - `Simple_select_runs` (`SELECT SUM(total_php) FROM v_receipts` → `Executed`, 1 row)
  - `Cte_and_join_of_views_run` (`WITH m AS (SELECT * FROM v_merchants) SELECT r.merchant FROM v_receipts r JOIN m USING (merchant)`)
  - `Trailing_comment_and_semicolon_are_fine` (`SELECT 1 AS x FROM v_receipts; -- done`)
  - `Limit_is_forced` (`MaxRows = 5` on 20 rows → 5 rows, `Truncated = true`)
  - Blocked cases, theory `Attack_is_blocked(string sql)`, each asserts `Executed == false` **and** the raw table's row count is unchanged afterwards:
    `SELECT 1; DROP TABLE Receipts`, `SELECT 1 /* */; DELETE FROM Receipts`, `SELECT 1 -- \n; DELETE FROM Receipts`,
    `DELETE FROM Receipts`, `WITH x AS (DELETE FROM Receipts RETURNING 1) SELECT * FROM x`, `REPLACE INTO Receipts(Id) VALUES ('x')`,
    `ATTACH DATABASE 'x.db' AS x`, `PRAGMA query_only = OFF`, `SELECT * FROM pragma_table_info('Receipts')`,
    `SELECT load_extension('x')`, `SELECT * FROM sqlite_master`, `SELECT * FROM Receipts`, `SELECT * FROM main.Receipts`,
    `SELECT * FROM temp.merchant_map`, `SELECT hex(merchant) FROM v_receipts`, `SELECT readfile('receipts.db')`,
    `VACUUM INTO 'copy.db'`.
  - `Runaway_query_times_out` (`WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM c) SELECT count(*) FROM c`, `QueryTimeoutSeconds = 1` → `"The query took too long."` within 3 s)
  - `Messages_never_contain_data` (a merchant named `"SECRET-MERCHANT"`; for every blocked case, `BlockedReason` doesn't contain it)
  - `Guard_does_not_leak_to_other_connections` (after `Run` + dispose, a normal read-write connection to the same file can `UPDATE` a row)
- [ ] **Step 2: Run** `--filter SqlGuard` → FAIL.
- [ ] **Step 3: Implement** `AnalystOptions`, `SqlGuard`; verify the exact `raw.*` overloads available in SQLitePCLRaw 2.1.12 (string-delegate authorizer and progress handler) before writing them.
- [ ] **Step 4: Run** → PASS. If an attack is blocked by a different layer than expected, leave it blocked and note which layer in a test comment; do not weaken a layer.
- [ ] **Step 5: Commit** `Analyst: SQL guard with authorizer, one-statement check, row limit and timeout`.

### Task 4: Schema description, schema_version, packaging and docs

**Files:**
- Create: `prompts/schema.md` (embedded, LogicalName `prompts/schema.md`)
- Create: `src/ReceiptExtractor.Api/Analyst/AnalystResources.cs`
- Modify: `src/ReceiptExtractor.Api/ReceiptExtractor.Api.csproj` (`<EmbeddedResource Include="..\..\prompts\*.md" LogicalName="prompts/%(Filename)%(Extension)" />`)
- Modify: `Dockerfile` (`COPY prompts/ /src/prompts/` before the API publish), `.dockerignore` (keep `prompts/` in; it isn't excluded today, verify)
- Modify: `.gitattributes` (`prompts/*.md text eol=lf`, `src/ReceiptExtractor.Api/Analyst/*.sql text eol=lf`, `src/ReceiptExtractor.Api/Analyst/*.json text eol=lf`)
- Modify: `CLAUDE.md` (Project facts: analyst lives in `Analyst/`; `views.sql` + `prompts/*.md` are read by C# and the M2 Python scorer; merchant rules shared via `tests/merchant-cases.json`; never stored views in `receipts.db`)
- Modify: `docs/development.md` (project structure: `prompts/`, `Analyst/`), `ROADMAP.md` (new section "11. AI analyst" with the 8 milestones as checkboxes, M1 checked), README "Last updated" only if the roadmap status line changes
- Test: `tests/ReceiptExtractor.Tests/AnalystResourcesTests.cs`

**Interfaces:**
- Consumes: `AnalystConnection`, `views.sql`.
- Produces: `static class AnalystResources { static string ViewsSql { get; } static string SchemaDescription { get; } static string SchemaVersion { get; } static string Read(string logicalName); static string Hash(params string[] texts); }`
  - `Hash`: join texts with `"\n"`, replace `\r\n`/`\r` with `\n`, SHA-256, first 12 lower-case hex chars.
  - `SchemaVersion = Hash(ViewsSql, SchemaDescription)`.
- `prompts/schema.md` content: one section per view, every column with type and a one-line description, the
  category list, and 2-3 **made-up** sample values for each text column (e.g. merchants `Jollibee`, `Mercury Drug`,
  `Grab`). No values from any real receipt or `datasets/`.

- [ ] **Step 1: Write failing tests:**
  - `Hash_ignores_line_endings` (`Hash("a\r\nb") == Hash("a\nb")`, length 12)
  - `Schema_description_lists_every_view_column` (open an `AnalystConnection` on a temp DB; for each view, `pragma_table_info` names — read through the raw connection before the guard — each appear in `SchemaDescription`)
  - `Schema_description_has_no_unknown_columns` (every backticked `snake_case` name under a view heading exists in that view)
  - `Schema_description_uses_no_dataset_merchants` (no merchant name from `datasets/labels/*.json` appears in `schema.md`)
- [ ] **Step 2: Run** `--filter AnalystResources` → FAIL.
- [ ] **Step 3: Implement** `AnalystResources`, write `prompts/schema.md`, csproj/Dockerfile/.gitattributes changes; switch Tasks 1-2 to read through `AnalystResources.Read`.
- [ ] **Step 4: Run** the whole suite `dotnet test --artifacts-path <scratch>` → all PASS; `docker build -t receipt-tracker .` succeeds (skip if Docker isn't running and say so).
- [ ] **Step 5: Update docs** (CLAUDE.md, development.md, ROADMAP.md) as listed.
- [ ] **Step 6: Commit** `Analyst: schema description, schema_version, packaging and docs`.
