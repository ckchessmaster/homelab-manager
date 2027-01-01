import { test, expect } from '@playwright/test'
import { setupMockApi } from './fixtures/mockApi'
import { mockSecurityApi } from './fixtures/mockSecurityApi'
import {
  mockRemediationsApi,
  E2E_RUN_PENDING_ID,
  E2E_RUN_RUNNING_ID,
} from './fixtures/mockRemediationsApi'

// Mobile projects (Pixel 7 / iPhone 14) match *mobile*.spec.ts — this spec
// verifies the <768px card layout, touch ergonomics, and the deep-linked
// Remediations tab on mobile viewports.
test.describe('Remediations (mobile)', () => {
  test.beforeEach(async ({ page }) => {
    await setupMockApi(page)
    await mockSecurityApi(page)
    await mockRemediationsApi(page)
  })

  test('deep-link shows mobile run cards and opens the detail sheet', async ({ page }) => {
    await page.goto(`/?tab=security&securityTab=remediations`)

    await expect(page.getByTestId('remediations-panel')).toBeVisible()
    await expect(page.getByTestId('remediations-cards')).toBeVisible()

    // Compact cards replace the desktop table on mobile.
    await expect(page.getByTestId(`remediation-card-${E2E_RUN_PENDING_ID}`)).toBeVisible()
    await expect(page.getByTestId(`remediation-card-${E2E_RUN_RUNNING_ID}`)).toBeVisible()
    await expect(page.getByTestId(`remediation-row-${E2E_RUN_PENDING_ID}`)).toHaveCount(0)

    // Tap a card → detail sheet.
    await page.getByTestId(`remediation-card-${E2E_RUN_PENDING_ID}`).click()

    const sheet = page.getByRole('dialog')
    await expect(sheet).toBeVisible()
    await expect(sheet.getByTestId('detail-script-body')).toContainText('apt-get install -y openssl')

    // Approve action is reachable with a >=44px touch target.
    const approveButton = sheet.getByTestId('approve-run-button')
    await expect(approveButton).toBeVisible()
    const box = await approveButton.boundingBox()
    expect(box).not.toBeNull()
    expect(box!.height).toBeGreaterThanOrEqual(44)
  })

  test('cancel dialog works on mobile with safe-area spacing', async ({ page }) => {
    await page.goto(`/?tab=security&securityTab=remediations&runId=${E2E_RUN_RUNNING_ID}`)

    const sheet = page.getByRole('dialog')
    await expect(sheet).toBeVisible()

    await sheet.getByTestId('cancel-run-button').click()
    await expect(page.getByTestId('cancel-reason-input')).toBeVisible()

    const confirmButton = page.getByTestId('confirm-cancel-button')
    const box = await confirmButton.boundingBox()
    expect(box).not.toBeNull()
    expect(box!.height).toBeGreaterThanOrEqual(44)
  })
})