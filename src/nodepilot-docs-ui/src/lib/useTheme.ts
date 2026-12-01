import { useEffect, useState } from 'react'
import faviconDark from '../assets/logo-dark.png'
import faviconLight from '../assets/logo-light.png'

type Theme = 'light' | 'dark'
const key = 'np-docs-theme'

function storedTheme(): Theme | null {
  try {
    const stored = localStorage.getItem(key)
    if (stored === 'dark' || stored === 'light') return stored
  } catch { /* Storage is optional. */ }
  return null
}

export function useTheme() {
  const [chosen, setChosen] = useState(storedTheme)
  const [systemDark, setSystemDark] = useState(() => matchMedia('(prefers-color-scheme: dark)').matches)
  const theme = chosen ?? (systemDark ? 'dark' : 'light')

  useEffect(() => {
    const media = matchMedia('(prefers-color-scheme: dark)')
    const update = () => setSystemDark(media.matches)
    update()
    media.addEventListener('change', update)
    return () => media.removeEventListener('change', update)
  }, [])

  useEffect(() => {
    document.documentElement.classList.toggle('dark', theme === 'dark')
    const favicon = document.querySelector<HTMLLinkElement>('#docs-favicon')
    if (favicon) favicon.href = theme === 'dark' ? faviconDark : faviconLight
  }, [theme])

  function toggle() {
    const next = theme === 'dark' ? 'light' : 'dark'
    setChosen(next)
    try { localStorage.setItem(key, next) } catch { /* Apply the choice for this visit. */ }
  }
  return { theme, toggle }
}
