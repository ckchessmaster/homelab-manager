import type { Page } from '@playwright/test'
import type {
  SecurityFindingDto,
  SecurityScanRunDto,
  SecuritySummaryDto,
} from '../../src/api/security'

export const MOCK_SECURITY_SUMMARY: SecuritySummaryDto = {
  criticalCount: 1,
  highCount: 2,
  mediumCount: 3,
  lowCount: 1,
  unknownCount: 0,
  totalOpen: 7,
  newSinceLastScan: 2,
  affectedAssets: 3,
  fixAvailableCount: 4,
  lastScan: {
    id: 'scan-e2e-1',
    startedAt: new Date(Date.now() - 3600_000).toISOString(),
    completedAt: new Date(Date.now() - 3000_000).toISOString(),
    status: 'Completed',
    triggeredBy: 'Scheduled',
    scope: 'all',
    hostsScanned: 3,
    workloadsScanned: 8,
    appliancesScanned: 2,
    findingsNew: 2,
    findingsTotal: 7,
    durationSeconds: 51,
    error: null,
  },
}

export const MOCK_SECURITY_FINDING_CRITICAL: SecurityFindingDto = {
  id: 'e2e-finding-1',
  scanRunId: 'scan-e2e-1',
  assetType: 'host',
  assetId: '11111111-1111-1111-1111-111111111111',
  assetName: 'k8s-control-01',
  severity: 'Critical',
  cvssScore: 9.8,
  cveId: 'CVE-2026-50001',
  advisoryId: null,
  title: 'OpenSSL remote code execution vulnerability',
  packageName: 'openssl',
  installedVersion: '3.0.0-1',
  fixedVersion: '3.0.2-1',
  fixAvailable: true,
  status: 'Open',
  source: 'agent_native',
  firstDetectedAt: '2026-12-01T00:00:00Z',
  lastSeenAt: '2026-12-17T00:00:00Z',
  resolvedAt: null,
  isNew: true,
}

export const MOCK_SECURITY_FINDING_HIGH: SecurityFindingDto = {
  ...MOCK_SECURITY_FINDING_CRITICAL,
  id: 'e2e-finding-2',
  severity: 'High',
  cvssScore: 7.5,
  cveId: 'CVE-2026-50002',
  title: 'libcurl authentication bypass',
  packageName: 'libcurl4',
  installedVersion: '7.88.1',
  fixedVersion: null,
  fixAvailable: false,
  assetType: 'workload',
  assetId: 'cluster-a/default/nginx',
  assetName: 'nginx',
  isNew: false,
}

export const MOCK_SECURITY_SCAN_RUN: SecurityScanRunDto = MOCK_SECURITY_SUMMARY.lastScan!

/**
 * Registers Playwright route mocks for the Security Audit Engine REST API.
 * Must be called AFTER setupMockApi so these routes take precedence over the
 * generic /api/ catch-all.
 */
export async function mockSecurityApi(page: Page) {
  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/summary/, async (route) => {
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify(MOCK_SECURITY_SUMMARY),
    })
  })

  // Finding detail (PATCH status updates) — registered before the list route
  // so the more specific pattern is not shadowed.
  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/findings\/[^/?]+(\?.*)?$/, async (route) => {
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({ ...MOCK_SECURITY_FINDING_CRITICAL, status: 'Resolved' }),
    })
  })

  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/findings(\?.*)?$/, async (route) => {
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({
        items: [MOCK_SECURITY_FINDING_CRITICAL, MOCK_SECURITY_FINDING_HIGH],
        totalCount: 2,
        page: 1,
        pageSize: 25,
      }),
    })
  })

  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/asset-summaries(\?.*)?$/, async (route) => {
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({
        assets: [
          {
            assetType: 'host',
            assetId: '11111111-1111-1111-1111-111111111111',
            assetName: 'k8s-control-01',
            criticalCount: 1,
            highCount: 0,
            mediumCount: 0,
            lowCount: 0,
            totalOpen: 1,
            fixAvailableCount: 1,
            lastScanAt: MOCK_SECURITY_SUMMARY.lastScan?.completedAt ?? null,
          },
        ],
      }),
    })
  })

  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/scans/, async (route) => {
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify([MOCK_SECURITY_SCAN_RUN]),
    })
  })

  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/scan$/, async (route) => {
    await route.fulfill({
      status: 202,
      contentType: 'application/json',
      body: JSON.stringify({ run: MOCK_SECURITY_SCAN_RUN, message: 'Scan dispatched' }),
    })
  })

  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/settings$/, async (route) => {
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({
        enabled: true,
        intervalHours: 24,
        notifyCriticalHigh: true,
        minSeverityToReport: 'Low',
      }),
    })
  })
}

