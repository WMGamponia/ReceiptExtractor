import { useCallback, useEffect, useMemo, useRef, useState, type FormEvent } from 'react'
import { Link } from 'react-router-dom'
import { ANALYST_EXAMPLES, api, IS_DEMO, type AnalystAnswer, type AnalystUsage, type AnswerReceipts } from '../api'
import {
  analystBadge, answerParagraphs, canSort, columnLabel, initialSort, isNumericColumn, nextSort, RECEIPTS_PAGE, receiptsSummary, sortItems,
  type ReceiptSort,
} from '../ask'
import { ErrorBox } from '../components'
import { formatDate } from '../format'
import { AskExamplesLabel, LiveAskNotice } from '../demo/DemoParts'

const MAX_LENGTH = 500 // AnalystService.MaxQuestionLength
const THINKING = 'Thinking... (the first question can take a while if the model is loading)'

export function AskPage() {
  const [question, setQuestion] = useState('')
  const [answer, setAnswer] = useState<AnalystAnswer>()
  const [waiting, setWaiting] = useState(false)
  const [error, setError] = useState<string>()
  const [usage, setUsage] = useState<AnalystUsage>()
  const pending = useRef<AbortController | null>(null)

  const loadUsage = useCallback(() => {
    if (IS_DEMO) return
    api.getAnalystUsage().then(setUsage, () => setUsage(undefined)) // usage is extra: no error box for it
  }, [])

  useEffect(() => {
    loadUsage()
    return () => pending.current?.abort() // leaving the page: stop waiting for the answer
  }, [loadUsage])

  async function ask(text: string) {
    const q = text.trim()
    if (!q || waiting) return
    setQuestion(q)
    setWaiting(true)
    setError(undefined)
    setAnswer(undefined)
    const controller = new AbortController()
    pending.current = controller
    try {
      setAnswer(await api.askAnalyst(q, controller.signal))
      loadUsage()
    } catch (e) {
      if (!controller.signal.aborted) setError((e as Error).message)
    } finally {
      if (pending.current === controller) pending.current = null
      setWaiting(false)
    }
  }

  function submit(e: FormEvent) {
    e.preventDefault()
    void ask(question)
  }

  return (
    <section>
      <h1>Ask about your spending</h1>

      {IS_DEMO && <LiveAskNotice />}
      <form onSubmit={submit} className="ask-form">
        <textarea
          aria-label="Your question"
          value={question}
          maxLength={MAX_LENGTH}
          rows={2}
          placeholder="e.g. How much did I spend on food last month?"
          onChange={(e) => setQuestion(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === 'Enter' && !e.shiftKey) {
              e.preventDefault()
              void ask(question)
            }
          }}
        />
        <button type="submit" className="primary" disabled={waiting || !question.trim()}>
          Ask
        </button>
      </form>

      <div className="ask-examples">
        {IS_DEMO ? <AskExamplesLabel /> : <span className="muted">Try:</span>}
        {ANALYST_EXAMPLES.map((q) => (
          <button key={q} type="button" className="small" disabled={waiting} onClick={() => void ask(q)}>
            {q}
          </button>
        ))}
      </div>

      {waiting && (
        <p className="muted ask-thinking" role="status">
          <span className="spinner" aria-hidden /> {THINKING}
        </p>
      )}
      <ErrorBox message={error} />
      {answer && <Answer answer={answer} />}

      {!IS_DEMO && usage && <Usage usage={usage} />}

      <p className="muted small-print">
        Answers come from confirmed receipts only. The analyst only reads: it can't change or delete anything.
      </p>
    </section>
  )
}

function Answer({ answer }: { answer: AnalystAnswer }) {
  const paragraphs = answerParagraphs(answer.answer)
  const unanswered = answer.failed || answer.refused
  const numeric = answer.columns.map((_, j) => isNumericColumn(answer.rows, j))
  return (
    <div className="ask-answer">
      <div className={unanswered ? 'notice notice-warn' : 'ask-text'} role={unanswered ? 'status' : undefined}>
        {paragraphs.map((p, i) => (
          <p key={i}>
            {p.split('\n').map((line, j) => (
              <span key={j}>
                {j > 0 && <br />}
                {line}
              </span>
            ))}
          </p>
        ))}
      </div>
      {answer.interpretation && <p className="muted">I looked for: {answer.interpretation}</p>}

      {answer.columns.length > 0 && (
        <div className="ask-table-wrap">
          <table className="ask-table">
            <thead>
              <tr>
                {answer.columns.map((c, j) => (
                  <th key={c} className={numeric[j] ? 'num' : undefined} title={c}>
                    {columnLabel(c)}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {answer.rows.map((row, i) => (
                <tr key={i}>
                  {row.map((value, j) => (
                    <td key={j} className={numeric[j] ? 'num' : undefined}>
                      {value}
                    </td>
                  ))}
                </tr>
              ))}
            </tbody>
          </table>
          {answer.truncated && <p className="muted small-print">Showing the first {answer.rows.length} rows.</p>}
        </div>
      )}

      {answer.receipts && <ReceiptsBehind key={answer.sql ?? ''} receipts={answer.receipts} />}

      {answer.sql && (
        <details className="ask-sql">
          <summary>SQL</summary>
          <pre>{answer.sql}</pre>
        </details>
      )}

      {(answer.model || answer.latencyMs > 0) && <span className="badge ask-badge">{analystBadge(answer)}</span>}
    </div>
  )
}

/** The receipts behind an answer: collapsed, 25 at a time, sortable in the browser when the whole list is here. */
function ReceiptsBehind({ receipts }: { receipts: AnswerReceipts }) {
  const [shown, setShown] = useState(RECEIPTS_PAGE)
  const [sort, setSort] = useState<ReceiptSort>(() => initialSort(receipts))
  const sortable = canSort(receipts)
  const items = useMemo(
    () => (sortable ? sortItems(receipts.items, sort) : receipts.items),
    [receipts.items, sort, sortable],
  )
  const more = receipts.count - receipts.items.length
  const pick = (key: ReceiptSort['key']) => {
    setSort((current) => nextSort(current, key))
    setShown(RECEIPTS_PAGE)
  }
  const arrow = (key: ReceiptSort['key']) => (sort.key === key ? (sort.dir === 'desc' ? ' ↓' : ' ↑') : '')

  return (
    <details className="ask-sql ask-receipts">
      <summary>{receiptsSummary(receipts)}</summary>
      {sortable && receipts.items.length > 1 && (
        <div className="ask-receipts-sort" role="group" aria-label="Sort the receipts">
          {(['date', 'amount'] as const).map((key) => (
            <button key={key} type="button" className={sort.key === key ? 'tab tab-active' : 'tab'}
              aria-pressed={sort.key === key} onClick={() => pick(key)}>
              {key === 'date' ? 'Date' : 'Amount'}
              {arrow(key)}
            </button>
          ))}
        </div>
      )}
      {!sortable && receipts.order !== 'newest' && (
        <p className="muted small-print">{receipts.order === 'largest' ? 'Largest first' : 'Smallest first'}</p>
      )}
      <div className="ask-table-wrap">
        <table className="ask-table">
          <tbody>
            {items.slice(0, shown).map((r) => (
              <tr key={r.id}>
                <td>
                  <Link to={`/receipts/${r.id}`}>{formatDate(r.date)}</Link>
                </td>
                <td>{r.merchant ?? '(no merchant)'}</td>
                <td>{r.category ?? ''}</td>
                <td className="num">{r.value}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      {shown < items.length && (
        <button type="button" className="small" onClick={() => setShown((n) => n + RECEIPTS_PAGE)}>
          Show {Math.min(RECEIPTS_PAGE, items.length - shown)} more
        </button>
      )}
      {shown >= items.length && more > 0 && (
        <p className="muted small-print">and {more.toLocaleString('en-US')} more</p>
      )}
    </details>
  )
}

function Usage({ usage }: { usage: AnalystUsage }) {
  const maxCalls = Math.max(1, ...usage.perDay.map((d) => d.calls))
  return (
    <>
      <h2>Usage (last {usage.days} days)</h2>
      {usage.calls === 0 ? (
        <p className="empty">No questions asked yet.</p>
      ) : (
        <>
          <div className="stats">
            <div className="stat">
              <span className="stat-label">Model calls</span>
              <span className="stat-value">{usage.calls}</span>
            </div>
            <div className="stat">
              <span className="stat-label">From cache</span>
              <span className="stat-value">{Math.round(usage.cacheHitRate * 100)}%</span>
            </div>
            <div className="stat">
              <span className="stat-label">Escalated</span>
              <span className="stat-value">{usage.escalations}</span>
            </div>
            <div className="stat">
              <span className="stat-label">Cost</span>
              <span className="stat-value">${usage.costUsd.toFixed(2)}</span>
            </div>
          </div>
          {usage.byTier.length > 0 && (
            <p className="muted">
              By model:{' '}
              {usage.byTier.map((t) => `${t.tier} ${Math.round(t.share * 100)}% (${t.calls})`).join(', ')}
              {usage.fallbacks > 0 && ` · ${usage.fallbacks} fallback${usage.fallbacks === 1 ? '' : 's'}`}
              {usage.failures > 0 && ` · ${usage.failures} failed`}
            </p>
          )}
          <div className="history ask-usage-days" role="img" aria-label={`Model calls per day, last ${usage.days} days`}>
            {usage.perDay.map((d) => (
              <span key={d.date} className="history-col" title={`${d.date}: ${d.calls} calls, $${d.costUsd.toFixed(2)}`}>
                <span className="history-bar" style={{ height: `${d.calls === 0 ? 0 : Math.max(2, (d.calls / maxCalls) * 100)}%` }} />
              </span>
            ))}
          </div>
        </>
      )}
    </>
  )
}
