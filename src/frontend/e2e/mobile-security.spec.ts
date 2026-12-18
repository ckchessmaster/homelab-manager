import { test, expect } from '@playwright/test'
import { setupMockApi } from './fixtures/mockApi'
import { mockSecurityApi as mockSecurityApiForMobile } from './fixtures/mockSecurityApi'

test.describe('Security Audit View (mobile)', () => {
  test.beforeEach(async ({ page }) => {
    await setupMockApi(page)
    await mockSecurityApiForMobile(page)
    await page.goto('/')
  })

  test('opens Security Audit from the More drawer and shows the metric strip', async ({ page }) => {
    // Open the "More" drawer from the bottom navigation bar
    await page.getByRole('button', { name: /More views and options/i }).click()
    await expect(page.getByText('ControlPlane Navigation')).toBeVisible()

    // Scope to the drawer dialog (the hidden desktop sidebar also contains the label)
    await page.getByRole('dialog').getByRole('button', { name: /Security Audit/i }).click()

    await expect(page.getByTestId('security-audit-view')).toBeVisible()
    await expect(page.getByText('Critical:')).toBeVisible()
    await expect(page.getByText('Affected Assets:')).toBeVisible()
  })

  test('tapping a finding card opens the vulnerability inspector', async ({ page }) => {
    await page.getByRole('button', { name: /More views and options/i }).click()
    await page.getByRole('dialog').getByRole('button', { name: /Security Audit/i }).click()

    const cards = page.getByTestId('security-mobile-cards').getByRole('button')
    await expect(cards.first()).toBeVisible()
    await cards.first().click()

    const dialog = page.getByRole('dialog')
    await expect(dialog).toBeVisible()
    await expect(dialog).toContainText('CVE-2026-50001')
  })
})