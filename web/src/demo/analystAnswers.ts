// The demo site's AI analyst: there's no model here, so only the Ask page's example questions (ANALYST_EXAMPLES) get
// an answer. Each is worked out from the demo's confirmed receipts as they are now (they're dated relative to today
// and visitors can change them), shown with the SQL the real analyst would run over v_receipts.
import { ANALYST_EXAMPLES, type AnalystAnswer, type AnswerReceipts, type Receipt } from '../api'
import { formatPeso } from '../format'
import { addDays, periodFor } from './periods'

export const NEEDS_APP =
  "Only the example questions can be answered right now: the others need the AI model on the author's PC, and it isn't on."
export const NOTHING_FOUND = "I didn't find any receipts matching that." // AnswerChecks.NothingFound

type Counted = Receipt & { date: string; total: number }

const WAITING = ['Queued', 'Processing', 'Extracted', 'NeedsReview'] // AnalystConnection.UnconfirmedCount

/** The notes under an answer for receipts that aren't counted (AnswerChecks.ReviewLines; tests/review-lines-cases.json). */
export function reviewLines(unconfirmed: number, undated: number): string {
  const lines: string[] = []
  if (unconfirmed === 1) lines.push("1 receipt is still waiting for review and isn't counted.")
  else if (unconfirmed > 1) lines.push(`${unconfirmed} receipts are still waiting for review and aren't counted.`)
  if (undated === 1) lines.push("1 confirmed receipt has no date and isn't counted.")
  else if (undated > 1) lines.push(`${undated} confirmed receipts have no date and aren't counted.`)
  return lines.join('\n')
}

type Row = [string, number]

/** Lower-case, single spaces, no trailing punctuation (like AnalystCache's question key). */
const normalize = (q: string) =>
  q.trim().toLowerCase().replace(/\s+/g, ' ').replace(/[\s?.!]+$/, '')

const count = (n: number) => n.toLocaleString('en-US')

function sumBy(receipts: Counted[], key: (r: Counted) => string): Row[] {
  const totals = new Map<string, number>()
  for (const r of receipts) totals.set(key(r), (totals.get(key(r)) ?? 0) + r.total)
  return [...totals]
    .map(([k, v]): Row => [k, Math.round(v * 100) / 100])
    .sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]))
}

const total = (receipts: Counted[]) => Math.round(receipts.reduce((s, r) => s + r.total, 0) * 100) / 100
const list = (rows: Row[]) => rows.map(([k, v]) => `${k} (${formatPeso(v)})`).join(', ')

interface Worked {
  sql: string
  interpretation: string
  columns: string[]
  rows: string[][]
  answer: string | null // null: nothing found
  found?: Counted[] // the receipts behind the answer; none for a ranking (like the app's AnswerReceipts)
}

const MAX_ITEMS = 200 // AnswerReceipts.MaxItems

/** The receipts behind an answer, like the app's: newest first, at most 200, count and sum over all of them. */
function receiptsBehind(found: Counted[]): AnswerReceipts {
  const newest = [...found].sort((a, b) => b.date.localeCompare(a.date) || a.id.localeCompare(b.id))
  return {
    count: found.length,
    measure: 'total_php',
    sum: formatPeso(total(found)),
    order: 'newest',
    items: newest.slice(0, MAX_ITEMS).map((r) => ({
      id: r.id, date: r.date, merchant: r.merchant, category: r.category, value: formatPeso(r.total),
    })),
  }
}

type Example = (receipts: Counted[], today: string) => Worked

function lastMonth(today: string) {
  const range = periodFor('Monthly', addDays(periodFor('Monthly', today).start, -1))
  return { from: range.start, to: addDays(range.end, -1) }
}

const inRange = (receipts: Counted[], from: string, to: string) =>
  receipts.filter((r) => r.date >= from && r.date <= to)

const EXAMPLES: Record<(typeof ANALYST_EXAMPLES)[number], Example> = {
  'How much did I spend last month?': (receipts, today) => {
    const { from, to } = lastMonth(today)
    const found = inRange(receipts, from, to)
    const sum = total(found)
    return {
      sql: `SELECT round(sum(total_php), 2) AS total_php, count(*) AS receipt_count\nFROM v_receipts\nWHERE receipt_date BETWEEN '${from}' AND '${to}'`,
      interpretation: `Total spent from ${from} to ${to}.`,
      columns: ['total_php', 'receipt_count'],
      rows: found.length ? [[formatPeso(sum), count(found.length)]] : [],
      answer: found.length
        ? `Last month you spent ${formatPeso(sum)} across ${count(found.length)} receipt${found.length === 1 ? '' : 's'}.`
        : null,
      found,
    }
  },

  'What are my top 5 merchants by spending?': (receipts) => {
    const top = sumBy(receipts, (r) => r.merchant ?? '(no merchant)').slice(0, 5)
    return {
      sql: 'SELECT merchant, round(sum(total_php), 2) AS total_php\nFROM v_receipts\nGROUP BY merchant\nORDER BY total_php DESC\nLIMIT 5',
      interpretation: 'The 5 merchants with the highest total spending, all time.',
      columns: ['merchant', 'total_php'],
      rows: top.map(([m, v]) => [m, formatPeso(v)]),
      answer: top.length ? `Your top merchants by spending are ${list(top)}.` : null,
    }
  },

  'Break down my spending by category last month': (receipts, today) => {
    const { from, to } = lastMonth(today)
    const found = inRange(receipts, from, to)
    const byCategory = sumBy(found, (r) => r.category ?? 'Other')
    return {
      sql: `SELECT category, round(sum(total_php), 2) AS total_php\nFROM v_receipts\nWHERE receipt_date BETWEEN '${from}' AND '${to}'\nGROUP BY category\nORDER BY total_php DESC`,
      interpretation: `Spending per category from ${from} to ${to}.`,
      columns: ['category', 'total_php'],
      rows: byCategory.map(([c, v]) => [c, formatPeso(v)]),
      answer: byCategory.length ? `Last month by category: ${list(byCategory)}.` : null,
      found,
    }
  },

  'Magkano ang ginastos ko sa pagkain ngayong taon?': (receipts, today) => {
    const year = periodFor('Yearly', today)
    const to = addDays(year.end, -1)
    const found = inRange(receipts, year.start, to).filter((r) => r.category === 'Food')
    const sum = total(found)
    return {
      sql: `SELECT round(sum(total_php), 2) AS total_php\nFROM v_receipts\nWHERE category = 'Food' AND receipt_date BETWEEN '${year.start}' AND '${to}'`,
      interpretation: `Total spent on Food from ${year.start} to ${to}.`,
      columns: ['total_php'],
      rows: found.length ? [[formatPeso(sum)]] : [],
      answer: found.length ? `Ngayong taon, ${formatPeso(sum)} ang nagastos mo sa Food.` : null,
      found,
    }
  },
}

const BY_QUESTION = new Map(Object.entries(EXAMPLES).map(([q, example]) => [normalize(q), example]))

/** The demo's answer: one of the example questions worked out from `receipts`, or NEEDS_APP. */
export function demoAnswer(question: string, receipts: Receipt[], today: string): AnalystAnswer {
  const base: AnalystAnswer = {
    answer: NEEDS_APP, sql: null, interpretation: null, columns: [], rows: [], truncated: false, attempts: 0,
    model: null, sqlCached: false, answerCached: false, latencyMs: 0, costUsd: 0, unconfirmedCount: 0,
    undatedCount: 0, routing: [], refused: false, failed: true, receipts: null,
  }
  const example = BY_QUESTION.get(normalize(question))
  if (!example) return base

  const counted = receipts.filter(
    (r): r is Counted => r.status === 'Confirmed' && r.date != null && r.total != null,
  )
  const worked = example(counted, today)
  const unconfirmedCount = receipts.filter((r) => WAITING.includes(r.status)).length
  const undatedCount = receipts.filter((r) => r.status === 'Confirmed' && r.date == null).length
  const review = reviewLines(unconfirmedCount, undatedCount)
  const text = worked.answer ?? `${NOTHING_FOUND}\nI looked for: ${worked.interpretation}`
  return {
    ...base,
    answer: review ? `${text}\n\n${review}` : text,
    unconfirmedCount,
    undatedCount,
    sql: worked.sql,
    interpretation: worked.interpretation,
    columns: worked.answer ? worked.columns : [],
    rows: worked.answer ? worked.rows : [],
    receipts: worked.answer && worked.found?.length ? receiptsBehind(worked.found) : null,
    attempts: 1,
    model: 'demo',
    failed: false,
  }
}
