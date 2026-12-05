import { existsSync, mkdtempSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { afterAll, describe, expect, it } from 'vitest'
import { newestOf, parseLog, sourceDates } from '../../scripts/source-dates.mjs'
import { pageSources } from '../site/prerender'

/**
 * The dates behind both sitemaps' `<lastmod>`. A wrong date here is worse than none: a crawler
 * that sees dates move without the pages moving stops reading them.
 */
describe('parseLog', () => {
  const log = [
    '\u00002026-12-01',
    'content/en/cli.md',
    'content/de/cli.md',
    '',
    '\u00002026-11-08',
    'content/en/cli.md',
    'content/en/triggers.md',
    '',
  ].join('\n')

  it('keeps the newest date per path', () => {
    const dates = parseLog(log)
    expect(dates.get('content/en/cli.md')).toBe('2026-12-01')
    expect(dates.get('content/de/cli.md')).toBe('2026-12-01')
    expect(dates.get('content/en/triggers.md')).toBe('2026-11-08')
  })

  it('reports nothing for a path the log never names', () => {
    expect(parseLog(log).get('content/en/alerting.md')).toBeUndefined()
  })

  it('ignores paths before the first date line', () => {
    expect(parseLog('content/en/cli.md\n').size).toBe(0)
  })
})

describe('newestOf', () => {
  const dates = new Map([
    ['src/site/videos.json', '2026-10-10'],
    ['src/site/videos.ts', '2026-11-02'],
    ['src/site/experience/markup.ts', '2026-09-30'],
    ['src/site/experience/missions.ts', '2026-10-20'],
  ])

  it('takes the last change among several files', () => {
    expect(newestOf(dates, ['src/site/videos.json', 'src/site/videos.ts'])).toBe('2026-11-02')
  })

  it('covers a whole directory through a trailing slash', () => {
    expect(newestOf(dates, ['src/site/experience/'])).toBe('2026-10-20')
  })

  it('reports nothing when no source is known', () => {
    expect(newestOf(dates, ['src/site/legal/impressum.de.html'])).toBeUndefined()
  })
})

describe('sourceDates', () => {
  const outside = mkdtempSync(join(tmpdir(), 'np-dates-'))
  afterAll(() => rmSync(outside, { recursive: true, force: true }))

  it('reports nothing outside a checkout instead of guessing', () => {
    expect(sourceDates(outside, ['content']).size).toBe(0)
  })

  it('finds a date for every source the website names, so a rename cannot undate a page', () => {
    const dates = sourceDates(fileURLToPath(new URL('../..', import.meta.url)), ['src/site'])
    for (const sources of Object.values(pageSources)) {
      for (const source of sources) {
        expect(existsSync(new URL(`../../${source}`, import.meta.url)), source).toBe(true)
        if (dates.size > 0) expect(newestOf(dates, [source]), source).toMatch(/^\d{4}-\d{2}-\d{2}$/)
      }
    }
  })
})
