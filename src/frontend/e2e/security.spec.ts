import { test, expect } from '@playwright/test'
import { setupMockApi } from './fixtures/mockApi'
import { mockSecurityApi } from './fixtures/mockSecurityApi'

test.describe('Security Audit View (desktop)', () => {
  test.beforeEach(async ({ page }) => {
    await setupMockApi(page)
    await mockSecurityApi(page)
    await page.goto('/')
  })

  test('navigates to the Security tab and renders the metric strip', async ({ page }) => {
    await page.getByRole('button', { name: /Security Audit/i }).first().click()

    await expect(page.getByRole('heading', { name: /Security Audit/i }).first()).toBeVisible()
    await expect(page.getByTestId('security-audit-view')).toBeVisible()
    await expect(page.getByText('Critical:')).toBeVisible()
    await expect(page.getByText('High:')).toBeVisible()
    await expect(page.getByText('Affected Assets:')).toBeVisible()
    await expect(page.getByText('Last Scan:')).toBeVisible()
  })

  test('lists findings and opens the vulnerability inspector', async ({ page }) => {
    await page.getByRole('button', { name: /Security Audit/i }).first().click()

    const rows = page.getByTestId('security-finding-row')
    await expect(rows).toHaveCount(2)
    await expect(page.getByText('CVE-2026-50001')).toBeVisible()

    await rows.first().click()

    const dialog = page.getByRole('dialog')
    await expect(dialog).toBeVisible()
    await expect(dialog).toContainText('CVE-2026-50001')
    await expect(dialog).toContainText('OpenSSL remote code execution vulnerability')
    await expect(dialog).toContainText('openssl')
    await expect(dialog.getByRole('button', { name: /Mark Resolved/i })).toBeVisible()
  })

  test('shows scan history and a working Scan Now action', async ({ page }) => {
    await page.getByRole('button', { name: /Security Audit/i }).first().click()

    await expect(page.getByText('Scan History')).toBeVisible()
    await expect(page.getByText('Scheduled')).toBeVisible()

    const scanButton = page.getByRole('button', { name: /Scan Now/i })
    await expect(scanButton).toBeVisible()
    await scanButton.click()
    await expect(page.getByText('Scan dispatched')).toBeVisible()
  })
})