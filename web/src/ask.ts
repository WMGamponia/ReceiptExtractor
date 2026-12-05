// Helpers for the Ask page (pages/AskPage.tsx).
import type { AnalystAnswer } from './api'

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
