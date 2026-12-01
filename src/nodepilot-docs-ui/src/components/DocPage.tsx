import { useEffect, useRef, useState } from 'react'
import { Link, useLocation, useNavigate } from 'react-router'
import { Trans, useTranslation } from 'react-i18next'
import { ArrowLeft, ArrowRight } from '@carbon/icons-react'
import DocMarkdown from './DocMarkdown'
import { getContent, hasTranslation } from '../lib/content'
import { navTitleKey, neighbors, pageByPath } from '../data/nav'
import { DEFAULT_LANG, type Lang } from '../i18n/languages'
import { docPath } from '../lib/docPath'
import Toc from './Toc'
import { updateDocsHead } from '../lib/docs-head'
import { fragmentId, headingSelector } from '../lib/sections'

export default function DocPage({ lang, path, initialMarkdown }: { lang: Lang; path: string; initialMarkdown?: string }) {
  const { t } = useTranslation()
  const [markdown, setMarkdown] = useState(initialMarkdown)
  const [loadFailed, setLoadFailed] = useState(false)
  const exists = hasTranslation(lang, path) || hasTranslation(DEFAULT_LANG, path)
  const articleRef = useRef<HTMLElement>(null)
  const location = useLocation()
  const passage = location.state?.passage
  const navigate = useNavigate()

  useEffect(() => {
    if (!exists || markdown !== undefined) return
    let active = true
    getContent(lang, path).then(source => {
      if (active) setMarkdown(source)
    }).catch(() => { if (active) setLoadFailed(true) })
    return () => { active = false }
  }, [exists, lang, path, markdown])

  useEffect(() => {
    if (exists && markdown === undefined) return
    const title = pageByPath(path) ? `${t(navTitleKey(path))}${t('meta.titleSuffix')}` : t('meta.title')
    updateDocsHead(lang, path, title, markdown)
  }, [exists, markdown, lang, path, t])

  // Reset scroll on navigation. The document is the scroller; an inner scroller would break
  // `scroll-padding-top` for TOC jumps and deep links.
  useEffect(() => {
    if (markdown === undefined) return
    const mark = articleRef.current?.querySelector<HTMLElement>('mark.np-search-passage')
    if (mark && passage) {
      const headings = Array.from(articleRef.current!.querySelectorAll(headingSelector))
      const heading = headings.filter(h => h.contains(mark) || h.compareDocumentPosition(mark) & Node.DOCUMENT_POSITION_FOLLOWING).at(-1)
      if (heading && fragmentId(location.hash) !== heading.id) {
        navigate({ pathname: location.pathname, search: location.search, hash: heading.id }, { replace: true, state: location.state })
        return
      }
      mark.scrollIntoView({ block: 'center', inline: 'nearest', behavior: 'instant' })
      mark.focus({ preventScroll: true })
      return
    }
    const section = location.state?.section
    if (Number.isInteger(section)) {
      const target = articleRef.current?.querySelectorAll(headingSelector)[section]
      navigate({ pathname: location.pathname, search: location.search, hash: target?.id ?? '' }, { replace: true, state: null })
    } else if (location.hash) {
      const target = document.getElementById(fragmentId(location.hash))
      target?.scrollIntoView({ block: 'start' })
      target?.focus({ preventScroll: true })
    } else window.scrollTo({ top: 0, behavior: 'instant' })
  }, [markdown, location, navigate, passage])

  if (exists && markdown === undefined) {
    return <p role="status" className="p-6">{loadFailed
      ? <a href={window.location.href}>{t('ui.retryArticle')}</a>
      : t('ui.loading')}</p>
  }

  if (!markdown) {
    return (
      <div className="mx-auto max-w-3xl px-6 py-16 text-center">
        <h1 className="text-2xl font-bold">{t('ui.notFoundTitle')}</h1>
        <p className="mt-2 text-on-surface-variant">
          <Trans
            i18nKey="ui.notFoundBody"
            values={{ path }}
            components={[<code key="path" className="rounded bg-surface-container px-1" />]}
          />
        </p>
        <Link
          to={docPath(lang)}
          className="mt-6 inline-block font-medium text-[var(--np-accent-text)] hover:underline"
        >
          {t('ui.backHome')}
        </Link>
      </div>
    )
  }

  const { prev, next } = neighbors(path)
  // The content came from the fallback language; show a notice rather than serving English
  // text under a translated navigation.
  const fellBack = !hasTranslation(lang, path)

  return (
    <div className="flex w-full">
      {/* Main content column */}
      <div className="mx-auto flex min-w-0 max-w-5xl flex-1 px-6 py-8 lg:px-10">
        <article ref={articleRef} className="np-prose min-w-0 flex-1">
          {fellBack && (
            <div
              lang={DEFAULT_LANG}
              className="mb-6 rounded-lg border border-outline-variant bg-surface-container px-4 py-3 text-sm text-on-surface-variant"
            >
              {t('ui.translationMissing')}
            </div>
          )}

          <DocMarkdown markdown={markdown} lang={lang} path={path} passage={passage} />

          <hr className="my-10" />

          <nav aria-label={t('ui.adjacentChapters')} className="grid grid-cols-1 gap-3 sm:grid-cols-2">
            {prev ? (
              <FooterLink kind="prev" lang={lang} path={prev.path} />
            ) : (
              <span />
            )}
            {next ? <FooterLink kind="next" lang={lang} path={next.path} /> : <span />}
          </nav>
        </article>
      </div>

      {/* Right-side on-this-page TOC (desktop only) */}
      <Toc articleRef={articleRef} path={path} lang={lang} />
    </div>
  )
}

function FooterLink({
  kind,
  lang,
  path,
}: {
  kind: 'prev' | 'next'
  lang: Lang
  path: string
}) {
  const { t } = useTranslation()
  return (
    <Link
      to={docPath(lang, path)}
      className={`np-card np-doc-nav group flex flex-col gap-1 px-4 py-3 ${
        kind === 'next' ? 'sm:text-right' : ''
      }`}
    >
      <span
        className={`flex items-center gap-1 text-xs text-on-surface-variant ${
          kind === 'next' ? 'sm:justify-end' : ''
        }`}
      >
        {kind === 'prev' ? (
          <>
            <ArrowLeft size={14} /> {t('ui.prev')}
          </>
        ) : (
          <>
            {t('ui.next')} <ArrowRight size={14} />
          </>
        )}
      </span>
      <span className="font-medium text-on-surface group-hover:text-[var(--np-accent-text)]">
        {t(navTitleKey(path))}
      </span>
    </Link>
  )
}
