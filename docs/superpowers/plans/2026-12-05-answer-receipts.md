# Answer Receipts Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Under an analyst answer, show the confirmed receipts it was computed from, only when code has proved they
reconcile with the answer.

**Architecture:** `AnswerReceipts` (new, C#) checks the executed SQL's shape, runs two derived queries through SqlGuard
(stats and items) with the same `WHERE`, and reconciles the stats with the result. `AnalystService` attaches it to the
answer; `AskResponse` carries it on both the app's and the live demo's endpoints. The Ask page renders it with
browser-side paging and sorting (pure helpers in `web/src/ask.ts`); the demo's examples compute it in
`analystAnswers.ts`.

**Tech Stack:** ASP.NET Core (.NET 10), Microsoft.Data.Sqlite, xUnit; React + TypeScript, vitest.

**Spec:** `docs/superpowers/specs/2026-12-05-answer-receipts-design.md`

## Global Constraints

- No prompt, model, eval-output or answer-text change. Cache keys unchanged; the list is never cached.
- Every derived query goes through `SqlGuard.Run`. Any exception, blocked or truncated derived query → no list; the
  answer itself never fails or changes because of the list.
- No list for refusals, failures, "nothing found" (`IsOdd`) or a truncated main result.
- Values match within 0.01. Money stats count only for columns named in the original SELECT list; `count` always.
- Money columns: `total_php`, `vat_php`, `vatable_sales_php`, `vat_exempt_php`, `discount_php`, `service_charge_php`.
- Items cap: 200. `count` and `sum` are over all receipts.
- Measure labels (summary, when not `total_php`): `vat_php` "VAT", `vatable_sales_php` "VATable sales",
  `vat_exempt_php` "VAT-exempt sales", `discount_php` "Discount", `service_charge_php` "Service charge".
- Summary copy: "The 6 receipts behind this answer · ₱746.75"; one receipt: "The receipt behind this answer · ₱245.50";
  with a measure label: "… · VAT ₱1,234.50". Capped: "and 419 more". Order note: "Largest first" / "Smallest first".
  Button: "Show 25 more". Toggle labels: "Date", "Amount".
- JSON (camelCase): `receipts: { count, measure, sum, order: "newest"|"largest"|"smallest", items: [{ id, date,
  merchant, category, value }] } | null`; web type optional (`receipts?:`).
- Build/test: `dotnet test tests/ReceiptExtractor.Tests --artifacts-path C:\Users\Wesley\AppData\Local\Temp\claude\s\531148525953\scratchpad\build`;
  web from `web/`: `npm install` only if needed (never `npm ci`), `npx tsc -b`, `npx vitest run`, `npm run lint`, `npm run build:demo`.
- Commits: plain subjects, no Co-Authored-By or "Generated with" lines.

## Review Focus

1. A merchant literal containing SQL words (`merchant = 'GROUP BY Café'`, `'x WHERE y'`) must not yield a list that
   doesn't add up. Owned by Task 1.
2. A one-row sum that also equals the max because only one receipt matched must stay `newest`, not `largest`.
   Owned by Task 1.
3. An older live-demo PC (no `receipts` key) must render the answer without a list. Owned by Task 3.
4. Sorting by Amount with receipts lacking the measure's value puts them last in both directions. Owned by Task 3.
5. `Analyst:MaxRows` below 200 must give no list rather than a short, wrong one. Owned by Task 1.

---

### Task 1: `AnswerReceipts`: shape, derived queries, reconciliation

**Files:**
- Create: `src/ReceiptExtractor.Api/Analyst/AnswerReceipts.cs`
- Test: `tests/ReceiptExtractor.Tests/AnswerReceiptsTests.cs`

**Interfaces:**
- Produces:
  `public sealed record AnswerReceiptItem(string Id, string? Date, string? Merchant, string? Category, object? Value);`
  `public sealed record AnswerReceipts(int Count, string Measure, object? Sum, string Order, IReadOnlyList<AnswerReceiptItem> Items);`
  `public static AnswerReceipts? AnswerReceipts.Find(AnalystConnection connection, string sql, QueryResult result, AnalystOptions options, CancellationToken ct)`
  (raw values; formatting happens in Task 2). `public const int MaxItems = 200;`

- [ ] **Step 1: Write failing tests** on `AnalystConnection.FromReceipts` with a small set (3 Jollibee Food in
  2026-10, one with VAT; 2 Grab Transport in 2026-10; 1 Food in 2026-09), each running the SQL through `SqlGuard.Run`
  first to get `result`, then `Find`:
  - `Sum_and_count_reconcile` — `SELECT round(sum(total_php),2) AS total_php, count(*) AS n FROM v_receipts WHERE merchant = 'Jollibee' AND receipt_date BETWEEN '2026-10-01' AND '2026-10-31'` → Count 3, Measure `total_php`, Sum equals the result's sum, Order `newest`, items newest first.
  - `Alias_lower_case_and_semicolon_are_fine` — `select count(*) from v_receipts r where r.category = 'Food';` → Count 4.
  - `Vat_answer_uses_vat_as_measure` — `SELECT round(sum(vat_php),2) FROM v_receipts WHERE …` → Measure `vat_php`, items' Value is VAT.
  - `Unnamed_column_does_not_count` — `SELECT 0.0 AS x FROM v_receipts WHERE merchant = 'Grab' LIMIT 1` (a value that equals a discount sum of 0) → null.
  - `Mismatched_value_gives_none` — `SELECT 123.45 AS total_php FROM v_receipts WHERE merchant='Jollibee' LIMIT 1` → null.
  - `Grouped_breakdown_reconciles` — `SELECT category, round(sum(total_php),2) AS t FROM v_receipts WHERE receipt_date BETWEEN '2026-10-01' AND '2026-10-31' GROUP BY category` → Count 5.
  - `Top_n_gives_none` — same with `ORDER BY t DESC LIMIT 1` → null. `Having_gives_none` — `… GROUP BY category HAVING sum(total_php) > 1000` (removes a group) → null.
  - `Largest_by_max` and `Largest_by_order_limit` — `SELECT max(total_php) FROM v_receipts` and `SELECT total_php, merchant FROM v_receipts ORDER BY total_php DESC LIMIT 1` → Order `largest`, first item is the biggest; `Smallest_by_min` → `smallest`.
  - `Single_receipt_sum_stays_newest` — a sum over a filter matching exactly one receipt → Order `newest`.
  - `Shapes_rejected` (theory) — a subquery, `JOIN`, `UNION`, `WITH … SELECT`, `FROM v_merchants`, `FROM v_receipts, v_receipts` → null.
  - `Sql_words_in_a_literal_never_give_a_wrong_list` — receipts with merchant `x GROUP BY y` and the query `SELECT count(*) FROM v_receipts WHERE merchant = 'x GROUP BY y'` → null or Count 1 (never another count).
  - `Capped_at_200` — 250 receipts, `SELECT count(*) FROM v_receipts` → Count 250, 200 items.
  - `Small_MaxRows_gives_none` — `options.MaxRows = 50`, 60 receipts → null.
- [ ] **Step 2: Run** `dotnet test … --filter FullyQualifiedName~AnswerReceiptsTests` — FAIL (type missing).
- [ ] **Step 3: Implement.** Shape: one regex over the trimmed SQL (trailing `;` removed)
  `^SELECT\s+(?<sel>.+?)\s+FROM\s+v_receipts(?:\s+(?:AS\s+)?(?<alias>[A-Za-z_]\w*))?(?:\s+WHERE\s+(?<where>.+?))?(?:\s+GROUP\s+BY\s+(?<group>.+?))?(?:\s+ORDER\s+BY\s+(?<order>.+?))?(?:\s+LIMIT\s+(?<limit>\d+))?$`
  (IgnoreCase, Singleline), rejecting a whole SQL that matches `\(\s*SELECT|\bJOIN\b|\bUNION\b|\bINTERSECT\b|\bEXCEPT\b|^\s*WITH\b|v_merchants` (an alias named like a keyword is fine to reject). Stats: one query with `count(*)` and, for each money column named in `sel`, `round(sum(c),2), round(avg(c),2), min(c), max(c)`. Items: `SELECT receipt_id, receipt_date, merchant, category, <measure> FROM v_receipts [alias] [WHERE w] ORDER BY <order> LIMIT 200`. Reconciliation and order rules exactly as the spec's Part 1. Wrap everything in try/catch → null.
- [ ] **Step 4: Run** the class — PASS; full suite once.
- [ ] **Step 5: Commit** `Analyst: find the receipts behind an answer when they reconcile`

### Task 2: Attach it to answers, both endpoints, coverage guard

**Files:**
- Modify: `Analyst/AnalystService.cs` (after the answer text, when `!IsOdd && !result.Truncated`, call `AnswerReceipts.Find` on the open connection, for fresh and cached SQL), `AnalystAnswer` (add `AnswerReceipts? Receipts = null` last), `Endpoints/AnalystEndpoints.cs` (`AskResponse` gains `AskReceipts? Receipts` last; `AskResponse.From` formats `Sum` and each `Value` with `AnswerChecks.Format(measure, v)`)
- Create: `tests/ReceiptExtractor.Tests/AnswerReceiptsCoverageTests.cs`
- Test: `AnalystServiceTests.cs`, `AnalystEndpointsTests.cs`, `LiveDemoTests.cs`

**Interfaces:**
- Consumes: Task 1.
- Produces: `public sealed record AskReceiptItem(string Id, string? Date, string? Merchant, string? Category, string Value);`
  `public sealed record AskReceipts(int Count, string Measure, string Sum, string Order, IReadOnlyList<AskReceiptItem> Items);`
  JSON per Global Constraints.

- [ ] **Step 1: Failing tests:**
  - `AnalystServiceTests`: `Answer_lists_the_receipts_behind_it` (scripted sum+count → `Receipts.Count` = the count);
    `No_list_when_refused_failed_or_nothing_found`; `Cached_sql_gets_a_list_too`.
  - `AnalystEndpointsTests.Ask_returns_the_receipts` — JSON has `receipts.count`, `receipts.sum` "₱…", items' `value`.
  - `LiveDemoTests.Answers_carry_the_receipts` — same on `/api/ask`.
  - `AnswerReceiptsCoverageTests` — for `routed.json` and `local.json` in `eval/analyst/outputs/`, open
    `eval/analyst/fixture.db` with `AnalystConnection.Open`, skip refused/failed/no-SQL cases, run each SQL through
    `SqlGuard.Run` then `Find`: at least 25 lists per file; `jollibee-last-month` Count 6; `vat-this-year` Measure
    `vat_php`; `biggest-purchase` Order `largest`; null for `top5-merchants`, `top-category-year`, `top3-categories`,
    `food-oct-vs-sep`, `grab-vs-angkas`. Find the repo root the way `FixtureSchemaTests` does.
- [ ] **Step 2: Run** those classes — FAIL. **Step 3: Implement.** **Step 4: Run** them, then the full suite — PASS.
- [ ] **Step 5: Commit** `Analyst: answers carry the receipts behind them (app and live demo)`

### Task 3: Web types and list helpers

**Files:**
- Modify: `web/src/api.ts` (`AnalystAnswer.receipts?: AnswerReceipts | null`, `AnswerReceipts`, `AnswerReceiptItem` per Global Constraints)
- Modify: `web/src/ask.ts`; Test: `web/src/ask.test.ts`

**Interfaces:**
- Produces (in `ask.ts`):
  `export const RECEIPTS_PAGE = 25`
  `export function receiptsSummary(r: AnswerReceipts): string`
  `export type ReceiptSort = { key: 'date' | 'amount'; dir: 'asc' | 'desc' }`
  `export function initialSort(r: AnswerReceipts): ReceiptSort` (`newest` → date desc; `largest` → amount desc; `smallest` → amount asc)
  `export function canSort(r: AnswerReceipts): boolean` (`items.length === count`)
  `export function sortItems(items: AnswerReceiptItem[], sort: ReceiptSort): AnswerReceiptItem[]` (amount parses the peso string; items without a value last in both directions; ties by date desc)
  `export function nextSort(current: ReceiptSort, key: 'date' | 'amount'): ReceiptSort` (same key flips; other key starts desc)

- [ ] **Step 1: Failing tests** for each helper with the exact copy: "The 6 receipts behind this answer · ₱746.75",
  "The receipt behind this answer · ₱245.50", "The 365 receipts behind this answer · VAT ₱12,345.67"; `canSort` false
  when capped; `sortItems` amount asc/desc with a `"none"` value last both ways; `nextSort` flip and switch.
- [ ] **Step 2: Run** `npx vitest run src/ask.test.ts` — FAIL. **Step 3: Implement.** **Step 4: Run** — PASS; `npx tsc -b`.
- [ ] **Step 5: Commit** `Ask page: helpers for the receipts behind an answer`

### Task 4: Ask page list and the demo's examples

**Files:**
- Modify: `web/src/pages/AskPage.tsx` (new `AnswerReceiptsList` component in the same file or `web/src/components/`, between the result table and "SQL"), `web/src/index.css`
- Modify: `web/src/demo/analystAnswers.ts`; Test: `web/src/demo/analystAnswers.test.ts`

**Interfaces:** Consumes Task 3 helpers and types.

- [ ] **Step 1: Failing demo tests:** "How much did I spend last month?" and "Break down my spending by category last
  month" and the Filipino food example have `receipts` whose `count` equals the receipts counted and whose `sum`
  equals the answer's total (`formatPeso`), items newest first, at most 200; "top 5 merchants" has `receipts: null`;
  nothing found → `receipts: null`. The list is built from the same receipts the example counted.
- [ ] **Step 2: Run** `npx vitest run src/demo/analystAnswers.test.ts` — FAIL. **Step 3: Implement** the demo lists, then the component: `<details>` collapsed with `receiptsSummary` as summary; rows (date, merchant, category, value) each a `<Link to={`/receipts/${id}`}>`; shows `RECEIPTS_PAGE` rows then "Show 25 more" until all received; "Date · Amount" toggle only when `canSort`, starting at `initialSort`, `nextSort` on click, resetting to 25 rows; when capped, "and N more" and the order note when not newest. Shown count persists while toggling open/closed (state lives in the component, not inside `<details>` content).
- [ ] **Step 4: Run** `npx tsc -b`, `npx vitest run`, `npm run lint`, `npm run build:demo` — PASS.
- [ ] **Step 5: Commit** `Ask page: the receipts behind an answer, 25 at a time, sortable when complete`

### Task 5: Docs

**Files:** `README.md` (Ask section), `docs/development.md`, `CLAUDE.md` (analyst paragraph: `AnswerReceipts`, that `analystAnswers.ts` follows its rules, and the coverage test), `ROADMAP.md`.

- [ ] **Step 1:** Edit; full `dotnet test` and `npx vitest run` — PASS. **Step 2: Commit** `Docs: answers come with the receipts behind them`

### Task 6 (controller): check in the browser and the PR

- [ ] With the API and `web` dev server (or the demo dev server for the examples), ask "How much did I spend last month?": the summary line matches the answer, 25 rows, "Show 25 more", sort toggle; open a receipt link. Screenshot. Then whole-branch review, PR, Auto-fix.
