import { expect, test } from '@playwright/test'

/**
 * The documentation's addresses are real files now, one per page and language. What can go
 * wrong is invisible on the page itself: a server that hands out the root shell for a deep
 * address renders a blank page and reports nothing, so every check below looks at the page's
 * own title and at whether a single request failed.
 */
const DOCS = process.env.NP_DOCS_TEST_ORIGIN ?? 'http://127.0.0.1:5187'

test('serves a deep address as its own page, with every asset reachable from that depth', async ({ page }) => {
  const failed: string[] = []
  page.on('response', (response) => {
    if (response.status() >= 400) failed.push(`${response.status()} ${response.url()}`)
  })

  await page.goto(`${DOCS}/de/cli/`)

  // The shell's title would mean the server fell back to the documentation root.
  await expect(page).toHaveTitle('CLI (np) — NodePilot Dokumentation')
  await expect(page.locator('h1')).toHaveText('CLI (np)')
  await expect(page.locator('html')).toHaveAttribute('lang', 'de')
  expect(failed, 'a deep page must reach its assets').toEqual([])
})

test('gives every page its own description and its translation', async ({ page }) => {
  await page.goto(`${DOCS}/en/getting-started/quickstart/`)

  const description = page.locator('meta[name="description"]')
  await expect(description).toHaveAttribute('content', /.{40,}/)
  await expect(page.locator('link[rel="canonical"]')).toHaveAttribute('href', /\/en\/getting-started\/quickstart\/$/)
  await expect(page.locator('link[hreflang="de"]')).toHaveAttribute('href', /\/de\/getting-started\/quickstart\/$/)
})

test('keeps the address and the title in step while navigating in the page', async ({ page }) => {
  await page.goto(`${DOCS}/de/cli/`)

  // A sibling in the same group, which is the one the sidebar has open on this page.
  await page.locator('.np-nav', { hasText: 'MCP-Server' }).first().click()
  await expect(page).toHaveURL(`${DOCS}/de/mcp-server/`)
  await expect(page).toHaveTitle(/MCP-Server/)
  await expect(page.locator('.np-nav.active')).toHaveText(/MCP-Server/)

  // The language switch keeps the page and takes the reader to its translation.
  await page.locator('.np-sb-lang button', { hasText: 'EN' }).click()
  await expect(page).toHaveURL(`${DOCS}/en/mcp-server/`)
  await expect(page.locator('html')).toHaveAttribute('lang', 'en')

  await page.goBack()
  await expect(page).toHaveURL(`${DOCS}/de/mcp-server/`)
})

test('forwards the addresses from before the documentation had real ones', async ({ page }) => {
  await page.goto(`${DOCS}/#/de/cli`)
  await expect(page).toHaveURL(`${DOCS}/de/cli/`)

  // Those links did not all name a language; the default one is where they came from.
  await page.goto(`${DOCS}/#/security/hardening`)
  await expect(page).toHaveURL(`${DOCS}/en/security/hardening/`)
})

test('focuses and translates a section addressed through the table of contents', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 })
  await page.emulateMedia({ reducedMotion: 'reduce' })
  await page.goto(`${DOCS}/en/getting-started/introduction/?source=docs`)
  await page.locator('.np-skip').focus()
  await page.keyboard.press('Enter')
  await expect(page.locator('#doc-main')).toBeFocused()
  await page.getByRole('navigation', { name: 'On this page' }).getByRole('link', { name: 'Main components' }).click()
  await expect(page).toHaveURL(/#main-components$/)
  await expect(page.locator('#main-components')).toBeFocused()
  await page.getByRole('button', { name: 'Deutsch', exact: true }).click()
  await expect(page).toHaveURL(/de\/getting-started\/introduction\/\?source=docs#hauptkomponenten$/)
  await expect(page.locator('#hauptkomponenten')).toBeFocused()
  await page.reload()
  await expect(page.locator('#hauptkomponenten')).toBeFocused()
  await page.goBack()
  await expect(page.locator('#main-components')).toBeFocused()
})

test('keeps focus inside nested mobile dialogs and returns it to each opener', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 800 })
  await page.goto(`${DOCS}/en/getting-started/introduction/`)
  const opener = page.getByRole('button', { name: 'Open navigation' })
  await opener.focus()
  await page.keyboard.press('Enter')
  const drawer = page.getByRole('dialog', { name: 'Documentation chapters' })
  await expect(drawer.getByRole('button', { name: 'Close navigation' })).toBeFocused()
  await expect(page.locator('header button')).toHaveAttribute('aria-expanded', 'true')
  // Native modal inertness is reflected in the browser accessibility tree.
  const cdp = await page.context().newCDPSession(page)
  const { nodes } = await cdp.send('Accessibility.getFullAXTree')
  expect(nodes.some(node => !node.ignored && node.role?.value === 'main')).toBe(false)
  await cdp.detach()
  await page.keyboard.press('Shift+Tab')
  await expect(drawer.getByRole('link', { name: 'GitHub repository' })).toBeFocused()
  const search = drawer.getByRole('button', { name: /Search the documentation/ })
  await search.click()
  const input = page.getByRole('combobox', { name: 'Search' })
  await expect(input).toBeFocused()
  await input.fill('improbable-no-match')
  await expect(page.getByRole('status')).toContainText('No results')
  await page.keyboard.press('Tab')
  await expect(page.getByRole('button', { name: 'Close', exact: true })).toBeFocused()
  await page.keyboard.press('Tab')
  await expect(input).toBeFocused()
  await page.keyboard.press('Escape')
  await expect(search).toBeFocused()
  await page.keyboard.press('Escape')
  await expect(opener).toBeFocused()
  await expect(opener).toHaveAttribute('aria-expanded', 'false')
})

test('loads only the initial article before search and keeps the selected result visible', async ({ page }) => {
  const chunks = new Set<string>()
  page.on('request', request => {
    const url = new URL(request.url())
    if (/\/assets\/.*\.js$/.test(url.pathname)) chunks.add(url.pathname)
  })
  await page.goto(`${DOCS}/en/getting-started/introduction/`)
  const search = page.locator('.np-sb-search-input')
  await expect(search).toBeVisible()
  expect([...chunks].filter(chunk => /\/introduction-/.test(chunk))).toHaveLength(1)
  expect([...chunks].some(chunk => /\/(activities-reference|cli|production)-/.test(chunk))).toBe(false)
  await search.click()
  const input = page.getByRole('combobox')
  await input.fill('Windows')
  const options = page.getByRole('option')
  await expect(options.nth(17)).toBeAttached()
  expect([...chunks].filter(chunk => /\/activities-reference-/.test(chunk))).toHaveLength(1)
  for (let i = 0; i < 17; i++) await input.press('ArrowDown')
  await expect(input).toHaveAttribute('aria-activedescendant', 'doc-hit-17')
  const selected = page.getByRole('option', { selected: true })
  await expect(selected).toBeInViewport({ ratio: 1 })
  const title = await selected.locator('.font-medium').innerText()
  await input.press('Enter')
  await expect(page.locator('.np-nav.active')).toHaveText(title)
})

test('follows changes to the system theme until the reader chooses one', async ({ page }) => {
  await page.emulateMedia({ colorScheme: 'light' })
  await page.goto(`${DOCS}/en/cli/`)
  await expect(page.getByRole('button', { name: 'Dark mode' })).toBeVisible()
  expect(await page.evaluate(() => localStorage.getItem('np-docs-theme'))).toBeNull()
  await page.emulateMedia({ colorScheme: 'dark' })
  const toggle = page.getByRole('button', { name: 'Light mode' })
  await expect(toggle).toBeVisible()
  await toggle.click()
  expect(await page.evaluate(() => localStorage.getItem('np-docs-theme'))).toBe('light')
  await page.reload()
  await expect(page.getByRole('button', { name: 'Dark mode' })).toBeVisible()
})

test('opens the selected passage in prose, code and tables, including on the current mobile page', async ({ page }) => {
  await page.setViewportSize({ width: 412, height: 839 })
  const origin = `${DOCS}/de/getting-started/introduction/#hauptkomponenten`
  await page.goto(origin)
  await expect(page.locator('#hauptkomponenten')).toBeFocused()

  const input = page.getByRole('combobox')
  const marked = page.locator('article mark.np-search-passage').first()
  await page.keyboard.press('Control+k')
  await input.fill('Kerberos')
  await page.getByRole('option', { name: /^Remote-Execution/ }).click()
  await expect(page).toHaveURL(/\/remote-execution\/#transport-http-oder-https$/)
  await expect(marked).toHaveText('Kerberos')
  await expect(marked).toBeFocused()
  await expect(marked).toBeInViewport({ ratio: 1 })
  await page.goBack()
  await expect(page).toHaveURL(origin)
  await expect(page.locator('#hauptkomponenten')).toBeFocused()
  await page.goForward()
  await expect(marked).toBeFocused()

  await page.getByRole('button', { name: 'Navigation öffnen' }).click()
  await page.locator('.np-sb-search-input').click()
  await input.fill('quickconfig -transport:https')
  await expect(page.getByRole('option')).toHaveCount(1)
  await input.press('Enter')
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await expect(page.locator('pre mark').first()).toBeFocused()
  await expect(page.locator('pre mark').last()).toBeInViewport({ ratio: 1 })

  await page.keyboard.press('Control+k')
  await input.fill('Remote:Provider')
  await page.getByRole('option', { name: /^appsettings-Übersicht/ }).click()
  await expect(page).toHaveURL(/\/configuration\/appsettings\/#provider$/)
  await expect(page.locator('td mark')).toHaveText('Remote:Provider')
  await expect(marked).toBeInViewport({ ratio: 1 })

  await page.keyboard.press('Control+k')
  await page.getByRole('option', { name: /^Einführung/ }).click()
  await expect(page).toHaveURL(`${DOCS}/de/getting-started/introduction/`)
  await expect(marked).toHaveCount(0)
  await expect(page.locator('article h1')).toBeInViewport({ ratio: 1 })
})

test('links every chapter from every page, with the closed sections out of sight', async ({ page }) => {
  await page.goto(`${DOCS}/en/getting-started/quickstart/`)
  // Wait for hydration: until React takes over, the prerendered markup is on screen.
  await expect(page.locator('a.np-nav.active')).toHaveText('Quick start')

  // One chapter from each group the sidebar keeps closed here. Rendering only the open
  // section would leave these reachable from the sitemap alone, which is how a crawler
  // ends up knowing an address without ever fetching it.
  const closed = ['concepts/workflows', 'designer/overview', 'configuration/database', 'deployment/production', 'enterprise/folder-rbac', 'security/hardening', 'cli']
  for (const path of closed) {
    await expect(page.locator(`a.np-nav[href="/en/${path}/"]`), path).toHaveCount(1)
    await expect(page.locator(`a.np-nav[href="/en/${path}/"]`), path).toBeHidden()
  }

  // The reader still sees one section at a time.
  await expect(page.locator('a.np-nav[href="/en/getting-started/installation/"]')).toBeVisible()
  await page.getByRole('button', { name: 'Security', exact: true }).click()
  await expect(page.locator('a.np-nav[href="/en/security/hardening/"]')).toBeVisible()
})
