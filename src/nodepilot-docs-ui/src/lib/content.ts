import { allPages } from '../data/nav'
import { DEFAULT_LANG, type Lang } from '../i18n/languages'

// Each chapter is a separate chunk shared by article navigation and full-text search.
const modules = import.meta.glob<string>(['../../content/de/**/*.md', '../../content/en/**/*.md'], {
  query: '?raw',
  import: 'default',
})

export const chapters: Record<Lang, Record<string, () => Promise<string>>> = { en: {}, de: {} }
for (const [file, load] of Object.entries(modules)) {
  const [, lang, path] = file.match(/\/content\/(de|en)\/(.+)\.md$/)!
  chapters[lang as Lang][path] = load
}

export function hasTranslation(lang: Lang, path: string): boolean {
  return Object.hasOwn(chapters[lang], path)
}

export async function getContent(lang: Lang, path: string): Promise<string | undefined> {
  const source = hasTranslation(lang, path) ? lang : DEFAULT_LANG
  if (!hasTranslation(source, path)) return undefined
  const markdown = await chapters[source][path]()
  return markdown.replaceAll(__NP_SOURCE_ORIGIN__, __NP_SITE_ORIGIN__)
}

export async function searchCorpus(lang: Lang): Promise<Record<string, string>> {
  const entries = await Promise.all(allPages.map(async ({ path }) =>
    [path, await getContent(lang, path) ?? ''] as const))
  return Object.fromEntries(entries)
}

export const availablePages = allPages.filter(({ path }) => hasTranslation(DEFAULT_LANG, path))
