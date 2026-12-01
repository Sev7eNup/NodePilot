import { expect, test } from '@playwright/test'

for (const width of [320, 612, 1440]) {
  test(`workflow labels stay legible and separate at ${width}px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 })
    await page.emulateMedia({ reducedMotion: 'reduce' })
    await page.goto('/')
    await page.locator('#node-check[transform]').waitFor()
    await page.evaluate(() => document.fonts.ready)
    const labels = await page.locator('#workflow-svg .edge-label, #workflow-svg .node-label').evaluateAll(elements =>
      elements.map(element => {
        const text = (element.querySelector('text') ?? element) as SVGTextElement
        return {
          name: text.textContent ?? '',
          size: parseFloat(getComputedStyle(text).fontSize) * text.getScreenCTM()!.a,
          rect: element.getBoundingClientRect().toJSON(),
        }
      }),
    )
    expect(labels).toHaveLength(9)
    for (const [index, label] of labels.entries()) {
      expect(label.size, label.name).toBeGreaterThanOrEqual(12)
      for (const other of labels.slice(index + 1)) {
        const a = label.rect
        const b = other.rect
        expect(a.right <= b.left || a.left >= b.right || a.bottom <= b.top || a.top >= b.bottom,
          `${label.name} beside ${other.name}`).toBe(true)
      }
    }
  })
}
