import { useLocation, useNavigate } from 'react-router'
import { useTranslation } from 'react-i18next'
import { LANGUAGES, LANGUAGE_LABELS, persistLang, type Lang } from '../i18n/languages'
import { docPath } from '../lib/docPath'
import { sectionPosition } from '../lib/sections'

/**
 * Language control for the sidebar footer: a segmented `DE | EN`.
 *
 * Both languages are shown so the choice is visible without clicking, and each segment targets
 * its own language directly instead of cycling, so the control still works if `LANGUAGES` gains
 * a third entry.
 *
 * Switching keeps the reader on the same page: only the language segment of the route changes,
 * so `/de/security/hardening` becomes `/en/security/hardening`.
 */
export default function LanguageSwitcher({ lang, current }: { lang: Lang; current: string }) {
  const navigate = useNavigate()
  const location = useLocation()
  const { t } = useTranslation()

  return (
    <div className="np-sb-lang" role="group" aria-label={t('ui.language')}>
      {LANGUAGES.map((code) => {
        const active = code === lang
        return (
          <button
            key={code}
            type="button"
            // Confirming the active language also makes it an explicit preference.
            onClick={() => {
              persistLang(code)
              if (!active) {
                const section = sectionPosition(location.hash)
                navigate(`${docPath(code, current)}${location.search}${section === -1 ? location.hash : ''}`, {
                  state: section === -1 ? null : { section },
                })
              }
            }}
            className={active ? 'is-active' : undefined}
            aria-current={active ? 'true' : undefined}
            // The visible label is a two-letter code; screen readers get the full language name.
            aria-label={LANGUAGE_LABELS[code]}
            title={LANGUAGE_LABELS[code]}
          >
            {code.toUpperCase()}
          </button>
        )
      })}
    </div>
  )
}
