import { defineConfig, devices } from '@playwright/test';

const demoUrl = `http://127.0.0.1:${process.env.DEMO_PORT ?? 4180}/demo/`;

/**
 * Playwright config for the browser demo.
 *
 * Separate from the main config because the demo is a different artifact served differently:
 * its own build output under /demo/, with the same page fallback as the public webspace.
 *
 * To run locally:
 *   npx playwright test --config=playwright.demo.config.ts
 */
export default defineConfig({
  testDir: './e2e-demo',
  fullyParallel: false,
  forbidOnly: !!process.env.CI,
  retries: process.env.CI ? 1 : 0,
  workers: 1,
  reporter: process.env.CI ? [['html', { open: 'never' }], ['github']] : 'list',
  use: {
    baseURL: demoUrl,
    trace: 'on-first-retry',
    viewport: { width: 1440, height: 900 },
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
  webServer: {
    command: 'npm run build:demo && node e2e/demo-server.mjs',
    url: demoUrl,
    // Never reuse: reusing a server someone left running serves a stale `dist-demo`, and the
    // suite then reports green for a bundle that is not the one under test. The build takes
    // seconds; a false pass costs far more.
    reuseExistingServer: false,
    timeout: 180_000,
  },
});
