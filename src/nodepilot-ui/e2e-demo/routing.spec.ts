import { expect, test } from '@playwright/test';

test('opens and reloads a workflow detail with working assets and root links', async ({ page }) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.goto('./workflows?lang=en');
  const id = await page.evaluate(async () => (await (await fetch('/api/workflows')).json())[0].id as string);
  await page.goto(`./workflows/${id}`);
  await expect(page.getByRole('button', { name: 'Edit', exact: true })).toBeVisible();
  await page.reload();
  await expect(page.getByRole('button', { name: 'Edit', exact: true })).toBeVisible();
  await expect(page.locator('.np-demo-bar__home')).toHaveAttribute('href', '/en/');
  expect(await page.locator('meta[name="robots"]').getAttribute('content')).toBe('noindex');
  expect(new URL(page.url()).hash).toBe('');
  // The designer has no documentation link; nested layout routes do.
  await page.goto('./metrics/workflows');
  await expect(page.locator('a[href="/docs/en/getting-started/introduction/"]').first()).toBeVisible();
  expect(errors).toEqual([]);
});

test('converts legacy demo links while retaining language and execution query', async ({ page }) => {
  await page.goto('./?lang=de&id=old#/executions?id=new');
  await expect(page).toHaveURL(/\/demo\/executions\?lang=de&id=new$/);
  await expect(page.locator('.np-demo-bar')).toBeVisible();
  await page.reload();
  await expect(page).toHaveURL(/\/demo\/executions\?lang=de&id=new$/);
});

test('carries the displayed demo language to the website and documentation', async ({ page }) => {
  await page.goto('./?lang=en');
  await page.getByRole('button', { name: 'DE', exact: true }).click();
  await expect(page.locator('.np-demo-bar__home')).toHaveAttribute('href', '/?lang=de');
  await expect(page.locator('a[href="/docs/de/getting-started/introduction/"]')).toBeVisible();
  await page.getByRole('button', { name: 'EN', exact: true }).click();
  await expect(page.locator('.np-demo-bar__home')).toHaveAttribute('href', '/en/');
});

test('uses browser history without resetting the world', async ({ page }) => {
  await page.goto('./workflows?lang=en');
  await expect(page.locator('a[href="/demo/executions"]').first()).toBeVisible();
  await page.evaluate(() => { document.body.dataset.routingMarker = 'same-world'; });
  await page.locator('a[href="/demo/executions"]').first().click();
  await expect(page).toHaveURL(/\/demo\/executions$/);
  await page.goBack();
  await expect(page).toHaveURL(/\/demo\/workflows\?lang=en$/);
  await page.goForward();
  await expect(page).toHaveURL(/\/demo\/executions$/);
  await expect(page.locator('body')).toHaveAttribute('data-routing-marker', 'same-world');
});

test('serves HTML for demo paths but leaves missing assets as 404', async ({ request }) => {
  const page = await request.get('./workflows/deep-link');
  expect(page.status()).toBe(200);
  expect(page.headers()['content-type']).toContain('text/html');
  for (const path of ['./assets/missing.js', './assets/missing', './missing.png']) {
    expect((await request.get(path)).status()).toBe(404);
  }
});

test('keeps the notice and mobile navigation usable at narrow widths', async ({ page }) => {
  for (const width of [320, 360, 390]) {
    await page.setViewportSize({ width, height: 740 });
    await page.goto('./?lang=de');
    const bar = page.locator('.np-demo-bar');
    const main = page.locator('.np-shell');
    const menuButton = page.getByRole('button', { name: 'Menü öffnen' });
    await expect(menuButton).toBeVisible();
    await page.keyboard.press('Tab');
    await expect(menuButton).toBeFocused();
    await menuButton.click();
    await expect(page.getByRole('searchbox')).toBeVisible();
    const drawer = page.locator('aside.np-sidebar');
    await expect.poll(() => drawer.locator('.np-skin-btn, .np-lang-btn').evaluateAll(controls =>
      controls.every(control => {
        const bounds = control.getBoundingClientRect();
        return control.contains(document.elementFromPoint(bounds.x + bounds.width / 2, bounds.y + bounds.height / 2));
      }))).toBe(true);
    await page.locator('aside.np-sidebar').getByRole('button', { name: 'Menü schließen' }).click();
    await expect(drawer).toHaveJSProperty('inert', true);
    for (const action of await bar.locator('button, a').all()) {
      const box = await action.boundingBox();
      expect(box!.x).toBeGreaterThanOrEqual(0);
      expect(box!.x + box!.width).toBeLessThanOrEqual(width);
      expect(box!.height).toBeGreaterThanOrEqual(44);
    }
    const barTop = (await bar.boundingBox())!.y;
    await expect.poll(async () => Math.round((await main.boundingBox())!.height)).toBe(Math.round(barTop));
    await bar.getByRole('button', { name: 'Ausblenden' }).click();
    const restore = page.getByRole('button', { name: 'Demo-Hinweis' });
    await expect(restore).toBeFocused();
    await expect.poll(async () => (await main.boundingBox())!.height).toBe(740);
    await restore.click();
    await expect(bar.getByRole('button', { name: 'Ausblenden' })).toBeFocused();
  }
});

test('exposes a single dashboard title and native workflow links in lists', async ({ page }) => {
  await page.goto('./?lang=en');
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Dashboard');
  await expect(page.getByRole('heading', { level: 2, name: /Top Workflows/i })).toBeVisible();
  await expect(page.locator('main h3, main li[role="button"]')).toHaveCount(0);
  const links = page.locator('main li > a[href^="/demo/workflows/"]');
  await expect(links.first()).toBeVisible();
  const destination = await links.first().getAttribute('href');
  await links.first().focus();
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL(new RegExp(destination + '$'));
});
