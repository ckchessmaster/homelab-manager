import { test, expect } from '@playwright/test'

test.describe('Network & Cloudflare Section', () => {
  test.beforeEach(async ({ page }) => {
    await page.route('**/api/v1/auth/config', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          authMode: 'api_key',
          podExecRequireAdmin: false,
          oidc: { enabled: false },
        }),
      })
    )
    await page.route('**/api/v1/hosts', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: '[]' })
    )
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
            expectedExposureOverrides: {},
            sslMode: 'strict',
            recordCount: 2,
            proxiedCount: 1,
          },
        ]),
      })
    )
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
    await expect(page.getByText('Cloudflare Edge')).toBeVisible()
    await expect(page.getByText('OPNsense Firewall')).toBeVisible()
    await expect(page.getByText('UniFi & Kubernetes')).toBeVisible()
    await expect(page.getByText('NAT / DNAT: unsupported')).toBeVisible()

    await page.getByRole('button', { name: 'Cloudflare' }).click()
    await expect(page.getByText('app.example.com').first()).toBeVisible()
    await expect(page.getByRole('button', { name: 'Sync Now' })).toBeVisible()
    await expect(page.getByRole('button', { name: 'Add Record' })).toBeVisible()
    await expect(page.getByRole('button', { name: 'Purge Cache' })).toBeVisible()
  })

  test('exposes Integrations tab in Settings', async ({ page }) => {
    await page.goto('/?tab=settings&settingsTab=integrations')
    await expect(page.getByRole('button', { name: 'Proxmox VE' })).toBeVisible()
    await expect(page.getByRole('button', { name: 'Kubernetes' })).toBeVisible()
    await expect(page.getByRole('button', { name: 'BMC / iDRAC' })).toBeVisible()
  })
})
