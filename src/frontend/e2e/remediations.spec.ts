import { test, expect } from '@playwright/test'
import { setupMockApi } from './fixtures/mockApi'
import { mockSecurityApi } from './fixtures/mockSecurityApi'
import {
  mockRemediationsApi,
  E2E_RUN_COMPLETED_ID,
  E2E_RUN_PENDING_ID,
  E2E_RUN_RUNNING_ID,
  E2E_RUN_PENDING_SHA,
} from './fixtures/mockRemediationsApi'

test.describe('Remediations (desktop)', () => {
  test.beforeEach(async ({ page }) => {
    await setupMockApi(page)
    await mockSecurityApi(page)
    await mockRemediationsApi(page)
    await page.goto('/')
  })

  async function openRemediationsTab(page: import('@playwright/test').Page) {
    await page.getByRole('button', { name: /Security Audit/i }).first().click()
    await page.getByTestId('security-tab-remediations').click()
    await expect(page.getByTestId('remediations-panel')).toBeVisible()
  }

  test('renders the remediation queue with metrics, MCP badge, and status filters', async ({ page }) => {
    await openRemediationsTab(page)

    // Both seeded runs render (desktop table rows).
    await expect(page.getByTestId(`remediation-row-${E2E_RUN_PENDING_ID}`)).toBeVisible()
    await expect(page.getByTestId(`remediation-row-${E2E_RUN_RUNNING_ID}`)).toBeVisible()

    // Metrics strip + pending-approval badge.
    await expect(page.getByText('Needs review')).toBeVisible()
    await expect(page.getByTestId('remediation-row-' + E2E_RUN_PENDING_ID).getByText('MCP', { exact: true })).toBeVisible()
    await expect(page.getByTestId('remediation-row-' + E2E_RUN_PENDING_ID).getByText('PendingApproval')).toBeVisible()
    await expect(page.getByTestId('remediation-row-' + E2E_RUN_RUNNING_ID).getByText('ELEVATED')).toBeVisible()

    // Status filter re-queries the API.
    await page.getByTestId('remediation-status-filter').selectOption('Running')
    await expect(page.getByTestId(`remediation-row-${E2E_RUN_RUNNING_ID}`)).toBeVisible()
    await expect(page.getByTestId(`remediation-row-${E2E_RUN_PENDING_ID}`)).toHaveCount(0)
  })

  test('opens the run detail with the immutable script body and full digest', async ({ page }) => {
    await openRemediationsTab(page)

    await page.getByTestId(`remediation-row-${E2E_RUN_PENDING_ID}`).click()

    const sheet = page.getByRole('dialog')
    await expect(sheet).toBeVisible()
    await expect(sheet.getByTestId('detail-script-body')).toContainText('apt-get install -y openssl')
    await expect(sheet.getByTestId('detail-sha-full')).toContainText(E2E_RUN_PENDING_SHA)
    await expect(sheet.getByText('Rollout policy')).toBeVisible()
    await expect(sheet.getByText('linux-canary')).toBeVisible()
  })

  test('approves a staged run after digest confirmation', async ({ page }) => {
    await openRemediationsTab(page)

    await page.getByTestId(`remediation-row-${E2E_RUN_PENDING_ID}`).click()
    const sheet = page.getByRole('dialog')
    await sheet.getByTestId('approve-run-button').click()

    // Confirmation dialog: target count + full digest (scoped to the dialog so
    // the sheet's own description text cannot collide).
    const confirmButton = page.getByTestId('confirm-approve-button')
    await expect(confirmButton).toBeVisible()
    const confirmDialog = page.locator('[role="dialog"]').filter({ has: confirmButton })
    await expect(confirmDialog.getByText('3 host(s)', { exact: true })).toBeVisible()
    await expect(confirmDialog.getByText(E2E_RUN_PENDING_SHA)).toBeVisible()

    await confirmButton.click()

    // The mock flips the run to Approved; the detail + queue converge.
    await expect(sheet.getByText('Approved')).toBeVisible({ timeout: 10_000 })
  })

  test('shows a visible error banner when the approval digest mismatches (409)', async ({ page }) => {
    await openRemediationsTab(page)

    // Intercept the approve call and force a 409 to exercise the error banner.
    await page.route(/\/api\/v1\/security\/remediations\/[0-9a-f-]+\/approve$/, async (route) => {
      await route.fulfill({
        status: 409,
        contentType: 'application/json',
        body: JSON.stringify({ message: 'SHA-256 mismatch: approval digest does not match the staged digest.' }),
      })
    })

    await page.getByTestId(`remediation-row-${E2E_RUN_PENDING_ID}`).click()
    const sheet = page.getByRole('dialog')
    await sheet.getByTestId('approve-run-button').click()
    await page.getByTestId('confirm-approve-button').click()

    await expect(page.getByTestId('approve-dialog-error')).toContainText('Conflict (409)')
    await expect(page.getByTestId('approve-dialog-error')).toContainText('SHA-256 mismatch')
  })

  test('cancels a run with a reason and shows it on the run', async ({ page }) => {
    await openRemediationsTab(page)

    await page.getByTestId(`remediation-row-${E2E_RUN_PENDING_ID}`).click()
    const sheet = page.getByRole('dialog')
    await sheet.getByTestId('cancel-run-button').click()

    await page.getByTestId('cancel-reason-input').fill('maintenance window closed')
    await page.getByTestId('confirm-cancel-button').click()

    await expect(sheet.getByText('Cancelled')).toBeVisible({ timeout: 10_000 })
    await expect(sheet.getByText('maintenance window closed')).toBeVisible()
  })

  test('stages a retry child run targeting only failed hosts', async ({ page }) => {
    await openRemediationsTab(page)

    // Retry is offered on terminal runs with retryable hosts.
    await page.getByTestId(`remediation-row-${E2E_RUN_COMPLETED_ID}`).click()
    const sheet = page.getByRole('dialog')

    const retryButton = sheet.getByTestId('retry-failed-button')
    await expect(retryButton).toBeVisible()
    await retryButton.click()

    // The confirmation dialog lists the single retryable (Failed) host
    // (scoped: the sheet's host row also contains the hostname).
    const retryConfirmButton = page.getByTestId('confirm-retry-button')
    const retryDialog = page.locator('[role="dialog"]').filter({ has: retryConfirmButton })
    await expect(retryDialog.getByText('linux-failed-2')).toBeVisible()
    await retryConfirmButton.click()

    // The child run opens as PendingApproval with a parent link.
    await expect(sheet.getByTestId('detail-title')).toContainText('(retry)', { timeout: 10_000 })
    await expect(sheet.getByText('PendingApproval')).toBeVisible()
  })

  test('renders host previews with truncation banner and full-log links', async ({ page }) => {
    await openRemediationsTab(page)

    await page.getByTestId(`remediation-row-${E2E_RUN_RUNNING_ID}`).click()
    const sheet = page.getByRole('dialog')

    // Expand the still-running host with a truncated 1 MiB stdout: the preview
    // shows the truncation banner, but no archive link yet (upload pending).
    await sheet.getByTestId('host-row-88888888-8888-8888-8888-888888888888').click()

    await expect(sheet.getByTestId('truncation-banner')).toContainText('1.0 MiB total')
    await expect(sheet.getByTestId('view-full-log-88888888-8888-8888-8888-888888888888')).toHaveCount(0)

    // The succeeded host is archived: full-log view + .log.gz download available,
    // plus its post-scan badge.
    await sheet.getByTestId('host-row-66666666-6666-6666-6666-666666666666').click()
    await expect(sheet.getByTestId('view-full-log-66666666-6666-6666-6666-666666666666')).toBeVisible()
    await expect(sheet.getByTestId('download-log-66666666-6666-6666-6666-666666666666')).toBeVisible()
    await expect(sheet.getByText('post-scan', { exact: true })).toBeVisible()
  })

  test('views the full log through the authenticated client', async ({ page }) => {
    await openRemediationsTab(page)

    await page.getByTestId(`remediation-row-${E2E_RUN_RUNNING_ID}`).click()
    const sheet = page.getByRole('dialog')

    // Expand the archived (succeeded) host and open the full-log viewer.
    await sheet.getByTestId('host-row-66666666-6666-6666-6666-666666666666').click()
    await sheet.getByTestId('view-full-log-66666666-6666-6666-6666-666666666666').click()

    // The viewer fetches through the authenticated API client (not a raw
    // navigation) and renders the decompressed archive content.
    await expect(page.getByTestId('full-log-content')).toContainText('full log content (decompressed)')
  })

  test('downloads the gzipped full log archive', async ({ page }) => {
    await openRemediationsTab(page)

    await page.getByTestId(`remediation-row-${E2E_RUN_RUNNING_ID}`).click()
    const sheet = page.getByRole('dialog')
    await sheet.getByTestId('host-row-66666666-6666-6666-6666-666666666666').click()

    const downloadPromise = page.waitForEvent('download')
    await sheet.getByTestId('download-log-66666666-6666-6666-6666-666666666666').click()
    const download = await downloadPromise
    expect(download.suggestedFilename()).toBe('win-tita-01-stdout.log.gz')
  })

  test('deep-links directly into the Remediations tab with a run open', async ({ page }) => {
    await page.goto(`/?tab=security&securityTab=remediations&runId=${E2E_RUN_RUNNING_ID}`)

    await expect(page.getByTestId('remediations-panel')).toBeVisible()
    const sheet = page.getByRole('dialog')
    await expect(sheet).toBeVisible()
    await expect(sheet.getByTestId('detail-title')).toContainText('Windows hardening')
    await expect(sheet.getByTestId('detail-sha-full')).toContainText('d'.repeat(64))
  })
})