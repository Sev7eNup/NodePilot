import { Link } from 'react-router'
import ReactMarkdown, { type Components } from 'react-markdown'
import remarkGfm from 'remark-gfm'
import rehypeSlug from 'rehype-slug'
import rehypeHighlight from 'rehype-highlight'
import type { Lang } from '../i18n/languages'
import { docPath } from '../lib/docPath'
import { markSearchPassage, type SearchPassage } from '../lib/search-passage.ts'

/** Markdown paths refer to source siblings, not the published index.html directory. */
export function resolveDocLink(href: string, currentPath: string, lang: Lang): string | null {
  if (!href || href.startsWith('#') || href.startsWith('//') || /^[a-z][a-z0-9+.-]*:/i.test(href)) return null
  const base = currentPath.includes('/') ? currentPath.replace(/[^/]*$/, '') : ''
  const url = new URL(href, `https://docs.invalid/${base}`)
  const path = url.pathname.replace(/^\//, '').replace(/\/+$/, '').replace(/\.md$/, '')
  return `${docPath(lang, path)}${url.search}${url.hash}`
}

const headings: Components = {
  h1: ({ id, children }) => <h1 id={id} tabIndex={-1}>{children}</h1>,
  h2: ({ id, children }) => <h2 id={id} tabIndex={-1}>{children}</h2>,
  h3: ({ id, children }) => <h3 id={id} tabIndex={-1}>{children}</h3>,
  h4: ({ id, children }) => <h4 id={id} tabIndex={-1}>{children}</h4>,
  h5: ({ id, children }) => <h5 id={id} tabIndex={-1}>{children}</h5>,
  h6: ({ id, children }) => <h6 id={id} tabIndex={-1}>{children}</h6>,
}

/** Shared by the static build and the interactive docs, including heading IDs and links. */
export default function DocMarkdown({ markdown, lang, path, passage }: { markdown: string; lang: Lang; path: string; passage?: SearchPassage }) {
  return <ReactMarkdown remarkPlugins={[remarkGfm]} rehypePlugins={passage
    ? [rehypeSlug, rehypeHighlight, [markSearchPassage, passage]]
    : [rehypeSlug, rehypeHighlight]} components={{
    ...headings,
    a: ({ href = '', children }) => {
      const target = resolveDocLink(href, path, lang)
      if (target !== null) return <Link to={target}>{children}</Link>
      if (/^https?:\/\//.test(href)) return <a href={href} target="_blank" rel="noreferrer">{children}</a>
      return <a href={href}>{children}</a>
    },
  }}>{markdown}</ReactMarkdown>
}
