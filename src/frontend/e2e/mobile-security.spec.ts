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

  test('edits per-host SBOM exclude patterns from the mobile card', async ({ page }) => {
    await page.getByRole('button', { name: /More views and options/i }).click()
    await page.getByRole('dialog').getByRole('button', { name: /Security Audit/i }).click()

    await page.getByTestId('security-tab-sboms').click()
    await expect(page.getByTestId('host-sbom-panel')).toBeVisible()

    // The seeded host card shows its custom excludes badge.
    const badge = page.getByTestId('sbom-excludes-badge-11111111-1111-1111-1111-111111111111')
    await expect(badge).toBeVisible()
    await expect(badge).toHaveTextContent('1 exclude')

    // Admin-gated Excludes button meets the 44px touch-target rule on mobile.
    const excludesButton = page.getByTestId(
      'edit-sbom-excludes-11111111-1111-1111-1111-111111111111'
    )
    await expect(excludesButton).toBeVisible()
    const box = await excludesButton.boundingBox()
    expect(box?.height).toBeGreaterThanOrEqual(44)

    await excludesButton.click()
    const dialog = page.getByRole('dialog')
    await expect(dialog).toBeVisible()

    const textarea = dialog.getByTestId('host-sbom-excludes-textarea')
    await expect(textarea).toHaveValue('./data/custom/**')
    await textarea.fill('./data/custom/**\n./sessions/**')
    await dialog.getByTestId('save-host-sbom-excludes').click()

    await expect(dialog).toBeHidden()
    await expect(
      page.getByText(/Saved 2 custom exclude pattern\(s\) for k8s-control-01/)
    ).toBeVisible()
    await expect(page.getByTestId('sbom-excludes-badge-11111111-1111-1111-1111-111111111111')).toHaveTextContent(
      '2 excludes'
    )
  })
})