/// <reference types="vite/client" />

interface ImportMetaEnv {
  /** Live demo: the author's PC through Tailscale Funnel (a Cloudflare Pages build variable). Unset: no live demo. */
  readonly VITE_LIVE_URL?: string
}

/** Year.Month.Day.X, from git when the app was built (web/version.ts); null when it couldn't be told. */
declare const __APP_VERSION__: string | null
