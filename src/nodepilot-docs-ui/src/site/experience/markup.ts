import { messages } from '../i18n'
import type { Lang } from '../../i18n/languages'
import { additionalMissions } from './missions'

export function experienceMarkup(lang: Lang, base: string): string {
  const copy = messages[lang].experience
  const mobileTours = new Set(['diagnose', 'file', 'machine', 'maintenance'])
  const desktopHint = lang === 'de' ? 'Diese Tour braucht den Desktop-Designer.' : 'This tour requires the desktop designer.'
  const mobileAction = lang === 'de' ? 'Mobile Tour: Fehler untersuchen' : 'Mobile tour: diagnose a failure'
  const card = (mission: { id: string; title: string; text: string; steps: readonly string[]; duration: string }, number: number) => `<article class="experience-mission" data-mission="${mission.id}">
    <span class="experience-mission-number" aria-hidden="true">${String(number).padStart(2, '0')}</span>
    <h2>${mission.title}</h2><p>${mission.text}</p>
    <ol>${mission.steps.map(step => `<li>${step}</li>`).join('')}</ol>
    <div class="experience-mission-action${mobileTours.has(mission.id) ? '' : ' mission-desktop-only'}"><a class="button ${number === 1 ? 'button-primary' : 'button-secondary'}" data-tour="${mission.id}">${copy.moreAction}</a><span class="experience-mission-duration">${mission.duration}</span></div>
    ${mobileTours.has(mission.id) ? '' : `<div class="mission-mobile-only"><p>${desktopHint}</p><a class="button button-secondary" href="${base}demo/?tour=diagnose&amp;lang=${lang}">${mobileAction}</a></div>`}
  </article>`
  const build = additionalMissions[lang].find(mission => mission.id === 'build')!
  const extra = additionalMissions[lang].filter(mission => mission.id !== 'build').map((mission, index) => card(mission, index + 4)).join('')
  return `<div class="experience-missions">
    ${card(build, 1)}
    <article class="experience-mission" data-mission="diagnose"><span class="experience-mission-number" aria-hidden="true">02</span><h2 data-experience-text="secondTitle"></h2><p data-experience-text="secondText"></p><blockquote><code>File Copy → Access denied</code><span data-experience-text="clue"></span></blockquote><div class="experience-mission-action"><a class="button button-secondary" data-tour="diagnose" data-experience-text="secondAction"></a></div></article>
    <article class="experience-mission" data-mission="file"><span class="experience-mission-number" aria-hidden="true">03</span><h2 data-experience-text="firstTitle"></h2><p data-experience-text="firstText"></p><ol><li data-experience-text="firstStep"></li><li data-experience-text="secondStep"></li><li data-experience-text="thirdStep"></li></ol><div class="experience-mission-action"><a class="button button-secondary" data-tour="file" data-experience-text="firstAction"></a></div></article>
    ${extra}
  </div><p class="experience-notice" data-experience-text="notice"></p>`.replace(/data-experience-text="([^"]+)"><\//g, (_match, key: keyof typeof copy) => `data-experience-text="${key}">${copy[key]}</`)
    .replace(/data-tour="([^"]+)"/g, (_match, tour: string) => `data-tour="${tour}" href="${base}demo/?tour=${tour}&amp;lang=${lang}"`)
}
