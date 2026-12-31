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

    // In-flight collection shows the Collecting badge and swaps the action to Cancel.
    await expect(
      page.getByTestId('sbom-status-collecting-33333333-3333-3333-3333-333333333333')
    ).toBeVisible()
    await expect(
      page.getByTestId('cancel-sbom-33333333-3333-3333-3333-333333333333')
    ).toBeVisible()
    await expect(
      page.getByTestId('collect-sbom-33333333-3333-3333-3333-333333333333')
    ).toHaveCount(0)
  })

  test('cancels an in-progress SBOM collection and flips the host to Cancelled', async ({ page }) => {
    await page.getByRole('button', { name: /Security Audit/i }).first().click()

    await page.getByTestId('security-tab-sboms').click()
    await expect(page.getByTestId('host-sbom-panel')).toBeVisible()

    // The collecting host shows a Cancel action (not a disabled Collect button).
    const cancelButton = page.getByTestId('cancel-sbom-33333333-3333-3333-3333-333333333333')
    await expect(cancelButton).toBeVisible()
    await cancelButton.click()

    // Notice banner reflects the API message; the row converges to 'Cancelled'.
    await expect(page.getByText('SBOM collection cancelled for kube-host-07.')).toBeVisible()
    await expect(
      page.getByTestId('sbom-status-cancelled-33333333-3333-3333-3333-333333333333')
    ).toBeVisible()
    // Cancel all disappears once no host is Collecting.
    await expect(page.getByTestId('cancel-all-sbom')).toHaveCount(0)
  })

  test('cancels all in-progress SBOM collections from the toolbar', async ({ page }) => {
    await page.getByRole('button', { name: /Security Audit/i }).first().click()

    await page.getByTestId('security-tab-sboms').click()
    await expect(page.getByTestId('host-sbom-panel')).toBeVisible()

    // Cancel all only shows while at least one host is Collecting.
    const cancelAll = page.getByTestId('cancel-all-sbom')
    await expect(cancelAll).toBeVisible()
    await cancelAll.click()

    await expect(page.getByText('Cancelled 1 in-progress SBOM collection(s).')).toBeVisible()
    await expect(
      page.getByTestId('sbom-status-cancelled-33333333-3333-3333-3333-333333333333')
    ).toBeVisible()
    await expect(cancelAll).toHaveCount(0)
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

  test('edits per-host SBOM exclude patterns through the dialog', async ({ page }) => {
    await page.getByRole('button', { name: /Security Audit/i }).first().click()
    await page.getByTestId('security-tab-sboms').click()
    await expect(page.getByTestId('host-sbom-panel')).toBeVisible()

    // The seeded host shows its custom excludes badge.
    const badge = page.getByTestId('sbom-excludes-badge-11111111-1111-1111-1111-111111111111')
    await expect(badge).toContainText('1 exclude')

    await page.getByTestId('edit-sbom-excludes-11111111-1111-1111-1111-111111111111').click()
    const dialog = page.getByRole('dialog')
    await expect(dialog).toBeVisible()

    const textarea = dialog.getByTestId('host-sbom-excludes-textarea')
    await expect(textarea).toHaveValue('./data/custom/**')

    // Expand inherited read-only defaults & dynamic mounts.
    await dialog.getByTestId('toggle-host-inherited-excludes').click()
    await expect(dialog.getByTestId('host-inherited-excludes-panel')).toContainText('./data/replicas/**')
    await expect(dialog.getByTestId('host-inherited-excludes-panel')).toContainText('./data/kubelet/plugins/csi/**')
    await expect(dialog.getByTestId('host-inherited-excludes-panel')).toContainText('./data/global/**')

    await textarea.fill('./data/custom/**\n./sessions/**')
    await dialog.getByTestId('save-host-sbom-excludes').click()

    // Dialog closes, notice displays, and the stateful mock badge follows the save.
    await expect(dialog).toBeHidden()
    await expect(
      page.getByText(/Saved 2 custom exclude pattern\(s\) for k8s-control-01/)
    ).toBeVisible()
    await expect(page.getByTestId('sbom-excludes-badge-11111111-1111-1111-1111-111111111111')).toContainText(
      '2 excludes'
    )
  })

  test('rejects invalid per-host SBOM exclude patterns in the dialog', async ({ page }) => {
    await page.getByRole('button', { name: /Security Audit/i }).first().click()
    await page.getByTestId('security-tab-sboms').click()
    await expect(page.getByTestId('host-sbom-panel')).toBeVisible()

    await page.getByTestId('edit-sbom-excludes-11111111-1111-1111-1111-111111111111').click()
    const dialog = page.getByRole('dialog')
    await expect(dialog).toBeVisible()

    await dialog.getByTestId('host-sbom-excludes-textarea').fill('/abs/path/**')
    await dialog.getByTestId('save-host-sbom-excludes').click()

    // Client-side validation blocks the PATCH: dialog stays open with the error.
    await expect(dialog).toBeVisible()
    await expect(dialog.getByTestId('host-sbom-excludes-error')).toContainText('/abs/path/**')
  })
})

test.describe('Security audit settings (desktop)', () => {
  test.beforeEach(async ({ page }) => {
    await setupMockApi(page)
    await mockSecurityApi(page)
    await page.goto('/?tab=settings&settingsTab=security')
  })

  test('saves global extra SBOM exclude patterns', async ({ page }) => {
    const textarea = page.getByTestId('input-sbom-extra-excludes')
    await expect(textarea).toBeVisible()
    // Prefilled from the stateful settings mock.
    await expect(textarea).toHaveValue('./data/global/**')

    await textarea.fill('./data/global/**\n./data/custom/**')
    await page.getByRole('button', { name: /Save Settings/i }).click()

    await expect(page.getByTestId('security-settings-notice')).toHaveText(
      'Security audit settings saved.'
    )
  })

  test('blocks invalid global extra SBOM exclude patterns', async ({ page }) => {
    const textarea = page.getByTestId('input-sbom-extra-excludes')
    await expect(textarea).toBeVisible()

    await textarea.fill('/abs/path/**')
    await page.getByRole('button', { name: /Save Settings/i }).click()

    await expect(page.getByTestId('security-settings-notice')).toContainText(
      'Invalid SBOM exclude pattern(s)'
    )
  })

  test('expands built-in Linux and Windows default SBOM excludes', async ({ page }) => {
    await page.getByTestId('toggle-builtin-sbom-excludes').click()
    const panel = page.getByTestId('builtin-sbom-excludes-panel')
    await expect(panel).toBeVisible()
    await expect(panel.getByTestId('builtin-sbom-excludes-linux')).toContainText('./data/replicas/**')
    await expect(panel.getByTestId('builtin-sbom-excludes-windows')).toContainText('./AgentMesh/**')
  })
})