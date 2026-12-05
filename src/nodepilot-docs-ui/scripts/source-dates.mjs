// Last commit date per tracked file, for the `<lastmod>` of both sitemaps.
//
// A sitemap date is only worth sending if it is real: a crawler that finds dates moving
// without the page moving stops using them. So the date comes from the commit that last
// touched the file behind the page, and nothing is emitted when that cannot be known —
// outside a checkout, or in a shallow clone, where every file maps to the single fetched
// commit and would claim the same, wrong day.
import { execFileSync } from 'node:child_process'

/** Runs git in `cwd`; returns null when git is missing or the command fails. */
function git(args, cwd) {
  try {
    return execFileSync('git', args, {
      cwd,
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'ignore'],
      maxBuffer: 64 * 1024 * 1024,
    })
  } catch {
    return null
  }
}

/**
 * Commit dates of every file below `pathspecs`, as `YYYY-MM-DD` keyed by path relative to
 * `cwd`. Empty when the history cannot answer the question.
 *
 * One `git log` call for the whole set: 130 pages would otherwise be 130 processes. The log
 * runs newest first, so the first date seen for a path is its latest change.
 */
export function sourceDates(cwd, pathspecs) {
  if (git(['rev-parse', '--is-inside-work-tree'], cwd)?.trim() !== 'true') return new Map()
  if (git(['rev-parse', '--is-shallow-repository'], cwd)?.trim() !== 'false') return new Map()

  // --relative reports paths against cwd instead of the repository root, so callers name
  // files as they see them.
  const log = git(['log', '--relative', '--no-renames', '--date-order', '--format=%x00%cs', '--name-only', '--', ...pathspecs], cwd)
  return log ? parseLog(log) : new Map()
}

/**
 * Reads `git log --format=%x00%cs --name-only` into a date per path. The log runs newest
 * first, so the first date seen for a path is its latest change. NUL marks a date line,
 * which a file path can never start with.
 */
export function parseLog(log) {
  const dates = new Map()
  let date = ''
  for (const line of log.split('\n')) {
    if (line.startsWith('\0')) date = line.slice(1)
    else if (line !== '' && date !== '' && !dates.has(line)) dates.set(line, date)
  }
  return dates
}

/**
 * Newest date among the named sources, or undefined when none of them is known. A page whose
 * content sits in several files changed when the last of them changed. A source ending in `/`
 * names a directory, so a file added there later counts without being listed here.
 */
export function newestOf(dates, sources) {
  const known = []
  for (const source of sources) {
    if (source.endsWith('/')) {
      for (const [path, date] of dates) if (path.startsWith(source)) known.push(date)
    } else {
      const date = dates.get(source)
      if (date !== undefined) known.push(date)
    }
  }
  return known.sort().pop()
}
