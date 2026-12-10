// The app's version, YY.M.D.X (26.8.1.1: two-digit year, no leading zeros): the day of the newest commit and how many
// commits landed that day (on main, each merged PR is one: first-parent history). Worked out when the web app is built
// (vite.config.ts) and shown in the footer. APP_VERSION overrides it, for builds without the git history (Docker copies no .git).
import { execFileSync } from 'node:child_process'

/** Commit days (YYYY-MM-DD), newest first -> "26.12.10.3"; null without commits. */
export function calendarVersion(days: string[]): string | null {
  if (days.length === 0) return null
  const newest = days[0]
  let count = 0
  while (count < days.length && days[count] === newest) count++
  const [year, month, day] = newest.split('-').map(Number)
  return `${year % 100}.${month}.${day}.${count}`
}

/**
 * This checkout's version, or null when it can't be told (no git, or a shallow clone that may be missing commits).
 * Cloudflare Pages builds from a shallow clone, so there it fetches the rest of the history first.
 */
export function appVersion(): string | null {
  if (process.env.APP_VERSION) return process.env.APP_VERSION
  const git = (...args: string[]) =>
    execFileSync('git', args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim()
  try {
    if (git('rev-parse', '--is-shallow-repository') === 'true') {
      if (!process.env.CF_PAGES) return unknown('shallow clone (set APP_VERSION)')
      git('fetch', '--unshallow', '--quiet')
    }
    // %cd in the commit's own time zone, so a build anywhere gives the same version.
    const days = git('log', '--first-parent', '--max-count=200', '--format=%cd', '--date=format:%Y-%m-%d', 'HEAD')
    return calendarVersion(days.split('\n').filter(Boolean))
  } catch (e) {
    return unknown(String((e as { stderr?: unknown }).stderr || (e as Error).message).trim())
  }
}

/** No version: says why in the build output, so a footer without one can be traced. */
function unknown(why: string): null {
  console.warn(`[version] no version for the footer: ${why}`)
  return null
}
