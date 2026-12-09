import { describe, expect, it } from 'vitest'
import type { AnswerReceiptItem, AnswerReceipts } from './api'
import {
  analystBadge, answerParagraphs, canSort, columnLabel, initialSort, isNumericColumn, nextSort, RECEIPTS_PAGE,
  receiptsSummary, sortItems,
} from './ask'

describe('result table', () => {
  it('labels columns for people', () => {
    expect(columnLabel('total_php')).toBe('Total (₱)')
    expect(columnLabel('vat_exempt_php')).toBe('Vat exempt (₱)')
    expect(columnLabel('merchant')).toBe('Merchant')
    expect(columnLabel('receipt_count')).toBe('Receipt count')
  })

  it('right-aligns only columns of numbers', () => {
    const rows = [['Meralco', '₱12,594.00', '3', '2026-10'], ['Lazada', '₱9,743.75', '', '2026-11']]
    expect(isNumericColumn(rows, 0)).toBe(false)
    expect(isNumericColumn(rows, 1)).toBe(true)
    expect(isNumericColumn(rows, 2)).toBe(true)
    expect(isNumericColumn(rows, 3)).toBe(false)
    expect(isNumericColumn([], 0)).toBe(false)
  })
})

describe('answerParagraphs', () => {
  it('splits on blank lines', () => expect(answerParagraphs('A\n\nB')).toEqual(['A', 'B']))
  it('keeps one paragraph as is', () => expect(answerParagraphs('A')).toEqual(['A']))
  it('drops empty paragraphs and trims', () => expect(answerParagraphs(' A \n\n\n\nB\n')).toEqual(['A', 'B']))
})

describe('analystBadge', () => {
  const base = { model: 'local:qwen3-vl:8b-instruct', sqlCached: false, answerCached: false, costUsd: 0, latencyMs: 1234 }

  it('shows model, cache, cost and time', () =>
    expect(analystBadge({ ...base, sqlCached: true, answerCached: true })).toBe(
      'qwen3-vl:8b-instruct · cached · $0.00 · 1.2 s',
    ))
  it('says when only the SQL came from the cache', () =>
    expect(analystBadge({ ...base, sqlCached: true })).toContain('SQL cached'))
  it('says nothing about the cache otherwise', () => expect(analystBadge(base)).not.toContain('cached'))
  it('shows a cloud cost to the cent', () =>
    expect(analystBadge({ ...base, model: 'cloud:gpt-x', costUsd: 0.0234 })).toBe('gpt-x · $0.02 · 1.2 s'))
  it('leaves the model out when there was none', () =>
    expect(analystBadge({ ...base, model: null })).toBe('$0.00 · 1.2 s'))
})

describe('receipts behind an answer', () => {
  const item = (id: string, date: string, value: string): AnswerReceiptItem => ({
    id, date, merchant: 'Jollibee', category: 'Food', value,
  })
  const list = (over: Partial<AnswerReceipts> = {}): AnswerReceipts => ({
    count: 6, measure: 'total_php', sum: '₱746.75', order: 'newest', items: [], ...over,
  })

  it('sums up several receipts', () =>
    expect(receiptsSummary(list())).toBe('The 6 receipts behind this answer · ₱746.75'))
  it('sums up one receipt', () =>
    expect(receiptsSummary(list({ count: 1, sum: '₱245.50' }))).toBe('The receipt behind this answer · ₱245.50'))
  it('names a measure other than the total', () =>
    expect(receiptsSummary(list({ count: 365, measure: 'vat_php', sum: '₱12,345.67' }))).toBe(
      'The 365 receipts behind this answer · VAT ₱12,345.67',
    ))
  it('groups thousands in the count', () =>
    expect(receiptsSummary(list({ count: 1234 }))).toContain('The 1,234 receipts'))

  const items = [item('a', '2026-10-05', '₱100.00'), item('b', '2026-10-20', 'none'), item('c', '2026-10-12', '₱1,250.50')]

  it('can sort only a complete list', () => {
    expect(canSort(list({ count: 3, items }))).toBe(true)
    expect(canSort(list({ count: 619, items }))).toBe(false)
  })
  it('starts at the server order', () => {
    expect(initialSort(list())).toEqual({ key: 'date', dir: 'desc' })
    expect(initialSort(list({ order: 'largest' }))).toEqual({ key: 'amount', dir: 'desc' })
    expect(initialSort(list({ order: 'smallest' }))).toEqual({ key: 'amount', dir: 'asc' })
  })
  it('sorts by date both ways', () => {
    expect(sortItems(items, { key: 'date', dir: 'desc' }).map((i) => i.id)).toEqual(['b', 'c', 'a'])
    expect(sortItems(items, { key: 'date', dir: 'asc' }).map((i) => i.id)).toEqual(['a', 'c', 'b'])
  })
  it('sorts by amount with no value last both ways', () => {
    expect(sortItems(items, { key: 'amount', dir: 'desc' }).map((i) => i.id)).toEqual(['c', 'a', 'b'])
    expect(sortItems(items, { key: 'amount', dir: 'asc' }).map((i) => i.id)).toEqual(['a', 'c', 'b'])
  })
  it('flips the active sort and starts another one newest/largest first', () => {
    expect(nextSort({ key: 'date', dir: 'desc' }, 'date')).toEqual({ key: 'date', dir: 'asc' })
    expect(nextSort({ key: 'date', dir: 'asc' }, 'amount')).toEqual({ key: 'amount', dir: 'desc' })
  })
  it('shows 25 at a time', () => expect(RECEIPTS_PAGE).toBe(25))
})
