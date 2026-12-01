// Resolves the theme before first paint, otherwise dark-mode readers see a white flash.
// Loaded as a classic, non-deferred script from index.html so it still runs while the parser
// is in <head>. It lives here rather than inline because the API serves this bundle at /docs
// under a `script-src 'self'` CSP with no nonce, which blocks inline script.
;(function () {
  var theme
  try { theme = localStorage.getItem('np-docs-theme') } catch { /* Storage is optional. */ }
  var dark = theme === 'dark' || (theme !== 'light' && matchMedia('(prefers-color-scheme: dark)').matches)
  document.documentElement.classList.toggle('dark', dark)
})()
