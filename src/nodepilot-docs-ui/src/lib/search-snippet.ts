import { stripInline, summarize, truncate } from './markdown-summary'

function cells(line: string): string[] {
  return line.trim().replace(/^\||\|$/g, '').split(/(?<!\\)\|/).map(cell =>
    stripInline(cell).replace(/\s*\\\|\s*/g, ', '))
}

/** Search still matches the source, including command names and configuration keys. */
export function searchSnippet(markdown: string, match: number, query: string): string {
  if (match < 0) return summarize(markdown)
  const start = markdown.lastIndexOf('\n', match - 1) + 1
  const end = markdown.indexOf('\n', match)
  const line = markdown.slice(start, end < 0 ? undefined : end).trim()
  const before = markdown.slice(0, start)
  let text: string
  if ((before.match(/^\s*(?:```|~~~)/gm)?.length ?? 0) % 2 === 1) {
    // Drop tree branches in diagrams while retaining command syntax in code examples.
    text = line.replace(/^[\s│├└─┌┐┘┤┬┴┼]+|^\s*\|[ -]*-+\s*/gu, '').trim()
  } else if (line.startsWith('|')) {
    const rows = before.slice(0, -1).split(/\r?\n/)
    let first = rows.length
    while (first > 0 && rows[first - 1].trimStart().startsWith('|')) first--
    const labels = cells(rows[first] ?? '')
    text = cells(line).map((value, i) => i && labels[i] ? `${labels[i]}: ${value}` : value).join(' · ')
  } else {
    text = stripInline(line.replace(/^(?:#{1,6}\s+|>\s*|[-*+]\s+|\d+\.\s+)/, ''))
  }
  if (!text) return summarize(markdown)
  if (text.length <= 180) return text
  const index = text.toLowerCase().indexOf(query)
  const begin = Math.max(0, index - 55)
  const boundary = begin > 0 ? text.lastIndexOf(' ', begin) : 0
  const left = boundary >= 0 && begin - boundary < 30 ? boundary : begin
  return `${left ? '… ' : ''}${truncate(text.slice(left).trim(), 180)}`
}
