import { test, expect } from '@playwright/test'
import {
  setupMockApi,
  INITIAL_MOCK_HOSTS,
  MOCK_STOPPED_PROXMOX_VM,
  MOCK_RUNNING_PROXMOX_LXC,
} from './fixtures/mockApi'

test.describe('Hosts Mobile — Proxmox Guest Power Management', () => {
  test.beforeEach(async ({ page, isMobile }) => {
    if (!isMobile) {
      test.skip()
    }
    await setupMockApi(page, {
      hosts: [...INITIAL_MOCK_HOSTS, MOCK_STOPPED_PROXMOX_VM, MOCK_RUNNING_PROXMOX_LXC],
    })
    await page.goto('/')
  })

  test('starts a stopped Proxmox VM from the mobile card list', async ({ page }) => {
    const cards = page.getByTestId('host-mobile-cards')
    await expect(cards).toBeVisible()

    // 1. The stopped guest card shows the semantic "Stopped" badge (no vitals needed).
    await expect(cards.getByText('Stopped')).toBeVisible()

    // 2. Prominent power-on button (>=44px touch target) is rendered for the offline guest.
    const startButton = page.getByTestId(`start-proxmox-${MOCK_STOPPED_PROXMOX_VM.id}`)
    await expect(startButton).toBeVisible()
    await expect(startButton).toContainText('Start VM')

    // 3. Tap -> confirmation modal with target guest details and warning copy.
    await startButton.click()
    await expect(page.getByText('Confirm Proxmox Power Action')).toBeVisible()
    await expect(page.getByText('QEMU VM')).toBeVisible()
    await expect(page.getByText('Power On Guest')).toBeVisible()

    // 4. Confirm -> 202 Accepted -> task banner polls until the UPID completes.
    await page.getByTestId('confirm-proxmox-power-submit').click()
    await expect(page.getByText('Confirm Proxmox Power Action')).not.toBeVisible()

    const banner = page.getByTestId('proxmox-task-banner')
    await expect(banner).toBeVisible()
    await expect(banner).toContainText('lab-worker-offline started successfully', { timeout: 15_000 })

    // 5. Inventory refetch reflects the running guest — the Stopped badge clears.
    await expect(cards.getByText('Stopped')).toBeHidden({ timeout: 15_000 })
  })

  test('exposes Proxmox power actions in the mobile kebab menu but no hard reset for LXC', async ({ page }) => {
    const cards = page.getByTestId('host-mobile-cards')
    await expect(cards).toBeVisible()

    // QEMU guest kebab menu offers the full power action set including Hard Reset.
    await page.getByRole('button', { name: 'Actions for lab-worker-offline' }).click()
    await expect(page.getByRole('menuitem', { name: /Start Guest/i })).toBeVisible()
    await expect(page.getByRole('menuitem', { name: /Graceful Shutdown/i })).toBeVisible()
    await expect(page.getByRole('menuitem', { name: /Graceful Reboot/i })).toBeVisible()
    await expect(page.getByRole('menuitem', { name: /Force Stop/i })).toBeVisible()
    await expect(page.getByRole('menuitem', { name: /Hard Reset \(QEMU\)/i })).toBeVisible()
    await page.keyboard.press('Escape')

    // LXC container kebab menu hides Hard Reset (Proxmox VE does not support status/reset on LXC).
    await page.getByRole('button', { name: 'Actions for pihole-dns' }).click()
    await expect(page.getByRole('menuitem', { name: /Start Guest/i })).toBeVisible()
    await expect(page.getByRole('menuitem', { name: /Hard Reset \(QEMU\)/i })).not.toBeVisible()
  })
})