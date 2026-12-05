import { test, expect, type Page, type BrowserContext } from '@playwright/test'
import { setupMockApi } from './fixtures/mockApi'

// Real touch gestures require the full Chromium build (the headless shell
// does not run the compositor path used by CDP touch input).
test.use({ channel: 'chromium' })

async function touchDragScroll(page: Page, context: BrowserContext, fromY: number, toY: number) {
  const cdp = await context.newCDPSession(page)
  const dispatch = (type: 'touchStart' | 'touchMove' | 'touchEnd', y: number) =>
    cdp.send('Input.dispatchTouchEvent', {
      type,
      touchPoints: type === 'touchEnd' ? [] : [{ x: 200, y }],
      timestamp: Date.now() / 1000,
    })

  const step = fromY > toY ? -40 : 40
  await dispatch('touchStart', fromY)
  for (let y = fromY; fromY > toY ? y >= toY : y <= toY; y += step) {
    await dispatch('touchMove', y)
    await page.waitForTimeout(16)
  }
  await dispatch('touchEnd', toY)
  await page.waitForTimeout(400)
}

async function scrollY(page: Page): Promise<number> {
  return page.evaluate(() => window.scrollY)
}

// `overscroll-behavior-y: contain` on the page root completely kills touch
// scrolling (verified via CDP touch drag), and in an installed PWA it is
// applied via `@media (display-mode: standalone)` — a mode Playwright cannot
// emulate. Guard at the stylesheet level instead so the rule can never creep
// back in, regardless of display mode.
async function pageRootOverscrollRules(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const hits: string[] = []
    const isPageRoot = (selector: string) => /(^|,)\s*(html|body|:root)(\s*(,|$))/.test(selector)
    const collect = (rules: CSSRuleList) => {
      for (const rule of Array.from(rules)) {
        if (rule instanceof CSSGroupingRule) {
          collect(rule.cssRules)
        } else if (rule instanceof CSSStyleRule && isPageRoot(rule.selectorText)) {
          const style = rule.style
          const blocked = new Set(['contain', 'none'])
          if (blocked.has(style.overscrollBehaviorY) || blocked.has(style.overscrollBehavior)) {
            hits.push(
              `${rule.selectorText} { overscroll-behavior: ${style.overscrollBehavior || style.overscrollBehaviorY} }`
            )
          }
        }
      }
    }
    for (const sheet of Array.from(document.styleSheets)) {
      try {
        collect(sheet.cssRules)
      } catch {
        // cross-origin sheets are irrelevant here
      }
    }
    return hits
  })
}

test.describe('Mobile Touch Scrolling', () => {
  test('touch drag scrolls the main view', async ({ page, isMobile, context }) => {
    test.skip(!isMobile, 'mobile only')
    await setupMockApi(page)
    await page.goto('/')
    await expect(page.getByTestId('host-mobile-cards')).toBeVisible({ timeout: 15000 })

    const before = await scrollY(page)
    await touchDragScroll(page, context, 600, 200)
    const after = await scrollY(page)

    expect(after).toBeGreaterThan(before)
  })

  test('page remains scrollable after opening and closing the More drawer', async ({ page, isMobile, context }) => {
    test.skip(!isMobile, 'mobile only')
    await setupMockApi(page)
    await page.goto('/')
    await expect(page.getByTestId('host-mobile-cards')).toBeVisible({ timeout: 15000 })

    const bottomNav = page.getByRole('navigation', { name: /Mobile Navigation Bar/i })
    await bottomNav.getByRole('button', { name: /More views and options/i }).click()
    await expect(page.getByText('ControlPlane Navigation')).toBeVisible()

    // Runtime version from the mocked backend is rendered in the drawer footer
    await expect(page.getByText('ControlPlane v1.12.3')).toBeVisible()

    await page.getByRole('button', { name: /Close dialog/i }).click()
    await expect(page.getByText('ControlPlane Navigation')).not.toBeVisible()

    // Scroll lock must be fully released: body scroll must work again
    const before = await scrollY(page)
    await touchDragScroll(page, context, 600, 200)
    const after = await scrollY(page)
    expect(after).toBeGreaterThan(before)
  })

  test('page remains scrollable after opening and closing the host inspector', async ({ page, isMobile, context }) => {
    test.skip(!isMobile, 'mobile only')
    await setupMockApi(page)
    await page.goto('/')
    const cards = page.getByTestId('host-mobile-cards')
    await expect(cards).toBeVisible({ timeout: 15000 })

    await cards.getByText('k8s-control-01').click()
    await expect(page.getByRole('heading', { name: 'k8s-control-01' })).toBeVisible()
    await page.getByRole('button', { name: /Close dialog/i }).click()
    await expect(page.getByRole('heading', { name: 'k8s-control-01' })).not.toBeVisible()

    const before = await scrollY(page)
    await touchDragScroll(page, context, 600, 200)
    const after = await scrollY(page)
    expect(after).toBeGreaterThan(before)
  })

  test('app stylesheet never disables page-level overscroll (standalone-PWA scroll regression)', async ({ page, isMobile, context }) => {
    test.skip(!isMobile, 'mobile only')
    await setupMockApi(page)
    await page.goto('/')
    await expect(page.getByTestId('host-mobile-cards')).toBeVisible({ timeout: 15000 })

    // `overscroll-behavior-y: contain` on html/body kills touch scrolling in
    // standalone PWAs (the v1.12.1 PWA regression). The rule must not exist.
    expect(await pageRootOverscrollRules(page)).toEqual([])

    // And the page itself remains touch-scrollable.
    const before = await scrollY(page)
    await touchDragScroll(page, context, 600, 200)
    expect(await scrollY(page)).toBeGreaterThan(before)
  })
})
