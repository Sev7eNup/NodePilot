export const headingSelector = 'h1[id], h2[id], h3[id], h4[id], h5[id], h6[id]'

export function fragmentId(hash: string): string {
  try { return decodeURIComponent(hash.slice(1)) } catch { return '' }
}

/** Both translations follow the same heading outline, checked across the corpus in tests. */
export function sectionPosition(hash: string): number {
  return Array.from(document.querySelectorAll(`.np-prose :is(${headingSelector})`))
    .findIndex(heading => heading.id === fragmentId(hash))
}
