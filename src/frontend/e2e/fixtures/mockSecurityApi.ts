import type { Page } from '@playwright/test'
import type {
  SecurityFindingDto,
  SecurityScanRunDto,
  SecuritySummaryDto,
} from '../../src/api/security'

/**
 * Client-side mirror of the API's exclude pattern prefix rule (used by the
 * stateful PUT/PATCH mocks to reject invalid patterns with 400). Blank lines
 * are dropped by the editors before sending, so they never reach validation.
 */
function isValidExcludePattern(pattern: string): boolean {
  const normalized = pattern.trim().replace(/\\/g, '/')
  if (normalized.length === 0) return true // blanks are dropped, not rejected
  return (
    normalized.startsWith('./') || normalized.startsWith('*/') || normalized.startsWith('**/')
  )
}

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
  kevCount: 1,
  internetFacingCount: 0,
  misconfigCount: 0,
  suppressedCount: 0,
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
  cvssSource: 'nvd',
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
  findingType: 'vulnerability',
  isKev: true,
  kevDueDate: '2027-01-15T00:00:00Z',
  epssScore: 0.94,
  epssPercentile: 0.99,
  riskScore: 97,
  enrichedAt: '2026-12-27T00:00:00Z',
  isInternetFacing: false,
  exposedHostnames: null,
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

export const MOCK_HOST_SBOM = {
  hostId: '11111111-1111-1111-1111-111111111111',
  hostname: 'k8s-control-01',
  friendlyName: 'k8s-control-01',
  sbomScanEnabled: true,
  syftVersion: '1.4.1',
  hasSbom: true,
  packageCount: 640,
  compressedBytes: 180224,
  uncompressedBytes: 912345,
  uploadedAt: new Date(Date.now() - 1800_000).toISOString(),
  lastScannedAt: new Date(Date.now() - 1500_000).toISOString(),
  sha256: 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855',
  lastCollectAttemptAt: new Date(Date.now() - 1800_000).toISOString(),
  lastCollectStatus: 'Succeeded',
  lastCollectError: null,
  // Custom per-host excludes configured by the operator (badge + editor e2e).
  sbomExcludePatterns: ['./data/custom/**'],
}

/** Host whose most recent SBOM collection attempt failed (diagnostics visible in UI). */
export const MOCK_HOST_SBOM_FAILED = {
  hostId: '22222222-2222-2222-2222-222222222222',
  hostname: 'edge-proxy-02',
  friendlyName: 'edge-proxy-02',
  sbomScanEnabled: true,
  syftVersion: null,
  hasSbom: false,
  packageCount: 0,
  compressedBytes: 0,
  uncompressedBytes: 0,
  uploadedAt: null,
  lastScannedAt: null,
  sha256: null,
  lastCollectAttemptAt: new Date(Date.now() - 120_000).toISOString(),
  lastCollectStatus: 'Failed',
  lastCollectError: 'syft is not installed or not on PATH; install syft or disable SBOM scanning',
}

/** Host with an SBOM collection currently in flight (Collecting badge + disabled button). */
export const MOCK_HOST_SBOM_COLLECTING = {
  hostId: '33333333-3333-3333-3333-333333333333',
  hostname: 'kube-host-07',
  friendlyName: 'kube-host-07',
  sbomScanEnabled: true,
  syftVersion: null,
  hasSbom: false,
  packageCount: 0,
  compressedBytes: 0,
  uncompressedBytes: 0,
  uploadedAt: null,
  lastScannedAt: null,
  sha256: null,
  lastCollectAttemptAt: new Date(Date.now() - 15_000).toISOString(),
  lastCollectStatus: 'Collecting',
  lastCollectError: null,
}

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

  // Stateful security-audit settings: GET returns the current state; PUT
  // persists sbomExtraExcludes and rejects invalid patterns with 400 (mirrors
  // the API's SbomExcludePatternValidator).
  const securitySettingsState = {
    enabled: true,
    intervalHours: 24,
    notifyCriticalHigh: true,
    minSeverityToReport: 'Low',
    enableSbomScanning: true,
    enableK8sMisconfigScanning: true,
    enableNvdEnrichment: true,
    enableMsrcEnrichment: true,
    autoResurfaceSuppressedOnKev: true,
    sbomScanTimeoutMinutes: 15,
    sbomExtraExcludes: ['./data/global/**'] as string[],
  }

  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/settings$/, async (route) => {
    if (route.request().method() === 'PUT') {
      const body = route.request().postDataJSON() as { sbomExtraExcludes?: string[] } | null
      if (body?.sbomExtraExcludes !== undefined) {
        const invalid = body.sbomExtraExcludes.filter((p) => !isValidExcludePattern(p))
        if (invalid.length > 0) {
          await route.fulfill({
            status: 400,
            contentType: 'application/json',
            body: JSON.stringify({
              message: `Invalid SBOM exclude pattern(s) in global SBOM extra excludes: ${invalid.join(', ')}.`,
            }),
          })
          return
        }
        securitySettingsState.sbomExtraExcludes = body.sbomExtraExcludes
      }
    }
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify(securitySettingsState),
    })
  })

  // --- Trivy Security Scanning Enhancements routes ---

  // Fleet-wide on-demand SBOM collection.
  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/sboms\/collect-all$/, async (route) => {
    await route.fulfill({
      status: 202,
      contentType: 'application/json',
      body: JSON.stringify({
        dispatched: 3,
        skipped: 0,
        skippedHosts: [],
        message: 'SBOM collection dispatched to 3 host(s); 0 skipped.',
      }),
    })
  })

  // On-demand SBOM collection (registered before the generic /sboms list route).
  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/sboms\/[^/?]+\/collect$/, async (route) => {
    await route.fulfill({
      status: 202,
      contentType: 'application/json',
      body: JSON.stringify({ dispatched: true, message: 'SBOM collection dispatched.' }),
    })
  })

  // --- SBOM cancellation routes (stateful: cancelled hosts flip to 'Cancelled'
  // in the subsequent list responses, mirroring the backend convergence). ---
  const cancelledHostIds = new Set<string>()

  // Stateful per-host SBOM settings (scan toggle + custom exclude patterns),
  // seeded from the fixtures: the PATCH route below mutates it and the list
  // route projects it, so badge values follow saves within a session.
  const hostSettings = new Map<
    string,
    { sbomScanEnabled: boolean; sbomExcludePatterns: string[] }
  >()
  const getHostSettings = (hostId: string) => {
    let state = hostSettings.get(hostId)
    if (!state) {
      const seed = [MOCK_HOST_SBOM, MOCK_HOST_SBOM_FAILED, MOCK_HOST_SBOM_COLLECTING].find(
        (h) => h.hostId === hostId
      )
      state = {
        sbomScanEnabled: seed?.sbomScanEnabled ?? true,
        sbomExcludePatterns: [...(seed?.sbomExcludePatterns ?? [])],
      }
      hostSettings.set(hostId, state)
    }
    return state
  }

  const sbomHosts = () =>
    [MOCK_HOST_SBOM, MOCK_HOST_SBOM_FAILED, MOCK_HOST_SBOM_COLLECTING].map((h) => {
      const settings = getHostSettings(h.hostId)
      const cancelled = cancelledHostIds.has(h.hostId)
        ? { lastCollectStatus: 'Cancelled', lastCollectError: null }
        : {}
      return {
        ...h,
        osFamily: h.hostname.includes('win') ? 'windows' : 'linux_ubuntu',
        defaultExcludePatterns: h.hostname.includes('win')
          ? ['./Windows/**', './AgentMesh/**']
          : ['./proc/**', './data/replicas/**'],
        dynamicExcludePatterns: h.hostname.includes('win')
          ? []
          : ['./data/kubelet/plugins/csi/**'],
        hasAuthError:
          h.lastCollectStatus === 'Failed' &&
          (h.lastCollectError?.includes('HTTP 401') ?? false),
        sbomScanEnabled: settings.sbomScanEnabled,
        sbomExcludePatterns: settings.sbomExcludePatterns,
        ...cancelled,
      }
    })

  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/sboms\/cancel-all$/, async (route) => {
    let cancelled = 0
    for (const h of [MOCK_HOST_SBOM, MOCK_HOST_SBOM_FAILED, MOCK_HOST_SBOM_COLLECTING]) {
      if (h.lastCollectStatus === 'Collecting' && !cancelledHostIds.has(h.hostId)) {
        cancelledHostIds.add(h.hostId)
        cancelled++
      }
    }
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({
        cancelled,
        message:
          cancelled > 0
            ? `Cancelled ${cancelled} in-progress SBOM collection(s).`
            : 'No SBOM collections are currently in progress.',
      }),
    })
  })

  await page.route(
    /^https?:\/\/[^/]+\/api\/v1\/security\/sboms\/([^/?]+)\/cancel$/,
    async (route) => {
      const match = route.request().url().match(/\/api\/v1\/security\/sboms\/([^/?]+)\/cancel$/)
      const hostId = match?.[1] ?? ''
      const known = [MOCK_HOST_SBOM, MOCK_HOST_SBOM_FAILED, MOCK_HOST_SBOM_COLLECTING]
        .some((h) => h.hostId === hostId)
      const cancelled = known && !cancelledHostIds.has(hostId)
      if (cancelled) cancelledHostIds.add(hostId)
      const hostname = known
        ? [MOCK_HOST_SBOM, MOCK_HOST_SBOM_FAILED, MOCK_HOST_SBOM_COLLECTING].find(
            (h) => h.hostId === hostId
          )?.hostname ?? hostId
        : hostId
      await route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          cancelled,
          message: cancelled
            ? `SBOM collection cancelled for ${hostname}.`
            : `No SBOM collection is currently in progress for ${hostname}.`,
        }),
      })
    }
  )

  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/sboms\/defaults$/, async (route) => {
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({
        linux: ['./proc/**', './sys/**', './data/replicas/**'],
        windows: ['./Windows/**', './AgentMesh/**', './GitLab-Runner/**', '**/OneDrive/**'],
        dynamicMountsNote:
          'Linux hosts also dynamically exclude virtual, network, overlay, and Kubernetes/Longhorn storage mounts read from /proc/mounts at scan time.',
      }),
    })
  })

  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/sboms(\?.*)?$/, async (route) => {
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({ hosts: sbomHosts() }),
    })
  })

  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/suppression-rules(\?.*)?$/, async (route) => {
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify([]),
    })
  })

  // Stateful per-host SBOM settings: partial-update semantics (omitted fields
  // are preserved; an empty exclude list clears them) and 400 on invalid
  // patterns, mirroring PATCH /api/v1/hosts/{hostId}/sbom-settings.
  await page.route(/^https?:\/\/[^/]+\/api\/v1\/hosts\/[^/?]+\/sbom-settings$/, async (route) => {
    const match = route.request().url().match(/\/api\/v1\/hosts\/([^/?]+)\/sbom-settings$/)
    const hostId = match?.[1] ?? ''
    const body = route.request().postDataJSON() as
      | { sbomScanEnabled?: boolean; sbomExcludePatterns?: string[] }
      | null
    const state = getHostSettings(hostId)

    if (body?.sbomExcludePatterns !== undefined) {
      const invalid = body.sbomExcludePatterns.filter((p) => !isValidExcludePattern(p))
      if (invalid.length > 0) {
        await route.fulfill({
          status: 400,
          contentType: 'application/json',
          body: JSON.stringify({
            message: `Invalid SBOM exclude pattern(s) for this host: ${invalid.join(', ')}.`,
            invalidPatterns: invalid,
          }),
        })
        return
      }
      state.sbomExcludePatterns = body.sbomExcludePatterns
        .map((p) => p.trim())
        .filter((p) => p.length > 0)
    }
    if (body?.sbomScanEnabled !== undefined) {
      state.sbomScanEnabled = body.sbomScanEnabled
    }

    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({
        hostId,
        sbomScanEnabled: state.sbomScanEnabled,
        sbomExcludePatterns: state.sbomExcludePatterns,
      }),
    })
  })
}

