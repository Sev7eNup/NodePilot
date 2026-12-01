// Resolves the theme before first paint, otherwise light-mode visitors see a dark flash.
// Classic, non-deferred script in <head>; it is a file because the site is served under a
// `script-src 'self'` CSP that blocks inline script. The documentation reads the same key.
{
  let dark = matchMedia('(prefers-color-scheme: dark)').matches;
  try {
    const saved = localStorage.getItem('np-docs-theme');
    if (saved === 'dark' || saved === 'light') dark = saved === 'dark';
  } catch { /* Use the system setting when storage is disabled. */ }
  document.documentElement.classList.toggle('dark', dark);
}
