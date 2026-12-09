// What only the demo site shows (`npm run build:demo`): a banner saying it's a demo, sample receipts to "upload",
// and, while the author runs scripts/live-demo.ps1, a note that visitors' own photos are read on the author's PC.
import { useEffect, useState } from 'react'
import { clearDemo, hasLiveDemo, liveAsks, liveStatus, resetDemo, SAMPLE_PHOTOS } from './demoApi'
import type { LiveStatus } from './liveReader'

/** The author's PC, if it's reading photos right now: undefined while checking, null when it isn't (or with no live demo). */
function useLiveStatus(): LiveStatus | null | undefined {
  const [status, setStatus] = useState<LiveStatus | null>()
  useEffect(() => {
    let current = true
    liveStatus().then((s) => {
      if (current) setStatus(s)
    })
    return () => {
      current = false
    }
  }, [])
  return status
}

/** True while the author's PC will answer questions too (checked once on mount; undefined while checking). */
function useLiveAsks(): boolean | undefined {
  const [on, setOn] = useState<boolean>()
  useEffect(() => {
    let current = true
    liveAsks().then((v) => {
      if (current) setOn(v)
    })
    return () => {
      current = false
    }
  }, [])
  return on
}

/** Above the Ask page's question box while questions go to the author's PC. */
export function LiveAskNotice() {
  const live = useLiveAsks()
  if (!live) return null
  return (
    <p className="live-note" role="status">
      While the author's PC is on, your question and your demo receipts' fields are sent there to answer it; nothing is
      kept.
    </p>
  )
}

/** The label before the Ask page's example questions. */
export function AskExamplesLabel() {
  const live = useLiveAsks()
  if (live) return <span className="muted">Any question works. Or try:</span>
  if (live === false)
    return (
      <span className="muted">
        {hasLiveDemo()
          ? "Other questions need the author's PC, which is off right now. Try:"
          : "Other questions need the AI model, which this site doesn't have. Try:"}
      </span>
    )
  return <span className="muted">Try:</span>
}

/** What the banner says about the AI model: on (the author's PC), off, or none at all on this build. */
function LiveAiStatus({ live }: { live: LiveStatus | null | undefined }) {
  if (live === undefined) return null // still checking: say nothing rather than flash "off"
  if (live)
    return (
      <>
        {' '}
        <strong>Live AI: on.</strong>{' '}
        {'questionsPerVisitorPerHour' in live
          ? "Photos you add and questions you ask go to the author's PC, then are deleted."
          : "Photos you add go to the author's PC to be read, then are deleted."}
      </>
    )
  if (!hasLiveDemo()) return <> The AI model isn't on this site: you see answers the real model gave earlier.</>
  return (
    <>
      {' '}
      <strong>Live AI: off.</strong> The model runs on the author's PC, which isn't on right now; you see answers it
      gave earlier.
    </>
  )
}

export function DemoBanner() {
  const live = useLiveStatus()
  return (
    <div className="demo-banner" role="note">
      <span>
        <strong>Demo</strong> with made-up receipts.
        <LiveAiStatus live={live} />
      </span>
      <span className="demo-actions">
        <button
          className="small"
          onClick={() => {
            clearDemo()
            window.location.assign('/upload')
          }}
        >
          Start empty
        </button>
        <button
          className="small"
          onClick={() => {
            resetDemo()
            window.location.assign('/')
          }}
        >
          Reset demo
        </button>
      </span>
    </div>
  )
}

/** The demo's footer: where visitors' data goes, which depends on whether the author's PC is on. */
export function DemoFooter() {
  const live = useLiveStatus()
  return live
    ? "Demo site: your receipts stay in your browser; only photos and questions you send go to the author's PC, and nothing is kept there."
    : 'Demo site: nothing you do here leaves your browser.'
}

/** The synthetic receipts from eval/make_demo_receipts.py; picking one "uploads" it like a real photo. */
export function SamplePicker({ onPick }: { onPick: (file: File) => void }) {
  const [busy, setBusy] = useState<string>()
  const live = useLiveStatus()

  async function pick(sample: (typeof SAMPLE_PHOTOS)[number]) {
    setBusy(sample.key)
    try {
      const blob = await (await fetch(sample.url)).blob()
      onPick(new File([blob], sample.fileName, { type: 'image/jpeg' }))
    } finally {
      setBusy(undefined)
    }
  }

  return (
    <div className="sample-picker">
      {live && (
        <p className="live-note" role="status">
          <strong>The author's PC is online.</strong> Photos you add are read there by {live.model}, then deleted;
          nothing is kept. Don't upload receipts with personal details.
          {live.perVisitorPerHour != null && ` Up to ${live.perVisitorPerHour} an hour.`}
        </p>
      )}
      <h2>Try a sample receipt</h2>
      <p className="muted">
        These made-up receipts were read earlier by the real model; picking one replays its actual answer (mistakes
        included) after the time it really took.
      </p>
      <div className="sample-grid">
        {SAMPLE_PHOTOS.map((s) => (
          <button key={s.key} className="sample" onClick={() => pick(s)} disabled={busy === s.key}>
            <img src={s.url} alt="" loading="lazy" />
            <span>{s.key.replaceAll('-', ' ')}</span>
          </button>
        ))}
      </div>
    </div>
  )
}
