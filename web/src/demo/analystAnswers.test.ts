import { describe, expect, it } from 'vitest'
import { ANALYST_EXAMPLES, type Category, type Receipt, type ReceiptStatus } from '../api'
import reviewCases from '../../../tests/review-lines-cases.json'
import { demoAnswer, NEEDS_APP, NOTHING_FOUND, reviewLines } from './analystAnswers'

const TODAY = '2026-12-05'
const BLANK_LINE = '\n\n'

function receipt(merchant: string, date: string | null, total: number, category: Category = 'Food',
  status: ReceiptStatus = 'Confirmed'): Receipt {
  return {
    id: `${merchant}-${date}-${total}`, name: '', status, merchant, date, total, vatAmount: null, vatableSales: null,
    vatExemptSales: null, discount: null, serviceCharge: null, category, flags: [], corrections: [],
    extractionSeconds: null, error: null, originalFileName: 'r.jpg', uploadedAtUtc: '2026-12-01T00:00:00Z',
    confirmedAtUtc: null, imageUrl: '', confidence: null, fieldConfidence: {}, minConfidence: 0.95,
  }
}

const RECEIPTS: Receipt[] = [
  receipt('Jollibee', '2026-11-03', 250),
  receipt('Jollibee', '2026-11-30', 150.5),
  receipt('Grab', '2026-11-10', 180, 'Transport'),
  receipt('Meralco', '2026-11-15', 3200, 'Utilities'),
  receipt('Puregold', '2026-12-01', 1000, 'Groceries'), // this month, not last month
  receipt('Mang Inasal', '2026-01-02', 300), // this year
  receipt('Shell', '2025-12-31', 2000, 'Fuel'), // last year
  receipt('Lazada', '2026-11-20', 999, 'Shopping', 'NeedsReview'), // not confirmed: never counted
  receipt('Watsons', null, 500, 'Health'), // undated: never counted
]

const ask = (q: string, receipts = RECEIPTS) => demoAnswer(q, receipts, TODAY)

describe('demoAnswer', () => {
  it('totals last month', () => {
    const a = ask('How much did I spend last month?')
    expect(a.columns).toEqual(['total_php', 'receipt_count'])
    expect(a.rows).toEqual([['₱3,780.50', '4']])
    expect(a.sql).toContain("BETWEEN '2026-11-01' AND '2026-11-30'")
    expect(a.answer).toContain('₱3,780.50')
    expect(a.failed).toBe(false)
  })

  it('lists the top 5 merchants of all time', () => {
    const a = ask('What are my top 5 merchants by spending?')
    expect(a.columns).toEqual(['merchant', 'total_php'])
    expect(a.rows).toEqual([
      ['Meralco', '₱3,200.00'],
      ['Shell', '₱2,000.00'],
      ['Puregold', '₱1,000.00'],
      ['Jollibee', '₱400.50'],
      ['Mang Inasal', '₱300.00'],
    ])
    expect(a.answer).toContain('Meralco')
  })

  it('breaks last month down by category', () => {
    const a = ask('Break down my spending by category last month')
    expect(a.columns).toEqual(['category', 'total_php'])
    expect(a.rows).toEqual([
      ['Utilities', '₱3,200.00'],
      ['Food', '₱400.50'],
      ['Transport', '₱180.00'],
    ])
  })

  it('answers the Filipino food question for this year, in Filipino', () => {
    const a = ask('Magkano ang ginastos ko sa pagkain ngayong taon?')
    expect(a.rows).toEqual([['₱700.50']])
    expect(a.sql).toContain("category = 'Food'")
    expect(a.answer.split(BLANK_LINE)[0]).toBe('Ngayong taon, ₱700.50 ang nagastos mo sa Food.')
  })

  it('ignores case, spaces and trailing punctuation', () => {
    expect(ask('  how much did I   spend LAST month ').failed).toBe(false)
    expect(ask('Break down my spending by category last month?!').failed).toBe(false)
  })

  it('says it needs the app for any other question', () => {
    const a = ask('How much did I spend at Jollibee?')
    expect(a.answer).toBe(NEEDS_APP)
    expect(a.failed).toBe(true)
    expect(a.sql).toBeNull()
    expect(a.rows).toEqual([])
  })

  it('says nothing was found for an empty month', () => {
    const a = ask('How much did I spend last month?', [receipt('Puregold', '2026-12-01', 1000, 'Groceries')])
    expect(a.answer.startsWith(NOTHING_FOUND)).toBe(true)
    expect(a.rows).toEqual([])
    expect(a.failed).toBe(false)
  })

  it('notes the receipts it left out, like the real analyst', () => {
    const a = ask('How much did I spend last month?')
    expect(a.unconfirmedCount).toBe(1)
    expect(a.undatedCount).toBe(1)
    expect(a.answer.endsWith(BLANK_LINE + reviewLines(1, 1))).toBe(true)
    const empty = ask('How much did I spend last month?', [
      receipt('Puregold', '2026-12-01', 1000, 'Groceries'),
      receipt('Lazada', '2026-11-20', 999, 'Shopping', 'NeedsReview'),
    ])
    expect(empty.answer.startsWith(NOTHING_FOUND)).toBe(true)
    expect(empty.answer.endsWith(BLANK_LINE + reviewLines(1, 0))).toBe(true)
  })

  it('leaves the note out when every receipt counts', () => {
    const a = ask('What are my top 5 merchants by spending?', [receipt('Jollibee', '2026-11-03', 250)])
    expect(a.answer).not.toContain(BLANK_LINE)
  })

  it('answers every example question on the Ask page', () => {
    for (const q of ANALYST_EXAMPLES) expect(ask(q).failed, q).toBe(false)
  })
})

describe('reviewLines', () => {
  it.each(reviewCases.cases)('$unconfirmed waiting, $undated undated', ({ unconfirmed, undated, text }) =>
    expect(reviewLines(unconfirmed, undated)).toBe(text))
})

describe('the receipts behind a demo answer', () => {
  it('lists last month newest first, adding up to the answer', () => {
    const r = ask('How much did I spend last month?').receipts!
    expect(r).toMatchObject({ count: 4, measure: 'total_php', sum: '₱3,780.50', order: 'newest' })
    expect(r.items.map((i) => i.date)).toEqual(['2026-11-30', '2026-11-15', '2026-11-10', '2026-11-03'])
    expect(r.items[0]).toMatchObject({ merchant: 'Jollibee', category: 'Food', value: '₱150.50' })
  })

  it('lists the receipts behind the category breakdown', () => {
    const r = ask('Break down my spending by category last month').receipts!
    expect(r).toMatchObject({ count: 4, sum: '₱3,780.50' })
  })

  it('lists this year’s food receipts for the Filipino example', () => {
    const r = ask('Magkano ang ginastos ko sa pagkain ngayong taon?').receipts!
    expect(r).toMatchObject({ count: 3, sum: '₱700.50' })
  })

  it('has no list for a ranking or for nothing found', () => {
    expect(ask('What are my top 5 merchants by spending?').receipts).toBeNull()
    expect(ask('How much did I spend last month?', []).receipts).toBeNull()
    expect(ask('Who will win the election?').receipts).toBeNull()
  })

  it('sends at most 200 receipts, counting all of them', () => {
    const many = Array.from({ length: 250 }, (_, i) =>
      receipt(`Shop ${i}`, `2026-11-${String((i % 30) + 1).padStart(2, '0')}`, 10))
    const r = ask('How much did I spend last month?', many).receipts!
    expect(r.count).toBe(250)
    expect(r.items).toHaveLength(200)
    expect(r.sum).toBe('₱2,500.00')
  })
})
