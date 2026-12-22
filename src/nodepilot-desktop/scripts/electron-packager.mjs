import { registerHooks } from 'node:module';

// @electron/packager loads its macOS code on every platform. That code imports the default export of
// plist, which plist 5 no longer has, so it gets a module that adds it.
const plistWithDefault = new URL('./plist-default-export.mjs', import.meta.url).href;
registerHooks({
  resolve: (specifier, context, nextResolve) =>
    specifier === 'plist' && context.parentURL !== plistWithDefault
      ? { url: plistWithDefault, shortCircuit: true }
      : nextResolve(specifier, context),
});

export const { packager } = await import('@electron/packager');
