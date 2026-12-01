import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useNavigate } from 'react-router'
import { useTranslation } from 'react-i18next'
import { allPages, navTitleKey } from '../data/nav'
import { searchCorpus } from '../lib/content'
import { searchSnippet } from '../lib/search-snippet'
import { summarize } from '../lib/markdown-summary'
import type { SearchPassage } from '../lib/search-passage'
import type { Lang } from '../i18n/languages'
import { cycleDialogFocus } from '../lib/dialogFocus'
import { docPath } from '../lib/docPath'
import { ArrowRight, Close, Search } from '@carbon/icons-react'

interface SearchModalProps {
  /** Active language: selects the corpus that is searched and the routes that are built. */
  lang: Lang
  onClose: () => void
  onChoose: () => void
}

interface Hit {
  path: string
  title: string
  snippet: string
  passage?: SearchPassage
}

export default function SearchModal({ lang, onClose, onChoose }: SearchModalProps) {
  const [query, setQuery] = useState('')
  const [cursor, setCursor] = useState(0)
  const modal = useRef<HTMLDialogElement>(null)
  const [corpus, setCorpus] = useState<Record<string, string>>()
  const [failed, setFailed] = useState(false)
  const navigate = useNavigate()
  const { t } = useTranslation()

  useLayoutEffect(() => {
    const dialog = modal.current
    dialog?.showModal()
    return () => dialog?.close()
  }, [])

  useEffect(() => {
    let active = true
    searchCorpus(lang).then(data => { if (active) setCorpus(data) })
      .catch(() => { if (active) setFailed(true) })
    return () => { active = false }
  }, [lang])

  const results: Hit[] = useMemo(() => {
    // Search the reader's language, falling back per page so an untranslated page stays
    // findable.
    if (!corpus) return []
    const q = query.trim().toLowerCase()
    if (!q) {
      return allPages.slice(0, 8).map((p) => ({
        path: p.path,
        title: t(navTitleKey(p.path)),
        snippet: summarize(corpus[p.path] ?? ''),
      }))
    }
    const hits: Hit[] = []
    for (const page of allPages) {
      const md = corpus[page.path]
      if (!md) continue
      const title = t(navTitleKey(page.path))
      const lower = md.toLowerCase()
      const idx = lower.indexOf(q)
      const titleHit = title.toLowerCase().includes(q)
      if (idx >= 0 || titleHit) {
        hits.push({
          path: page.path,
          title,
          snippet: searchSnippet(md, idx, q),
          passage: idx > md.indexOf('\n') ? { offset: idx, query: q } : undefined,
        })
      }
      if (hits.length >= 30) break
    }
    return hits
  }, [query, corpus, t])

  const activeId = results[cursor] ? `doc-hit-${cursor}` : undefined
  useLayoutEffect(() => {
    if (activeId) document.getElementById(activeId)?.scrollIntoView({ block: 'nearest', behavior: 'instant' })
  }, [activeId, query])

  const go = (hit: Hit) => {
    onChoose()
    navigate(docPath(lang, hit.path), { state: hit.passage ? { passage: hit.passage } : null })
  }

  return (
    <dialog
      ref={modal}
      className="np-search-dialog"
      onKeyDown={cycleDialogFocus}
      onCancel={event => { event.preventDefault(); onClose() }}
      onClick={event => { if (event.target === event.currentTarget) onClose() }}
      aria-label={t('ui.search')}
    >
      {/* `np-card` carries the lit-plate treatment and its own dark-mode shadow; adding a
          `shadow-2xl` utility here would be a second rule conflicting with it. */}
      <div
        className="np-card flex h-fit max-h-[60vh] w-full max-w-xl flex-col overflow-hidden"
      >
        <div className="flex items-center gap-3 border-b border-outline-variant px-4">
          <Search size={20} className="shrink-0 text-on-surface-variant" />
          <input
            autoFocus
            role="combobox"
            aria-label={t('ui.search')}
            aria-autocomplete="list"
            aria-controls="doc-search-results"
            aria-expanded="true"
            aria-activedescendant={activeId}
            value={query}
            onChange={(e) => { setCursor(0); setQuery(e.target.value) }}
            onKeyDown={(e) => {
              if (e.key === 'ArrowDown') {
                e.preventDefault()
                setCursor((c) => Math.max(0, Math.min(c + 1, results.length - 1)))
              } else if (e.key === 'ArrowUp') {
                e.preventDefault()
                setCursor((c) => Math.max(c - 1, 0))
              } else if (e.key === 'Enter' && results[cursor]) {
                e.preventDefault()
                go(results[cursor])
              }
            }}
            placeholder={t('ui.searchPlaceholder')}
            className="h-12 min-w-0 flex-1 bg-transparent text-base outline-none placeholder:text-on-surface-variant"
          />
          <button
            type="button"
            onClick={onClose}
            className="grid h-7 w-7 shrink-0 place-items-center rounded-md text-on-surface-variant hover:bg-surface-container hover:text-on-surface"
            aria-label={t('ui.close')}
          >
            <Close size={16} />
          </button>
        </div>

        {results.length === 0 && <p role="status" className="px-4 py-6 text-center text-sm text-on-surface-variant">
          {failed ? t('ui.searchFailed') : !corpus ? t('ui.loading') : t('ui.noResults', { query })}
        </p>}
        <ul id="doc-search-results" role="listbox" aria-label={t('ui.results')} className="overflow-y-auto py-2">
          {results.map((hit, i) => (
            <li key={hit.path} role="option" aria-selected={i === cursor} id={`doc-hit-${i}`}
                onPointerMove={() => setCursor(i)}
                onClick={() => go(hit)}
                className={`flex w-full cursor-pointer items-start gap-3 px-4 py-2.5 text-left ${
                  i === cursor ? 'bg-[var(--np-accent-soft)]' : 'hover:bg-surface-container'
                }`}
              >
                <div className="min-w-0 flex-1">
                  <div
                    className={`truncate text-sm font-medium ${
                      i === cursor ? 'text-[var(--np-accent-text)]' : 'text-on-surface'
                    }`}
                  >
                    {hit.title}
                  </div>
                  <div className="line-clamp-3 break-words text-xs text-on-surface-variant">
                    {hit.snippet}
                  </div>
                </div>
                <ArrowRight size={14} className="mt-1 shrink-0 text-on-surface-variant" />
            </li>
          ))}
        </ul>
      </div>
    </dialog>
  )
}
