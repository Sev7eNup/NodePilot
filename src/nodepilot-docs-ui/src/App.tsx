import { useCallback, useEffect, useState } from 'react'
import { useLocation, useNavigate } from 'react-router'
import { useTranslation } from 'react-i18next'
import Sidebar from './components/Sidebar'
import TopBar from './components/TopBar'
import DocPage from './components/DocPage'
import SearchModal from './components/SearchModal'
import { availablePages } from './lib/content'
import { detectLang, parseLocation } from './i18n/languages'
import { docPath } from './lib/docPath'
import type { Lang } from './i18n/languages'

const FALLBACK_HOME = 'getting-started/introduction'

export default function App({ initialChapter }: { initialChapter: { lang: Lang | null; path: string; markdown?: string } }) {
  const [menuOpen, setMenuOpen] = useState(false)
  const [searchOpen, setSearchOpen] = useState(false)
  const location = useLocation()
  const navigate = useNavigate()
  const { t, i18n } = useTranslation()

  const home = availablePages[0]?.path ?? FALLBACK_HOME
  const { lang, current } = parseLocation(location.pathname)
  const page = current || home

  // A URL without a language prefix redirects to the detected language, keeping the page.
  useEffect(() => {
    if (lang) return
    navigate(`${docPath(detectLang(), current || home)}${location.search}${location.hash}`, { replace: true })
  }, [lang, current, home, navigate, location.search, location.hash])

  // Mirror the URL into i18next and <html lang>. Only the switcher persists a preference.
  useEffect(() => {
    if (!lang) return
    if (i18n.language !== lang) void i18n.changeLanguage(lang)
    document.documentElement.lang = lang
  }, [lang, i18n])

  // Close mobile drawer on navigation.
  useEffect(() => setMenuOpen(false), [location.pathname])

  // Global Ctrl/Cmd+K toggles the search modal.
  const openSearch = useCallback(() => setSearchOpen(true), [])
  const closeMenu = useCallback(() => setMenuOpen(false), [])
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') {
        e.preventDefault()
        setSearchOpen((v) => !v)
      }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  // While redirecting, rendering the shell would flash the navigation in the wrong language.
  if (!lang) return null

  return (
    <div className="np-shell flex min-h-screen text-on-surface">
      <a className="np-skip" href="#doc-main">{t('ui.skipArticle')}</a>
      <Sidebar
        lang={lang}
        current={page}
        open={menuOpen}
        onClose={closeMenu}
        onOpenSearch={openSearch}
      />

      <div className="flex min-w-0 flex-1 flex-col">
        <TopBar current={page} menuOpen={menuOpen} onOpenMenu={() => setMenuOpen(true)} />

        <main id="doc-main" tabIndex={-1} className="min-w-0 flex-1">
          <DocPage key={`${lang}/${page}`} lang={lang} path={page}
            initialMarkdown={initialChapter.lang === lang && initialChapter.path === page ? initialChapter.markdown : undefined} />
        </main>

        <footer className="border-t border-outline-variant/60 px-6 py-5 text-center text-xs text-on-surface-variant">
          {t('ui.footer', { year: new Date().getFullYear() })}
        </footer>
      </div>

      {searchOpen && <SearchModal lang={lang} onClose={() => setSearchOpen(false)}
        onChoose={() => { setSearchOpen(false); setMenuOpen(false) }} />}
    </div>
  )
}
