import { describe, expect, it } from 'vitest'
import { analystBadge, answerParagraphs } from './ask'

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
