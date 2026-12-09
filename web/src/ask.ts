// Helpers for the Ask page (pages/AskPage.tsx).
import type { AnalystAnswer, AnswerReceiptItem, AnswerReceipts } from './api'

/** The answer's paragraphs: the analyst separates the review notes from the answer with a blank line. */
export function answerParagraphs(text: string): string[] {
  return text
    .split(/\n\s*\n/)
    .map((p) => p.trim())
    .filter((p) => p.length > 0)
}

/** "qwen3-vl:8b-instruct · cached · $0.00 · 1.2 s": the model (without its tier), cache, cost and time. */
export function analystBadge(
  a: Pick<AnalystAnswer, 'model' | 'sqlCached' | 'answerCached' | 'costUsd' | 'latencyMs'>,
): string {
  const parts: string[] = []
  if (a.model) parts.push(a.model.slice(a.model.indexOf(':') + 1))
  if (a.sqlCached && a.answerCached) parts.push('cached')
  else if (a.sqlCached) parts.push('SQL cached')
  parts.push(`$${a.costUsd.toFixed(2)}`)
  parts.push(`${(a.latencyMs / 1000).toFixed(1)} s`)
  return parts.join(' · ')
}

/** A result column header for people: "total_php" → "Total (₱)", "merchant" → "Merchant". Display only. */
export function columnLabel(name: string): string {
  const words = name.replace(/_php$/i, ' (₱)').replace(/_/g, ' ').trim()
  return words.charAt(0).toUpperCase() + words.slice(1)
}

/** True when every non-empty cell looks like a number or peso amount, so the column is right-aligned. */
export function isNumericColumn(rows: string[][], column: number): boolean {
  const cells = rows.map((r) => r[column]).filter((v) => v != null && v !== '')
  return cells.length > 0 && cells.every((v) => /^-?₱?-?[\d,]+(\.\d+)?%?$/.test(v.trim()))
}

// --- The receipts behind an answer (docs/superpowers/specs/2026-12-05-answer-receipts-design.md) -------------------

/** Rows shown at a time; "Show 25 more" adds the next page. */
export const RECEIPTS_PAGE = 25

const MEASURE_LABELS: Record<string, string> = {
  vat_php: 'VAT',
  vatable_sales_php: 'VATable sales',
  vat_exempt_php: 'VAT-exempt sales',
  discount_php: 'Discount',
  service_charge_php: 'Service charge',
}

/** "The 6 receipts behind this answer · ₱746.75" (the measure's label first when it isn't the total). */
export function receiptsSummary(r: AnswerReceipts): string {
  const label = MEASURE_LABELS[r.measure]
  const sum = label ? `${label} ${r.sum}` : r.sum
  const what = r.count === 1 ? 'The receipt' : `The ${r.count.toLocaleString('en-US')} receipts`
  return `${what} behind this answer · ${sum}`
}

export interface ReceiptSort {
  key: 'date' | 'amount'
  dir: 'asc' | 'desc'
}

/** Sorting is in the browser, so only when every receipt was received (the server sends at most 200). */
export const canSort = (r: AnswerReceipts) => r.items.length === r.count

export function initialSort(r: AnswerReceipts): ReceiptSort {
  if (r.order === 'largest') return { key: 'amount', dir: 'desc' }
  if (r.order === 'smallest') return { key: 'amount', dir: 'asc' }
  return { key: 'date', dir: 'desc' }
}

/** The same key flips its direction; another key starts newest/largest first. */
export const nextSort = (current: ReceiptSort, key: ReceiptSort['key']): ReceiptSort =>
  current.key === key ? { key, dir: current.dir === 'asc' ? 'desc' : 'asc' } : { key, dir: 'desc' }

/** "₱1,250.50" → 1250.5; "none" → null. */
function amount(value: string): number | null {
  const n = Number(value.replace(/[^0-9.-]/g, ''))
  return value === 'none' || value.trim() === '' || Number.isNaN(n) ? null : n
}

/** A sorted copy. Receipts without a value go last either way; ties are newest first. */
export function sortItems(items: AnswerReceiptItem[], sort: ReceiptSort): AnswerReceiptItem[] {
  const sign = sort.dir === 'asc' ? 1 : -1
  const byDate = (a: AnswerReceiptItem, b: AnswerReceiptItem) => (a.date ?? '').localeCompare(b.date ?? '')
  return [...items].sort((a, b) => {
    if (sort.key === 'date') return sign * byDate(a, b)
    const x = amount(a.value)
    const y = amount(b.value)
    if (x === null || y === null) return x === y ? -byDate(a, b) : x === null ? 1 : -1
    return sign * (x - y) || -byDate(a, b)
  })
}
