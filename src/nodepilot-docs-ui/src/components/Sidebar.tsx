import { useLayoutEffect, useRef, useState, useSyncExternalStore } from 'react'
import { Link } from 'react-router'
import { useTranslation } from 'react-i18next'
import { Asleep, ChevronRight, Close, Download, Home, Light, LogoGithub, PlayFilledAlt, Search } from '@carbon/icons-react'
import { navGroups, navGroupKey, navTitleKey, type NavPage } from '../data/nav'
import { useTheme } from '../lib/useTheme'
import { siteRoot } from '../lib/siteContext'
import { docPath } from '../lib/docPath'
import { cycleDialogFocus } from '../lib/dialogFocus'
import LanguageSwitcher from './LanguageSwitcher'
import type { Lang } from '../i18n/languages'
import logoLight from '../assets/logo-light.png'
import logoDark from '../assets/logo-dark.png'

interface SidebarProps {
  /** Active language; every nav link is built under it. */
  lang: Lang
  /** Active content path, e.g. "getting-started/introduction". */
  current: string
  /** Drawer state; only used below `lg`, where the same <aside> is the off-canvas drawer. */
  open: boolean
  onClose: () => void
  onOpenSearch: () => void
}

const mobileWidth = '(width < 64rem)'
function subscribeWidth(notify: () => void) {
  const media = window.matchMedia(mobileWidth)
  media.addEventListener('change', notify)
  return () => media.removeEventListener('change', notify)
}

export default function Sidebar({ lang, current, open, onClose, onOpenSearch }: SidebarProps) {
  const { theme, toggle } = useTheme()
  // Read once per mount: the marker is baked into the served HTML and never changes.
  const root = siteRoot()
  const { t } = useTranslation()
  const logo = theme === 'dark' ? logoDark : logoLight
  const mobile = useSyncExternalStore(subscribeWidth, () => window.matchMedia(mobileWidth).matches)
  const modal = useRef<HTMLDialogElement>(null)

  useLayoutEffect(() => {
    if (!open) return
    if (!mobile) { onClose(); return }
    const dialog = modal.current
    dialog?.showModal()
    return () => dialog?.close()
  }, [open, mobile, onClose])

  const rail = (
    <aside
      id="doc-chapters"
      className="np-sidebar np-sidebar-expanded flex h-full flex-col lg:sticky lg:top-0 lg:h-screen lg:shrink-0"
    >
      {/* Brand */}
      <div className="flex items-start gap-2 px-[18px] pt-[22px] pb-0">
        <div className="flex min-w-0 flex-1 items-center gap-3">
          <div className="np-brand-mark grid h-[42px] w-[42px] shrink-0 place-items-center rounded-[13px]">
            <img src={logo} alt="" aria-hidden="true" className="h-6 w-6 select-none" draggable={false} />
          </div>
          <div className="min-w-0">
            <div className="flex items-center gap-2">
              <span className="truncate bg-gradient-to-r from-primary to-primary-container bg-clip-text text-[16px] font-bold leading-none text-transparent">
                NodePilot
              </span>
              <span className="np-brand-edition shrink-0">{t('ui.brandEdition')}</span>
            </div>
            <p className="mt-1 truncate text-xs font-semibold uppercase leading-tight tracking-[0.04em] text-on-surface-variant">
              {t('ui.tagline')}
            </p>
          </div>
        </div>
        <button
          type="button"
          onClick={onClose}
          className="-mr-1 shrink-0 rounded p-1 text-on-surface-variant transition-colors hover:bg-surface-highest hover:text-on-surface lg:hidden"
          aria-label={t('ui.closeNav')}
        >
          <Close size={18} />
        </button>
      </div>

      {/* Search is a button, not an input: it opens the search modal, and a focus-triggered
          input would compete with Ctrl-K for focus. */}
      <div className="px-[18px] pb-4 pt-5">
        <div className="relative">
          <Search
            size={14}
            className="pointer-events-none absolute left-3 top-1/2 -translate-y-1/2 text-on-surface-variant/60"
          />
          <button type="button" onClick={onOpenSearch} className="np-sb-search-input">
            {t('ui.searchPlaceholder')}
          </button>
          <span className="np-sb-search-kbd pointer-events-none absolute right-2 top-1/2 -translate-y-1/2 select-none">
            {t('ui.searchShortcut')}
          </span>
        </div>
      </div>

      {/* Nav scrolls on its own so the footer controls stay pinned. */}
      <nav aria-label={t('ui.chapters')} className="min-h-0 flex-1 overflow-y-auto overflow-x-hidden px-3 pb-[22px] pt-1">
        {navGroups.map((group, gi) => (
          <SidebarGroup
            key={group.id}
            id={group.id}
            items={group.items}
            lang={lang}
            current={current}
            first={gi === 0}
            onNavigate={onClose}
          />
        ))}
      </nav>

      {/* Download call-to-action. `/releases/latest` is the GitHub URL that always resolves
          to the newest release. It does not fit in the footer row below: `.np-skin-btn` is a
          fixed 40x38 icon cell with no room for a word. */}
      <div className="px-[18px] pb-4">
        <a
          href="https://github.com/Sev7eNup/NodePilot/releases/latest"
          target="_blank"
          rel="noreferrer"
          className="np-sb-download"
        >
          <Download size={16} aria-hidden />
          <span>{t('ui.download')}</span>
        </a>
      </div>

      {/* Footer: theme toggle, language and repo link. Extra bottom padding clears the
          phone's system navigation bar and is 0 on desktop. */}
      <div className="flex items-center gap-2 border-t border-outline-variant/60 px-3 pb-[calc(0.75rem_+_env(safe-area-inset-bottom))] pt-3">
        <button
          type="button"
          onClick={toggle}
          className="np-skin-btn"
          aria-label={theme === 'dark' ? t('ui.lightMode') : t('ui.darkMode')}
          title={theme === 'dark' ? t('ui.lightMode') : t('ui.darkMode')}
        >
          {theme === 'dark' ? <Light size={16} /> : <Asleep size={16} />}
        </button>
        <LanguageSwitcher lang={lang} current={current} />
        {/* Only on GitHub Pages, where the website and the demo sit beside the docs. The copy
            shipped inside the product has no such neighbours, so it renders neither link. */}
        {root && (
          <>
            <a href={`${root}${lang === 'en' ? 'en/' : '?lang=de'}`} className="np-skin-btn" aria-label={t('ui.website')} title={t('ui.website')}>
              <Home size={16} />
            </a>
            <a href={`${root}demo/?lang=${lang}`} className="np-skin-btn" aria-label={t('ui.liveDemo')} title={t('ui.liveDemo')}>
              <PlayFilledAlt size={16} />
            </a>
          </>
        )}
        <a
          href="https://github.com/Sev7eNup/NodePilot"
          target="_blank"
          rel="noreferrer"
          className="np-skin-btn"
          aria-label={t('ui.github')}
          title="GitHub"
        >
          <LogoGithub size={16} />
        </a>
      </div>
    </aside>
  )

  if (!mobile) return rail
  return <dialog ref={modal} className="np-drawer" aria-label={t('ui.chapters')}
    onKeyDown={cycleDialogFocus}
    onCancel={event => { event.preventDefault(); onClose() }}
    onClick={event => { if (event.target === event.currentTarget) onClose() }}>
    {rail}
  </dialog>
}

function SidebarGroup({
  id,
  items,
  lang,
  current,
  first,
  onNavigate,
}: {
  id: string
  items: NavPage[]
  lang: Lang
  current: string
  first: boolean
  onNavigate: () => void
}) {
  const { t } = useTranslation()
  // Default: the group holding the current page is open, so arriving via search or
  // prev/next always reveals the active item. A manual toggle wins from then on.
  const [override, setOverride] = useState<boolean | null>(null)
  const open = override ?? items.some((i) => i.path === current)
  const panel = `np-nav-${id}`

  return (
    <div className={first ? 'mt-1.5' : 'mt-[18px]'}>
      <button
        type="button"
        onClick={() => setOverride(!open)}
        className="np-sb-section-title mb-[5px]"
        aria-expanded={open}
        aria-controls={panel}
      >
        <span>{t(navGroupKey(id))}</span>
        <ChevronRight
          size={12}
          className={`shrink-0 transition-transform ${open ? 'rotate-90' : ''}`}
        />
      </button>
      {/* A collapsed group is hidden, not dropped: its links stay in the document, so every
          chapter is reachable from every other one. Search engines read the rendered page,
          and a sidebar that renders one section at a time leaves the rest linked only from
          the sitemap. */}
      <div id={panel} className={open ? 'grid gap-[3px]' : 'hidden'}>
        {items.map(({ path, icon: Icon }) => (
          // The active item is decided here rather than by route matching: the address
          // carries a trailing slash that three different servers normalise their own way.
          <Link
            key={path}
            to={docPath(lang, path)}
            onClick={onNavigate}
            className={path === current ? 'np-nav active' : 'np-nav'}
            aria-current={path === current ? 'page' : undefined}
          >
            <span className="np-nav-icon">
              <Icon size={18} aria-hidden />
            </span>
            <span>{t(navTitleKey(path))}</span>
          </Link>
        ))}
      </div>
    </div>
  )
}
