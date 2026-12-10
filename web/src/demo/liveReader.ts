// The live demo (docs/superpowers/specs/2026-09-28-live-demo-design.md): while the author runs scripts/live-demo.ps1,
// visitors' own photos are read on the author's PC (the API's LiveDemo mode, through Tailscale Funnel at VITE_LIVE_URL).
// This module only talks to it; demoApi decides what happens to the receipts.
import type { AnalystAnswer, Category, LockableField, ReceiptStatus, ReceiptUpdate } from '../api'
import type { Scored } from '../confidence'

export interface LiveStatus {
  model: string
  perVisitorPerHour: number | null
  questionsPerVisitorPerHour?: number | null // the key exists only on a PC that has /api/ask
}

/** Re-extract: the fields the visitor corrected. The PC tells the model they're correct and keeps them. */
export interface LiveHints {
  fields: ReceiptUpdate
  locked: LockableField[]
}

export interface LiveAnswer {
  fields: ReceiptUpdate
  extractionSeconds: number
  confidence?: Scored | null // null/missing: the PC runs a version without scores
}

/** What the PC is told about one receipt when asked a question; receipts that aren't confirmed go as id and status only. */
export interface LiveReceipt {
  id: string
  status: ReceiptStatus
  merchant?: string | null
  date?: string | null
  total?: number | null
  vatAmount?: number | null
  vatableSales?: number | null
  vatExemptSales?: number | null
  discount?: number | null
  serviceCharge?: number | null
  category?: Category | null
}

/** The PC refused the question itself (400), as opposed to being off or busy: the demo answers it without the PC. */
export class LiveRejected extends Error {}

export interface LiveReader {
  /** The author's PC, if it's reading photos right now; null when it isn't. Remembered for 30 seconds. */
  status(): Promise<LiveStatus | null>
  /**
   * Waits for this photo's turn (at most IN_FLIGHT at once, in the order picked), calls `onStart` and sends it (with `hints` for Re-extract). `onStart` returning false skips it (null). Errors carry a
   * message for the visitor.
   */
  read(file: File, onStart: () => boolean, hints?: LiveHints): Promise<LiveAnswer | null>
  /** Asks a question over the visitor's receipts. Doesn't wait in the photo line; the PC keeps nothing. */
  ask(question: string, receipts: LiveReceipt[], today: string, signal?: AbortSignal): Promise<AnalystAnswer>
}

export const WENT_OFFLINE = "The author's PC went offline; try again later."

const MAX_PHOTO_BYTES = 15 * 1024 * 1024
const TOO_BIG = 'File must be between 1 byte and 15 MB.' // the service's own message

/**
 * Photos of one visitor's batch sent at once: one being read, the next already uploaded and waiting, so the PC starts
 * it as soon as the first is done instead of waiting for the phone to upload it. Not more: the PC's line is shared by
 * every visitor and holds LiveDemo:MaxWaiting (3) + 1; anything past that is told the PC is busy.
 */
const IN_FLIGHT = 2

const STATUS_TIMEOUT_MS = 3000
const STATUS_CACHE_MS = 30_000

interface Reading {
  fields: Omit<ReceiptUpdate, 'category'>
  category: Category | null
  extractionSeconds: number
  confidence?: Scored | null
}

export function createLiveReader(
  baseUrl: string | undefined,
  fetchFn: typeof fetch = (input, init) => fetch(input, init),
): LiveReader | undefined {
  if (!baseUrl) return undefined
  const base = baseUrl.replace(/\/+$/, '')
  let cached: { at: number; value: LiveStatus | null } | undefined
  let sending = 0
  const waiting: Array<() => void> = [] // photos waiting for a free place, oldest first

  const takePlace = () =>
    sending < IN_FLIGHT ? (sending++, Promise.resolve()) : new Promise<void>((resolve) => waiting.push(resolve))
  const freePlace = () => {
    const next = waiting.shift()
    if (next) next() // the place passes straight on
    else sending--
  }

  const remember = (value: LiveStatus | null) => {
    cached = { at: Date.now(), value }
    return value
  }

  async function status(): Promise<LiveStatus | null> {
    if (cached && Date.now() - cached.at < STATUS_CACHE_MS) return cached.value
    try {
      const response = await fetchFn(`${base}/api/live`, { signal: AbortSignal.timeout(STATUS_TIMEOUT_MS) })
      return remember(response.ok ? ((await response.json()) as LiveStatus) : null)
    } catch {
      return remember(null)
    }
  }

  async function send(file: File, hints: LiveHints | undefined): Promise<LiveAnswer> {
    // The service cuts off anything bigger before reading it (UploadRules.MaxBytes), with no message to show.
    if (file.size > MAX_PHOTO_BYTES) throw new Error(TOO_BIG)
    const body = new FormData()
    body.append('file', file)
    if (hints) body.append('hints', JSON.stringify(hints))
    let response: Response
    try {
      response = await fetchFn(`${base}/api/extract`, { method: 'POST', body })
    } catch {
      remember(null)
      throw new Error(WENT_OFFLINE)
    }
    if (!response.ok) throw new Error(await reason(response, () => remember(null)))
    const reading = (await response.json()) as Reading
    return {
      fields: { ...reading.fields, category: reading.category },
      extractionSeconds: reading.extractionSeconds,
      confidence: reading.confidence ?? null,
    }
  }

  async function read(file: File, onStart: () => boolean, hints?: LiveHints): Promise<LiveAnswer | null> {
    await takePlace()
    try {
      return onStart() ? await send(file, hints) : null
    } finally {
      freePlace() // a failed read doesn't hold up the next one
    }
  }

  async function ask(question: string, receipts: LiveReceipt[], today: string, signal?: AbortSignal): Promise<AnalystAnswer> {
    let response: Response
    try {
      response = await fetchFn(`${base}/api/ask`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ question, today, receipts }),
        signal,
      })
    } catch (e) {
      if (signal?.aborted) throw e
      remember(null)
      throw new Error(WENT_OFFLINE)
    }
    if (!response.ok) {
      const message = await reason(response, () => remember(null))
      throw response.status === 400 ? new LiveRejected(message) : new Error(message)
    }
    try {
      return (await response.json()) as AnalystAnswer
    } catch (e) {
      if (signal?.aborted) throw e
      remember(null) // a 200 that isn't JSON: Funnel's own page, not the service
      throw new Error(WENT_OFFLINE)
    }
  }

  return { status, read, ask }
}

/** The service's own message (ProblemDetails `detail`, or the first validation error); otherwise it's gone. */
async function reason(response: Response, wentOffline: () => void): Promise<string> {
  try {
    const problem = (await response.json()) as { detail?: string; errors?: Record<string, string[]> }
    const message = problem.detail ?? Object.values(problem.errors ?? {})[0]?.[0]
    if (message) return message
  } catch {
    // not JSON: Funnel's own error page when the service has stopped
  }
  wentOffline()
  return WENT_OFFLINE
}
