import type { Element, Root, Text } from 'hast'

export interface SearchPassage {
  offset: number
  query: string
}

/** Source positions survive Markdown rendering, including links and highlighted code blocks. */
export function markSearchPassage(match: SearchPassage) {
  return (tree: Root) => {
    let container: Root | Element = tree
    while (true) {
      const children: Root['children'] = container.children
      const child = children.find((node): node is Element => node.type === 'element'
        && (node.position?.start.offset ?? Infinity) <= match.offset
        && match.offset < (node.position?.end.offset ?? -1))
      if (!child) break
      container = child
    }
    if (container.type === 'root') return

    // A term can span multiple syntax-highlighted tokens. Mark the matching text in each
    // token without changing the nesting of code, links or table cells.
    const leaves: { parent: Element; node: Text; start: number }[] = []
    let content = ''
    function collect(parent: Element) {
      for (const node of parent.children) {
        if (node.type === 'element') collect(node)
        else if (node.type === 'text') {
          leaves.push({ parent, node, start: content.length })
          content += node.value
        }
      }
    }
    collect(container)
    const index = content.toLowerCase().indexOf(match.query)
    // A URL or a formatting token can match only the source. Show its rendered label.
    const first = index >= 0 ? index : content.search(/\S/)
    if (first < 0) return
    const end = index >= 0 ? index + match.query.length : content.trimEnd().length
    for (const { parent, node, start } of leaves) {
      const from = Math.max(0, first - start)
      const to = Math.min(node.value.length, end - start)
      if (from >= to) continue
      parent.children.splice(parent.children.indexOf(node), 1,
        { type: 'text', value: node.value.slice(0, from) },
        { type: 'element', tagName: 'mark', properties: { className: ['np-search-passage'], tabIndex: -1 },
          children: [{ type: 'text', value: node.value.slice(from, to) }] },
        { type: 'text', value: node.value.slice(to) })
    }
  }
}
