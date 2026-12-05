import { articleBySlug, visibleArticles } from './blog'
import { parseHTML } from 'linkedom'
import { describe, expect, it } from 'vitest'
import {
  applyMeta,
  keepPage,
  llmsTxt,
  originPrefix,
  pageSources,
  pageUrl,
  rewriteRelativeUrls,
  robots,
  routePages,
  setBaseMeta,
  sitemap,
} from './prerender'
import { resolveRoute } from './router'

const pages = routePages()

describe('routePages', () => {
  it('gives every route its own file and the not-found page the name both hosts serve', () => {
    const files = Object.fromEntries(pages.map((page) => [page.path, page.file]))
    expect(files['']).toBe('index.html')
    expect(files['product']).toBe('product/index.html')
    expect(files['blog/scorch-import']).toBe('blog/scorch-import/index.html')
    expect(files['404']).toBe('404.html')
  })

  it('covers published articles and leaves drafts and the not-found page out of the sitemap', () => {
    const listed = pages.filter((page) => page.listed).map((page) => page.path)
    for (const { slug } of visibleArticles()) expect(listed).toContain(`blog/${slug}`)
    expect(listed).not.toContain('404')
  })

  it('writes files the router resolves back to the same page', () => {
    for (const page of pages.filter((entry) => entry.listed)) {
      expect(resolveRoute(page.path), page.path).toEqual(page.route)
    }
  })
})

describe('rewriteRelativeUrls', () => {
  const html = '<script src="./legacy.js"></script><a href="product">P</a><a href="docs/de/">D</a>'

  it('puts the site root in front of every relative URL', () => {
    expect(rewriteRelativeUrls(html, '/')).toBe(
      '<script src="/legacy.js"></script><a href="/product">P</a><a href="/docs/de/">D</a>',
    )
    expect(rewriteRelativeUrls(html, '/NodePilot/')).toContain('href="/NodePilot/product"')
    // The site root is written as `.` in the shell, which must not become `/.`.
    expect(rewriteRelativeUrls('<a href=".">home</a>', '/')).toBe('<a href="/">home</a>')
  })

  it('leaves absolute, anchor and mail URLs alone', () => {
    const fixed = '<a href="https://example.test/x">x</a><a href="#main">m</a><a href="mailto:a@b.test">a</a><img src="/og.png">'
    expect(rewriteRelativeUrls(fixed, '/')).toBe(fixed)
  })
})

describe('applyMeta', () => {
  const shell =
    '<title>Old</title><meta name="description" content="old">' +
    '<link rel="canonical" href="https://old.test/">' +
    '<meta property="og:title" content="old"><meta property="og:description" content="old">' +
    '<meta property="og:url" content="https://old.test/">'

  it('replaces title, description, canonical and Open Graph tags', () => {
    const html = applyMeta(shell, { title: 'Neu', description: 'Text', url: 'https://x.test/product' })
    expect(html).toContain('<title>Neu</title>')
    expect(html).toContain('<meta name="description" content="Text">')
    expect(html).toContain('<link rel="canonical" href="https://x.test/product">')
    expect(html).toContain('<meta property="og:url" content="https://x.test/product">')
  })

  it('escapes quotes and angle brackets instead of breaking the tag', () => {
    const html = applyMeta(shell, { title: 'a "b" <c>', description: '"q"', url: 'https://x.test/' })
    expect(html).toContain('<title>a "b" &lt;c&gt;</title>')
    expect(html).toContain('content="&quot;q&quot;"')
  })

  it('drops the canonical URL of the not-found page, so it is not offered for indexing', () => {
    const html = applyMeta(shell, { title: '404', description: 'weg', url: '' })
    expect(html).not.toContain('rel="canonical"')
    expect(html).not.toContain('og:url')
  })
})

describe('keepPage', () => {
  const shell =
    '<main><div id="home-page" class="page">home</div><div id="product-page" class="page" hidden>p</div>' +
    '<article id="article-page" class="page article-page" hidden>a</article><div class="page"><footer>f</footer></div></main>'
  const sections = (route: Parameters<typeof keepPage>[1]) => {
    const { document } = parseHTML(shell)
    keepPage(document, route)
    return document.querySelector('main')!.innerHTML
  }

  it('keeps only the route, visible, and drops every other page', () => {
    expect(sections({ page: 'product' })).toBe('<div id="product-page" class="page">p</div><div class="page"><footer>f</footer></div>')
  })

  it('finds a section whatever element carries it', () => {
    expect(sections({ page: 'article', slug: 'scorch-import' })).toContain('<article id="article-page" class="page article-page">a</article>')
    expect(sections({ page: 'article', slug: 'scorch-import' })).not.toContain('home')
  })
})

describe('sitemap and robots', () => {
  it('lists every indexable route as an absolute URL', () => {
    const xml = sitemap('https://x.test', pages)
    expect(xml).toContain('<loc>https://x.test/</loc>')
    expect(xml).toContain('<loc>https://x.test/blog/scorch-import/</loc>')
    expect(xml).not.toContain('404')
    expect(xml.match(/<loc>/g)).toHaveLength(pages.filter((page) => page.listed).length)
  })

  it('dates articles by their real change and leaves other pages undated', () => {
    const xml = sitemap('https://x.test', pages)
    const article = articleBySlug['scorch-import']
    expect(xml).toContain(`<loc>https://x.test/blog/scorch-import/</loc><lastmod>${article.modifiedAt ?? article.publishedAt}</lastmod>`)
    expect(xml).toContain('<loc>https://x.test/product/</loc></url>')
  })

  it('dates pages that list articles by the newest article they list', () => {
    const xml = sitemap('https://x.test', pages)
    const changed = (articles: ReturnType<typeof visibleArticles>) =>
      articles.map((article) => article.modifiedAt ?? article.publishedAt ?? '').sort().pop()
    const published = visibleArticles()
    expect(xml).toContain(`<loc>https://x.test/</loc><lastmod>${changed(published)}</lastmod>`)
    expect(xml).toContain(`<loc>https://x.test/blog/</loc><lastmod>${changed(published)}</lastmod>`)
    const useCase = published.filter((article) => article.solution === 'scorch-alternative')
    expect(xml).toContain(`<loc>https://x.test/scorch-alternative/</loc><lastmod>${changed(useCase)}</lastmod>`)
    expect(xml).toContain('<loc>https://x.test/walkthrough/</loc></url>')
  })

  it('dates the remaining pages by their own source files, in both languages', () => {
    const xml = sitemap('https://x.test', pages, (sources) => (sources === pageSources.experience ? '2026-10-20' : '2026-09-30'))
    expect(xml).toContain('<loc>https://x.test/walkthrough/</loc><lastmod>2026-10-20</lastmod>')
    expect(xml).toContain('<loc>https://x.test/en/walkthrough/</loc><lastmod>2026-10-20</lastmod>')
    expect(xml).toContain('<loc>https://x.test/tutorials/</loc><lastmod>2026-09-30</lastmod>')
    expect(xml).toContain('<loc>https://x.test/impressum/</loc><lastmod>2026-09-30</lastmod>')
  })

  it('leaves the product page undated: its markup is shared with every other page', () => {
    expect(pageSources.product).toBeUndefined()
    const xml = sitemap('https://x.test', pages, () => '2026-09-30')
    expect(xml).toContain('<loc>https://x.test/product/</loc></url>')
    expect(xml).toContain('<loc>https://x.test/en/product/</loc></url>')
  })

  it('points robots.txt at both sitemaps of the same origin', () => {
    expect(robots('https://x.test/')).toContain('Sitemap: https://x.test/sitemap.xml')
    // The documentation keeps its own; a robots.txt below the root would never be read.
    expect(robots('https://x.test/')).toContain('Sitemap: https://x.test/docs/sitemap.xml')
  })

  it('writes an English llms.txt with absolute links to the site and the documentation', () => {
    const text = llmsTxt('https://x.test', pages)
    expect(text.startsWith('# NodePilot\n')).toBe(true)
    expect(text).toContain('- [product](https://x.test/en/product/)')
    expect(text).toContain('(https://x.test/docs/en/getting-started/introduction/)')
    expect(text).not.toContain('/datenschutz')
  })

  it('builds the address the server answers on', () => {
    // A directory route answers under its trailing slash; without it Apache redirects first.
    expect(pageUrl('https://x.test/', 'product', true)).toBe('https://x.test/product/')
    expect(pageUrl('https://x.test/', 'product')).toBe('https://x.test/product')
    expect(pageUrl('https://x.test', '')).toBe('https://x.test/')
  })
})

describe('setBaseMeta', () => {
  const shell = '<meta name="np-site-base" content="./">'

  it('names the site root every file shares', () => {
    expect(setBaseMeta(shell, '/')).toBe('<meta name="np-site-base" content="/">')
    expect(setBaseMeta(shell, '/NodePilot/')).toBe('<meta name="np-site-base" content="/NodePilot/">')
  })
})

describe('originPrefix', () => {
  it('is the published origin as an absolute path', () => {
    expect(originPrefix('https://www.nodepilot.run')).toBe('/')
    expect(originPrefix('https://www.nodepilot.run/')).toBe('/')
    expect(originPrefix('https://sev7enup.github.io/NodePilot')).toBe('/NodePilot/')
  })

  it('reaches the assets of a page that was never there', () => {
    const shell = '<link rel="stylesheet" href="assets/site.css"><a href="blog/">b</a>'
    expect(rewriteRelativeUrls(shell, originPrefix('https://www.nodepilot.run'))).toBe(
      '<link rel="stylesheet" href="/assets/site.css"><a href="/blog/">b</a>',
    )
  })
})
