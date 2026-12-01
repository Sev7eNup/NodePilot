import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { BrowserRouter } from 'react-router'
import App from './App'
import { docsBase } from './lib/docsBase'
import { getContent } from './lib/content'
import { parseLocation } from './i18n/languages'
import './i18n'
import './index.css'

// Keep the prerendered article readable while its interactive chapter loads.
const base = docsBase()
const { lang, current } = parseLocation(location.pathname.slice(base.length))
const initialMarkdown = lang && current ? await getContent(lang, current).catch(() => undefined) : undefined
createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <BrowserRouter basename={base}>
      <App initialChapter={{ lang, path: current, markdown: initialMarkdown }} />
    </BrowserRouter>
  </StrictMode>,
)
