import { describe, expect, it } from 'vitest'
import { getContent } from './content'
import { searchSnippet } from './search-snippet'

describe('search snippets', () => {
  it.each([
    ['de', 'Werte', 'Windows-Server: Verfügbar', 'Desktop-App: Verfügbar'],
    ['en', 'Values', 'Windows Server: Available', 'Desktop app: Available'],
  ] as const)('reads WinRM values with the column names from the %s chapter', async (lang, values, server, desktop) => {
    const snippet = async (path: string) => {
      const markdown = await getContent(lang, path)
      if (!markdown) throw new Error(path)
      return searchSnippet(markdown, markdown.toLowerCase().indexOf('winrm'), 'winrm')
    }
    expect(await snippet('configuration/appsettings')).toBe(`Remote:Provider · ${values}: winrm, noop · Default: winrm`)
    const comparison = await snippet('deployment/overview')
    expect(comparison).toContain('WinRM')
    expect(comparison).toContain(server)
    expect(comparison).toContain(desktop)
    expect(comparison).not.toContain('|')
  })

  it('shows the searchable technical term without a diagram branch or Markdown link', () => {
    const diagram = '```text\n  |-- WinRM client\n```'
    expect(searchSnippet(diagram, diagram.indexOf('WinRM'), 'winrm')).toBe('WinRM client')
    const link = '- See [the WinRM guide](./remote-execution) for details.'
    expect(searchSnippet(link, link.indexOf('WinRM'), 'winrm')).toBe('See the WinRM guide for details.')
  })
})
