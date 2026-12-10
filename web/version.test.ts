import { describe, expect, it } from 'vitest'
import { calendarVersion } from './version.ts'

describe('calendarVersion', () => {
  it("is the newest commit's day plus how many commits that day", () => {
    expect(calendarVersion(['2026-12-10', '2026-12-10', '2026-12-10', '2026-12-09'])).toBe('26.12.10.3')
  })

  it('has a two-digit year and no leading zeros', () => {
    expect(calendarVersion(['2026-08-01', '2026-07-31'])).toBe('26.8.1.1')
    expect(calendarVersion(['2107-01-05'])).toBe('7.1.5.1')
  })

  it('counts only the run of commits on the newest day', () => {
    expect(calendarVersion(['2026-12-10', '2026-12-09', '2026-12-10'])).toBe('26.12.10.1')
  })

  it('is null without commits', () => {
    expect(calendarVersion([])).toBeNull()
  })
})
