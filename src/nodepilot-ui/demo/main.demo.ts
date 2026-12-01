/**
 * Entry point of the browser demo.
 *
 * The order here is the whole design. Static imports are evaluated before any module body
 * runs, so the app cannot be imported statically: `src/main.tsx` issues a request while it is
 * being evaluated, and that request has to meet an installed backend. Everything is wired up
 * first, then the app is pulled in dynamically.
 *
 * This file is also why the demo cannot reach the product bundle: `index.html` never names
 * it, so it is not an input to the product build. Reachability, not dead-code elimination.
 */
// Normalize bookmarks before preferences, i18n and the theme store read the address.
import './boot/legacyRoute';
import './boot/preferences';
import { isolateAuthBoundaryTransport } from '../src/security/authBoundary';
import { setExecutionHubFactory } from '../src/lib/hubConnection';
import { setDocsHref } from '../src/lib/docsLink';
import { configureWorld } from './state/world';
import { buildWorld } from './seed/build';
import { installDemoBackend } from './net/install';
import { installAnchorGuard } from './net/anchors';
import { demoRoutes } from './handlers';
import { createFakeHubConnection } from './hub/fakeHub';
import { mountDemoBanner } from './ui/banner';
import { demoLanguage } from './ui/strings';
import { mountTour } from './ui/tour';

function bootstrap(): void {
  // Demo tabs own independent users and data. Auth changes in one world must not clear
  // another world's caches or drafts through the product's shared-session transport.
  isolateAuthBoundaryTransport();

  configureWorld(() => buildWorld());
  installDemoBackend(demoRoutes);
  // A plain anchor never goes through the patched fetch; without this, the audit-log export
  // links navigate the tab out of the demo and onto the host's 404.
  installAnchorGuard();
  setExecutionHubFactory(createFakeHubConnection);

  setDocsHref(() => `/docs/${demoLanguage()}/getting-started/introduction/`);
}

void (async () => {
  bootstrap();
  await import('../src/main.tsx');
  const { router } = await import('../src/App');
  const tour = mountTour(router);
  mountDemoBanner(() => { globalThis.location.reload(); }, () => tour.start());
})();
