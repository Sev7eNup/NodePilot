import { mkdtempSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs'
import { join, relative, resolve } from 'node:path'
import { tmpdir } from 'node:os'
import { fileURLToPath } from 'node:url'
import { afterAll, describe, expect, it } from 'vitest'
import { prerenderDocs } from '../../scripts/prerender-docs.mjs'
import { sourceDates } from '../../scripts/source-dates.mjs'
import { allPages } from '../data/nav'
import { LANGUAGES } from '../i18n/languages'

/**
 * The documentation is one bundle with one shell; the prerenderer is what turns it into one
 * file per address. Without it every address would serve the same title and description again,
 * which is the whole reason the addresses stopped living in the URL fragment.
 */
const ORIGIN = 'https://x.test'

// A stand-in for the built index.html: only the tags the prerenderer rewrites.
const SHELL = [
  '<!doctype html>',
  '<html lang="en">',
  '  <head>',
  '    <title>NodePilot Documentation</title>',
  '    <meta',
  '      name="description"',
  '      content="shell"',
  '    />',
  '    <meta property="og:title" content="NodePilot Documentation" />',
  '    <meta property="og:description" content="shell" />',
  '    <meta property="og:url" content="https://x.test/docs/" />',
  '    <link rel="canonical" href="https://x.test/docs/" />',
  '    <link rel="alternate" hreflang="en" href="https://x.test/docs/en/" />',
  '    <link rel="alternate" hreflang="de" href="https://x.test/docs/de/" />',
  '    <link rel="alternate" hreflang="x-default" href="https://x.test/docs/en/" />',
  '    <meta name="robots" content="index, follow, max-image-preview:large" />',
  '    <meta name="np-docs-base" content="./" />',
  '    <script src="./legacy-hash-redirect.js"></script>',
  '    <script type="module" src="./assets/index.js"></script>',
  '  </head>',
  '  <body><div id="root"></div></body>',
  '</html>',
].join('\n')

const out = mkdtempSync(join(tmpdir(), 'np-docs-prerender-'))
mkdirSync(out, { recursive: true })
writeFileSync(join(out, 'index.html'), SHELL)
prerenderDocs(out, ORIGIN)

afterAll(() => rmSync(out, { recursive: true, force: true }))

function read(file) {
  return readFileSync(join(out, file), 'utf8')
}

function htmlFiles() {
  const files = []
  const walk = (dir) => {
    for (const entry of readdirSync(dir)) {
      const full = join(dir, entry)
      if (statSync(full).isDirectory()) walk(full)
      else if (entry.endsWith('.html')) files.push(relative(out, full).split('\\').join('/'))
    }
  }
  walk(out)
  return files.sort()
}

describe('prerenderDocs', () => {
  it('writes one directory per page in every language, plus an entry page each', () => {
    const expected = [
      'index.html',
      ...LANGUAGES.flatMap((lang) => [`${lang}/index.html`, ...allPages.map((page) => `${lang}/${page.path}/index.html`)]),
    ].sort()
    expect(htmlFiles()).toEqual(expected)
  })

  it('gives every page its own title and description', () => {
    const cli = read('en/cli/index.html')
    expect(cli).toContain('<title>CLI (np) — NodePilot Documentation</title>')
    expect(cli).not.toContain('content="shell"')
    expect(read('de/cli/index.html')).toContain('<title>CLI (np) — NodePilot Dokumentation</title>')
    // Even the shortest navigation title names the product in full, so no title reads as a stub.
    for (const lang of LANGUAGES) {
      for (const page of allPages) {
        const title = read(`${lang}/${page.path}/index.html`).match(/<title>([^<]*)<\/title>/)[1]
        expect(title.length, `${lang}/${page.path}`).toBeGreaterThanOrEqual(30)
      }
    }
  })

  it('ships the actual chapter with heading anchors and links before JavaScript runs', () => {
    const page = read('de/getting-started/quickstart/index.html')
    expect(page).toMatch(/<h1 id="schnelleinstieg" tabindex="-1">Schnelleinstieg<\/h1>/i)
    expect(page).toContain('hostInfo')
    expect(page).toContain('href="../../../de/getting-started/installation/"')
    expect(page).toContain('"@type":"TechArticle"')
    expect(page).not.toContain('<div id="root"></div>')
  })

  it('keeps section positions aligned across translated chapter outlines', () => {
    const outline = html => Array.from(html.matchAll(/<h([1-6]) id="/g), match => match[1])
    for (const { path } of allPages) {
      expect(outline(read(`de/${path}/index.html`)), path).toEqual(outline(read(`en/${path}/index.html`)))
    }
  })

  it('points each page at itself and at its translation', () => {
    const page = read('de/getting-started/quickstart/index.html')
    expect(page).toContain('<link rel="canonical" href="https://x.test/docs/de/getting-started/quickstart/"')
    expect(page).toContain('hreflang="de" href="https://x.test/docs/de/getting-started/quickstart/"')
    expect(page).toContain('hreflang="en" href="https://x.test/docs/en/getting-started/quickstart/"')
    expect(page).toContain('hreflang="x-default" href="https://x.test/docs/en/getting-started/quickstart/"')
    expect(page).toContain('<html lang="de"')
  })

  it('states how far up the documentation root is, so the same bundle works under any prefix', () => {
    expect(read('en/cli/index.html')).toContain('<meta name="np-docs-base" content="../../"')
    expect(read('de/getting-started/quickstart/index.html')).toContain('<meta name="np-docs-base" content="../../../"')
    expect(read('en/index.html')).toContain('<meta name="np-docs-base" content="../"')
  })

  it('reaches its assets from the depth it sits at', () => {
    const page = read('de/getting-started/quickstart/index.html')
    expect(page).toContain('src="../../../assets/index.js"')
    expect(page).toContain('src="../../../legacy-hash-redirect.js"')
    expect(page).not.toContain('src="./')
  })

  it('leaves the entry pages out of the index, because they only forward', () => {
    for (const file of ['en/index.html', 'index.html']) {
      const entry = read(file)
      expect(entry).not.toContain('rel="canonical"')
      expect(entry).not.toContain('og:url')
      // One robots tag: the shell's own is replaced, not contradicted by a second one.
      expect(entry.match(/name="robots"/g)).toHaveLength(1)
      expect(entry).toContain('content="noindex, follow"')
    }
    expect(read('en/cli/index.html')).toContain('content="index, follow, max-image-preview:large"')
  })

  it('lists every page of every language in the sitemap, and nothing else', () => {
    const xml = read('sitemap.xml')
    const locations = [...xml.matchAll(/<loc>([^<]*)<\/loc>/g)].map((match) => match[1])
    expect(locations).toHaveLength(allPages.length * LANGUAGES.length)
    expect(locations).toContain(`${ORIGIN}/docs/en/cli/`)
    expect(locations).toContain(`${ORIGIN}/docs/de/getting-started/quickstart/`)
    // The entry pages and the shell would compete with the pages they forward to.
    expect(locations).not.toContain(`${ORIGIN}/docs/en/`)
    expect(locations).not.toContain(`${ORIGIN}/docs/`)
  })

  it('dates every chapter by its own markdown file', () => {
    const entries = [...read('sitemap.xml').matchAll(/<loc>([^<]*)<\/loc>(?:<lastmod>([^<]*)<\/lastmod>)?/g)]
      .map(([, loc, date]) => ({ loc, date }))
    const dates = sourceDates(resolve(fileURLToPath(new URL('../..', import.meta.url))), ['content'])
    // Without usable history — a shallow clone — the sitemap carries no date at all rather
    // than the one day every file would appear to share.
    if (dates.size === 0) {
      expect(entries.filter((entry) => entry.date)).toHaveLength(0)
      return
    }
    for (const entry of entries) expect(entry.date, entry.loc).toMatch(/^\d{4}-\d{2}-\d{2}$/)
    // The page's own file decides, not the corpus: a single shared date would be the bug.
    expect(entries.find((entry) => entry.loc === `${ORIGIN}/docs/en/cli/`).date).toBe(dates.get('content/en/cli.md'))
    expect(new Set(entries.map((entry) => entry.date)).size).toBeGreaterThan(1)
  })
})
