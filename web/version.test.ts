import { describe, expect, it } from 'vitest'
import { calendarVersion } from './version.ts'

describe('calendarVersion', () => {
  it("is the newest commit's day plus how many commits that day", () => {
    expect(calendarVersion(['2026-12-10', '2026-12-10', '2026-12-10', '2026-12-09'])).toBe('2026.12.10.3')
  })

  it('has no leading zeros', () => {
    expect(calendarVersion(['2027-01-05', '2026-12-31'])).toBe('2027.1.5.1')
  })

  it('counts only the run of commits on the newest day', () => {
    expect(calendarVersion(['2026-12-10', '2026-12-09', '2026-12-10'])).toBe('2026.12.10.1')
  })

  it('is null without commits', () => {
    expect(calendarVersion([])).toBeNull()
  })
})
