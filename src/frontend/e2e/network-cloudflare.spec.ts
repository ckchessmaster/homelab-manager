import { test, expect } from '@playwright/test'
import { setupMockApi } from './fixtures/mockApi'

const patchBodies: Record<string, unknown>[] = []

test.describe('Network & Cloudflare Section', () => {
  test.beforeEach(async ({ page }) => {
    patchBodies.length = 0
    await setupMockApi(page)
    await page.route('**/api/storage/status', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({ provider: 'Npgsql.EntityFrameworkCore.PostgreSQL', hostCount: 0 }),
      })
    )
    await page.route('**/api/v1/network/overview', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          cloudflare: {
            layer: 'Cloudflare Edge',
            status: 'ok',
            headline: '1 Zone(s) · 2 DNS Records',
            metrics: { Zones: '1', Proxied: '1', 'DNS-only': '1', 'Drift Findings': '1' },
          },
          opnsense: {
            layer: 'OPNsense Firewall',
            status: 'ok',
            headline: 'WAN 203.0.113.10',
            metrics: { Instances: '1', 'Filter Rules': 'ok', 'NAT / DNAT': 'unsupported', WireGuard: 'ok' },
          },
          clusterAndUniFi: {
            layer: 'UniFi & Kubernetes',
            status: 'ok',
            headline: '1 K8s Cluster(s) · 1 UniFi Controller(s)',
            metrics: { 'K8s Clusters': '1', Ingresses: 'ok', 'UniFi Controllers': '1', 'UniFi Devices': '2' },
          },
          driftAudit: {
            generatedAt: '2026-12-26T12:00:00Z',
            detectedWanIp: '203.0.113.10',
            sourceStatuses: {
              cloudflare: { status: 'ok' },
              opnsenseWan: { status: 'ok' },
              opnsenseFilterRules: { status: 'ok' },
              opnsenseNat: { status: 'unsupported' },
              opnsenseWireGuard: { status: 'ok' },
              kubernetes: { status: 'ok' },
            },
            findings: [
              {
                id: 'f1',
                zoneId: 'zone-1',
                zoneName: 'example.com',
                category: 'proxy_warning',
                severity: 'critical',
                hostname: 'vpn.example.com',
                recordType: 'A',
                currentTarget: '203.0.113.10',
                expectedTarget: 'DNS-only (grey cloud)',
                proxied: true,
                evidence: 'VPN hostname proxied.',
                recommendation: 'Switch to DNS-only.',
              },
            ],
          },
        }),
      })
    )
    await page.route('**/api/v1/network/cloudflare/config', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          hasApiToken: true,
          apiTokenMasked: '••••••••',
          syncIntervalMinutes: 60,
          tokenScopes: [],
        }),
      })
    )
    await page.route('**/api/v1/network/cloudflare/zones', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify([
          {
            id: 'z-db-1',
            zoneId: 'zone-1',
            name: 'example.com',
            status: 'active',
            enabled: true,
            expectedTargetIps: [],
            expectedExposureOverrides: { 'ha.example.com': 'internal_only' },
            sslMode: 'strict',
            recordCount: 2,
            proxiedCount: 1,
          },
        ]),
      })
    )
    await page.route('**/api/v1/network/cloudflare/zones/zone-1', async (route) => {
      patchBodies.push(route.request().postDataJSON())
      await route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          id: 'z-db-1',
          zoneId: 'zone-1',
          name: 'example.com',
          status: 'active',
          enabled: true,
          expectedTargetIps: [],
          expectedExposureOverrides: {
            'ha.example.com': 'internal_only',
            ...(route.request().postDataJSON()?.expectedExposureOverrides ?? {}),
          },
          sslMode: 'strict',
          recordCount: 2,
          proxiedCount: 1,
        }),
      })
    })
    await page.route('**/api/v1/network/cloudflare/zones/zone-1/status', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          zoneId: 'zone-1',
          name: 'example.com',
          status: 'active',
          enabled: true,
          sslMode: 'strict',
          certDaysRemaining: 60,
          edgeMetrics: { sourceStatus: 'ok', requests24h: 450, cacheHitPercent: 72 },
          totalRecords: 2,
          proxiedRecords: 1,
          dnsOnlyRecords: 1,
        }),
      })
    )
    await page.route('**/api/v1/network/cloudflare/zones/zone-1/records*', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify([
          {
            id: 'r1',
            name: 'app.example.com',
            type: 'A',
            content: '203.0.113.10',
            ttl: 1,
            proxied: true,
            proxiable: true,
          },
          {
            id: 'r2',
            name: 'vpn.example.com',
            type: 'A',
            content: '203.0.113.10',
            ttl: 300,
            proxied: false,
            proxiable: true,
          },
        ]),
      })
    )
  })

  test('renders Network Overview traffic path and Cloudflare DNS records', async ({ page }) => {
    await page.goto('/?tab=network')
    await expect(page.getByText('Cloudflare Edge', { exact: true })).toBeVisible()
    await expect(page.getByText('OPNsense Firewall', { exact: true })).toBeVisible()
    await expect(page.getByText('UniFi & Kubernetes', { exact: true })).toBeVisible()
    await expect(page.getByText('NAT / DNAT: unsupported')).toBeVisible()

    await page.getByRole('button', { name: 'Cloudflare' }).click()
    await expect(page.getByText('app.example.com').first()).toBeVisible()
    await expect(page.getByRole('button', { name: 'Sync Now' })).toBeVisible()
    await expect(page.getByRole('button', { name: 'Add Record' })).toBeVisible()
    await expect(page.getByRole('button', { name: 'Purge Cache' })).toBeVisible()
  })

  test('drift audit triage: no Orphaned chip, View DNS, Ignore, and Classify flows', async ({ page }) => {
    await page.goto('/?tab=network')
    await expect(page.getByText('Cloudflare Edge', { exact: true })).toBeVisible()

    // Orphaned chip must no longer exist; misconfig-only categories remain.
    await expect(page.locator('button:has-text("Orphaned")')).toHaveCount(0)
    await expect(page.getByRole('button', { name: 'Target Mismatch (0)' })).toBeVisible()
    await expect(page.getByRole('button', { name: 'Proxy Warning (1)' })).toBeVisible()

    // View DNS jumps to the Cloudflare DNS view filtered by the finding hostname.
    await page.locator('button[aria-label="View DNS for vpn.example.com"]:visible').click()
    await expect(page.getByPlaceholder('Search DNS name, content, or comment...')).toHaveValue('vpn.example.com')
    await expect(page.getByText('app.example.com')).toHaveCount(0)
    await expect(page.getByText('vpn.example.com').first()).toBeVisible()

    // Back to Overview for the triage mutations.
    await page.getByRole('button', { name: 'Overview' }).click()
    await expect(page.getByText('Cloudflare Edge', { exact: true })).toBeVisible()

    // Ignore sends a merge-safe PATCH (existing overrides preserved, enabled/expectedTargetIps omitted).
    await page.locator('button[aria-label="Ignore vpn.example.com"]:visible').click()
    await expect(page.getByRole('status')).toContainText('Ignoring vpn.example.com')
    await expect.poll(() => patchBodies.length).toBe(1)
    expect(patchBodies[0]).toEqual({
      expectedExposureOverrides: {
        'ha.example.com': 'internal_only',
        'vpn.example.com': 'ignored',
      },
    })

    // Classify opens the dialog and saves a new mode.
    await page.locator('button[aria-label="Classify vpn.example.com"]:visible').click()
    const dialog = page.getByRole('dialog')
    await expect(dialog).toContainText('Classify Finding')
    await dialog.getByLabel('Exposure Classification').selectOption('external')
    await dialog.getByRole('button', { name: 'Save Classification' }).click()
    await expect(dialog).toHaveCount(0)
    await expect(page.getByRole('status')).toContainText('Classified vpn.example.com as "external"')
    await expect.poll(() => patchBodies.length).toBe(2)
    expect(patchBodies[1]).toEqual({
      expectedExposureOverrides: {
        'ha.example.com': 'internal_only',
        'vpn.example.com': 'external',
      },
    })
  })

  test('exposes Integrations tab in Settings', async ({ page }) => {
    await page.goto('/?tab=settings&settingsTab=integrations')
    await expect(page.getByRole('button', { name: 'Proxmox VE' })).toBeVisible()
    await expect(page.getByRole('button', { name: 'Kubernetes' })).toBeVisible()
    await expect(page.getByRole('button', { name: 'BMC / iDRAC' })).toBeVisible()
  })
})
