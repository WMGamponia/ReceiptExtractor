# Ask page: the receipts behind an answer

Status: approved direction, 2026-12-05. Implementation plan: to follow.

## Goal

Under an analyst answer, show the confirmed receipts it was computed from, so the user can **check the answer is
right** (mainly) and open a receipt to look at or fix it (secondarily). It lives on the Ask page, not the Receipts
page: Ask counts confirmed, dated receipts only, and the Receipts page's tabs mix statuses, so moving there would show
totals that don't match.

Success:
- "How much did I spend at Jollibee last month?" → ₱746.75, and a collapsed line "The 6 receipts behind this answer ·
  ₱746.75" that opens to those six, each linking to its page.
- A list is shown **only when code has proved it reconciles with the answer**. A missing list is fine; a wrong one is
  the failure this design exists to prevent.
- Measured before building (throwaway script over the committed eval outputs on `fixture.db`): 27 of the 37
  answerable cases get a list with the routed model, 26 with the 8B alone. The built version should reach at least 25.

Non-goals: lists for rankings ("top 5 merchants"), comparisons written with subqueries, shares/percentages; filters on
the Receipts page; any change to the prompts, the model or what the answer says.

Anti-goals: a list that doesn't add up to the answer; an answer that fails or slows noticeably because of the list;
a list that reads a base table or skips SqlGuard.

## Approaches

1. **Chosen: code derives the list from the answer's SQL.** The prompt already forces a regular shape (filters as
   `merchant = '…'`, `category = '…'`, `receipt_date BETWEEN '…' AND '…'` over `v_receipts`), so code can take the
   query's `WHERE` and select the receipts instead of the aggregate, then reconcile. No prompt change, no extra model
   call, no eval re-run; works the same for cached SQL, the app and the live demo. Misses rankings and unusual shapes.
2. Dropped for now (fallback if coverage disappoints): the model also returns a structured filter. Covers odd shapes,
   but changes the prompt (eval re-run, new cases), adds tokens to every question, and the 8B can contradict its own
   SQL.
3. Dropped: the model writes a second query for the list. The cost of 2 plus another query to guard.

## Part 1: deriving and reconciling (`Analyst/AnswerReceipts.cs`, new)

Runs in `AnalystService` after the chosen query has executed and the answer is written, on the same
`AnalystConnection`, for fresh and cached SQL alike. Never for refusals, failures, "nothing found" (`IsOdd`) or a
truncated result. Any exception or a blocked query → no list; the answer is unaffected.

**Shape.** The executed SQL qualifies when, ignoring a trailing `;` and surrounding whitespace, it is exactly one
`SELECT <list> FROM v_receipts [[AS] alias] [WHERE <w>] [GROUP BY <g>] [ORDER BY <o>] [LIMIT <n>]`, case-insensitive,
and the whole statement contains none of: a second `SELECT` (subquery, CTE), `JOIN`, `UNION`/`INTERSECT`/`EXCEPT`,
`WITH`, `v_merchants`, a comma in the FROM part. Text-level matching is good enough because nothing is trusted from
it: the derived queries go through SqlGuard and the result must reconcile.

**Derived queries** (both via `SqlGuard.Run`, on the same connection):
- stats: `SELECT count(*), sum(x), avg(x), min(x), max(x) … FROM v_receipts [alias] [WHERE <w>]` for every money column
  of `v_receipts` (`total_php`, `vat_php`, `vatable_sales_php`, `vat_exempt_php`, `discount_php`,
  `service_charge_php`), sums and averages rounded to 2 places;
- items: `SELECT receipt_id, receipt_date, merchant, category, total_php FROM v_receipts [alias] [WHERE <w>]
  ORDER BY <order> LIMIT 200`.

**Which stats count** (my call, after the builder check): `count` always; for a money column, only if that column's
name appears in the original query's SELECT list. So `sum(vat_php)` can match the `vat_php` stats but a stray value
can't match a column the query never mentions (fewer coincidences, e.g. a 0.00 matching some other zero).

**The measure.** The money column whose stat matched (`total_php` when only `count` matched) is the list's *measure*:
the summary shows its sum, and each item shows its value. For "VAT this year" the summary reads "… · VAT ₱X" and the
items show VAT, so the number on screen is the number in the answer.

**Tighter after the final review** (implemented): a value may match only the stat its own expression can produce:
a sum only with `sum(col)`/`total(col)` in the SELECT list, an average only with `avg(col)`, a minimum or maximum only
with `min(col)`/`max(col)` or `ORDER BY col ASC|DESC LIMIT 1` (`ORDER BY` anything else with `LIMIT 1`, such as "my
latest receipt", gives no list). A named column's stat is tried before the count. Conditional sums (`CASE`, `FILTER`,
`iif`), `OFFSET` and `LIMIT a, b` give no list, and so does a count of 0. Without this, "my last Jollibee receipt" with
2 receipts in scope matched the max and listed both.

**Reconciliation** (values match within 0.01):
- No `GROUP BY`, no `LIMIT` other than `LIMIT 1` on a one-row result: the result has exactly one row, at least one
  numeric value, and **every** numeric value equals one of the stats (count, or a sum/avg/min/max).
- `GROUP BY` without `LIMIT`: for every numeric result column, the sum of that column over all rows equals the count
  or one of the sums (not avg/min/max: those don't add up across groups). At least one numeric column.
- Anything else (top-N with `GROUP BY … LIMIT`, multi-row non-grouped results): no list.

**Order** (my call): newest first (`receipt_date DESC, receipt_id`). By value, not by function name: when the
one-row result has a value equal to the measure's max and the list has more than one receipt and that value isn't
also the measure's sum, largest first (measure `DESC`); likewise min → smallest first. This covers both
`SELECT max(total_php) …` and `… ORDER BY total_php DESC LIMIT 1`. So "my biggest purchase" shows everything in scope
with that receipt on top: seeing that nothing above it is bigger is the check.

**Cap** (my call): at most 200 items; `count` and `total` are always over all of them. If a derived query comes
back truncated (`Analyst:MaxRows` below 200), no list.

**Not handled, on purpose** (no list): `HAVING` (it lands in the GROUP BY part and the derived stats ignore it, so
it won't reconcile), averages per group, numeric group keys. Confirmed receipts with a NULL total are counted and
listed (their total shows as "none"), as `count(*)` does.

## Part 2: the response

`AnalystAnswer` gains `AnswerReceipts? Receipts`; `AskResponse` (shared by the app's `/api/analyst/ask` and the live
demo's `/api/ask` via `AskResponse.From`) gains:

```json
"receipts": { "count": 6, "measure": "total_php", "sum": "₱746.75", "order": "newest",
              "items": [ { "id": "…", "date": "2026-10-28", "merchant": "Jollibee", "category": "Food",
                           "value": "₱245.50" } ] }
```

`null` when there's no list. `measure` is the `v_receipts` column; `value` is each item's value of it. Money is formatted server-side with `AnswerChecks.Format`, like `rows`, so the page needs
no copy of that rule. `order` is `newest`, `largest` or `smallest`. `items.length < count` means the list was capped.

Not cached: the answer cache keeps text only, and the list is recomputed from the current receipts every time. The
cache keys don't change.

## Part 3: the Ask page and the demo

`web/src/api.ts`: `AnalystAnswer.receipts?: AnswerReceipts | null` (+ the item type). Optional: a live-demo PC
running an older build omits it.

`AskPage` `Answer`: between the result table and "SQL", a `<details>` (collapsed):
- summary: "The 6 receipts behind this answer · ₱746.75" ("The receipt behind this answer" for 1). When the measure
  isn't `total_php`, its label goes before the sum: "VAT", "VATable sales", "VAT-exempt sales", "Discount", "Service
  charge";
- rows: date, merchant, category, the measure's value; each row is a link to `/receipts/:id`;
- **25 rows at a time**, then a "Show 25 more" button until all received rows (at most 200) are shown; no numbered
  pages. Opening and closing the list keeps how many are shown;
- **sort toggle "Date · Amount"** on the list header, only when the whole list was received (`items.length == count`).
  It starts at the server's order (`newest` → Date, newest first; `largest`/`smallest` → Amount in that direction);
  clicking the active one flips its direction. Sorting is in the browser over the received items and resets the list
  to its first 25. Amount sorts by the measure's value (receipts without one last);
- when capped: no toggle, the server's order, and "and 419 more" under the list (the summary's count and sum are
  over all of them); when `order` isn't `newest`, a muted line "Largest first" / "Smallest first".

Paging and sorting are browser-only on purpose (decided 2026-12-05): no server or prompt change, and the app, the live
demo and the demo site all get them. Rejected: server paging (any receipt reachable, any sort correct), because it
needs a new request on both endpoints with its own limits and a copy in demoApi, for receipts past the newest 200 that
nobody checks row by row; their count and sum are the check.

Demo site: `analystAnswers.ts` gives its four examples the same `receipts` field, computed from the demo's confirmed
receipts with the same rules (the receipts the
example counted; the demo can't confirm a receipt without a total; newest first, cap 200, `formatPeso`): "last month" and "by category last month" get
lists; "top 5 merchants" doesn't (a ranking); the Filipino food-this-year example does. The live demo needs nothing:
it returns `AskResponse`. `/receipts/:id` works on the demo already.

## Tests

C#:
- `AnswerReceiptsTests` (on `FromReceipts` connections): shape accepted/rejected (subquery, JOIN, UNION, WITH,
  v_merchants, comma join, alias, trailing `;`, lower case); one-row sum+count reconciles; a value that matches no stat
  → none; grouped breakdown reconciles; `GROUP BY … LIMIT` → none; max → `largest` order with the max receipt first;
  min → `smallest`; cap at 200 with count/total over all; blocked derived query → none; a merchant literal containing
  `WHERE`/`GROUP BY` text doesn't produce a wrong list (it either reconciles or is dropped); a value matching a stat
  of a column the query doesn't name → none; `sum(vat_php)` → measure `vat_php`, items' value is VAT;
  `ORDER BY total_php DESC LIMIT 1` → `largest`; `HAVING` → none; `MaxRows` below 200 → none.
- `AnalystServiceTests`: an answer carries the list; refusal, failure, nothing-found and truncated results carry none;
  cached SQL gets a list too.
- Coverage guard: run the derivation over the SQL in the committed `eval/analyst/outputs/routed.json` and `local.json`
  against `fixture.db` (opened with `AnalystConnection.Open`), skipping refused/failed cases; at least 25 cases get a
  list, `jollibee-last-month` gets 6, `vat-this-year` has measure `vat_php`, `biggest-purchase` is `largest`, and
  these get none: `top5-merchants`, `top-category-year`, `top3-categories`, `food-oct-vs-sep`, `grab-vs-angkas`. (Re-running the eval changes these files; the floor absorbs small changes.)
- `AnalystEndpointsTests` / `LiveDemoTests`: the field is serialized (camelCase) on both endpoints.

Web (vitest): the Ask page renders the summary, links and "and N more"; shows 25 rows then 25 more per click; the
toggle appears only for a complete list, starts at the server's order, flips direction and resets to 25; `analystAnswers` examples' lists add up to
their answers (count and total), and "top 5 merchants" has none.

## Docs

README (Ask section: answers come with the receipts behind them, when code can prove it), docs/development.md,
CLAUDE.md (the analyst paragraph: `AnswerReceipts`, and that `analystAnswers.ts` follows its rules), ROADMAP.md.

## Left to the builder

The exact regex/parse for the shape; type names beyond `AnswerReceipts`; CSS for the list; whether the summary total
repeats when the answer is itself that total (keep it: it's the check).
