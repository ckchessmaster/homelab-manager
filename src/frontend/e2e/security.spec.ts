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

  test('renders KEV and risk-score badges on enriched findings', async ({ page }) => {
    await page.getByRole('button', { name: /Security Audit/i }).first().click()

    const rows = page.getByTestId('security-finding-row')
    await expect(rows).toHaveCount(2)

    // The critical finding is KEV-listed with a composite risk score of 97.
    await expect(rows.first()).toContainText('KEV')
    await expect(rows.first()).toContainText('97')

    // KPI tiles reflect the enrichment summary.
    await expect(page.getByText('KEV:')).toBeVisible()
    await expect(page.getByText('Misconfigs:')).toBeVisible()
  })

  test('opens the Suppression Rules and Host SBOMs tabs', async ({ page }) => {
    await page.getByRole('button', { name: /Security Audit/i }).first().click()

    await page.getByTestId('security-tab-rules').click()
    await expect(page.getByTestId('suppression-rules-panel')).toBeVisible()
    await expect(page.getByText('No suppression rules defined')).toBeVisible()

    await page.getByTestId('security-tab-sboms').click()
    await expect(page.getByTestId('host-sbom-panel')).toBeVisible()
    await expect(page.getByText('k8s-control-01').first()).toBeVisible()
    await expect(page.getByText('1.4.1')).toBeVisible() // syft version
    await expect(page.getByText('640')).toBeVisible() // package count

    // Failed collection surfaces a badge + the API diagnostic (no silent 'None').
    const failedBadge = page.getByTestId('sbom-status-failed-22222222-2222-2222-2222-222222222222')
    await expect(failedBadge).toBeVisible()
    await expect(failedBadge).toHaveText('Failed')
    await expect(
      page.getByTestId('sbom-error-22222222-2222-2222-2222-222222222222')
    ).toContainText('syft is not installed')

    // In-flight collection shows the Collecting badge and disables retry.
    await expect(
      page.getByTestId('sbom-status-collecting-33333333-3333-3333-3333-333333333333')
    ).toBeVisible()
    await expect(
      page.getByTestId('collect-sbom-33333333-3333-3333-3333-333333333333')
    ).toBeDisabled()
  })

  test('dispatches fleet-wide SBOM collection from the Host SBOMs toolbar', async ({ page }) => {
    await page.getByRole('button', { name: /Security Audit/i }).first().click()

    await page.getByTestId('security-tab-sboms').click()
    await expect(page.getByTestId('host-sbom-panel')).toBeVisible()

    await page.getByTestId('collect-all-sbom').click()
    await expect(page.getByText(/dispatched to 3 host\(s\); 0 skipped/)).toBeVisible()
  })

  test('captures an ignore reason through the inspector', async ({ page }) => {
    await page.getByRole('button', { name: /Security Audit/i }).first().click()

    const rows = page.getByTestId('security-finding-row')
    await rows.first().click()

    const dialog = page.getByRole('dialog')
    await expect(dialog).toBeVisible()

    await dialog.getByTestId('ignore-button').click()
    await dialog.getByTestId('ignore-reason-input').fill('Backported distro package')
    await dialog.getByTestId('confirm-ignore-button').click()

    // The PATCH mock returns the finding as Resolved; the sheet stays open with updated state.
    await expect(dialog).toBeVisible()
  })
})