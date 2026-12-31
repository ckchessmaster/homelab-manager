import { render, screen, fireEvent, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AuthContext } from '../auth/AuthContext'
import type { AuthState } from '../auth/AuthTypes'
import { HostSbomStatusPanel } from './HostSbomStatusPanel'
import * as securityApi from '../../api/security'
import * as hostsApi from '../../api/hosts'
import type { HostSbomStatusDto } from '../../api/security'

vi.mock('../../api/security', async () => {
  const actual = await vi.importActual<typeof import('../../api/security')>('../../api/security')
  return {
    ...actual,
    fetchHostSboms: vi.fn(),
    fetchSbomDefaultExcludes: vi.fn(),
    fetchHostSbomChunks: vi.fn(),
    collectHostSbom: vi.fn(),
    collectAllHostSboms: vi.fn(),
    cancelHostSbom: vi.fn(),
    cancelAllHostSboms: vi.fn(),
    updateHostSbomSettings: vi.fn(),
    fetchHostOsInventory: vi.fn(),
    collectHostOsInventory: vi.fn(),
    fetchSecurityAuditSettings: vi.fn(),
  }
})

vi.mock('../../api/hosts', async () => {
  const actual = await vi.importActual<typeof import('../../api/hosts')>('../../api/hosts')
  return {
    ...actual,
    fetchHostAuthHealth: vi.fn(),
  }
})

const HEALTH: import('../../api/hosts').HostAuthHealthDetailDto = {
  hostId: 'host-1',
  hostname: 'kube-host-01',
  friendlyName: 'kube-host-01',
  wsAuthMode: 'HostToken',
  httpAuthMode: 'Rejected',
  authMismatchDetected: true,
  tokenPrefix: 'cp_ht_abc',
  tokenIssuedAt: new Date(Date.now() - 86400_000).toISOString(),
  tokenRevokedAt: null,
  lastHttpUploadStatus: 401,
  lastHttpUploadAt: new Date(Date.now() - 3600_000).toISOString(),
  lastHttpUploadError: 'HTTP 401: token revoked',
  defenderTempExclusionStatus: 'NotApplicable',
  remediation: 'Rotate the agent token or re-adopt the host.',
}

function createMockAuth(roles: AuthState['roles'] = ['Admin']): AuthState {
  return {
    authMode: 'oidc',
    isAuthenticated: true,
    isLoading: false,
    isBypass: true,
    user: {
      id: 'user-1',
      name: 'Test Admin',
      email: 'admin@example.com',
      roles,
    },
    token: 'jwt-token',
    roles,
    activeRole: roles[0] ?? 'Viewer',
    login: vi.fn(),
    logout: vi.fn(),
    hasRole: (role) => roles.includes(role) || roles.includes('Admin'),
    isAdmin: roles.includes('Admin'),
    isOperator: roles.includes('Admin') || roles.includes('Operator'),
    isViewer: true,
  }
}

function renderPanel(roles: AuthState['roles'] = ['Admin']) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  })
  return render(
    <QueryClientProvider client={queryClient}>
      <AuthContext.Provider value={createMockAuth(roles)}>
        <HostSbomStatusPanel />
      </AuthContext.Provider>
    </QueryClientProvider>
  )
}

const HOST_BASE: HostSbomStatusDto = {
  hostId: 'host-1',
  hostname: 'kube-host-01',
  friendlyName: 'kube-host-01',
  sbomScanEnabled: true,
  syftVersion: '1.58.0',
  hasSbom: true,
  packageCount: 812,
  compressedBytes: 204800,
  uncompressedBytes: 1048576,
  uploadedAt: new Date().toISOString(),
  lastScannedAt: new Date().toISOString(),
  sha256: 'abc',
  lastCollectStatus: 'Succeeded',
  lastCollectError: null,
}

async function waitForHostRows() {
  await screen.findAllByTestId('sbom-host-row')
}

describe('HostSbomStatusPanel', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({ hosts: [{ ...HOST_BASE }] })
    vi.mocked(securityApi.fetchSbomDefaultExcludes).mockResolvedValue({
      linux: ['./proc/**'],
      windows: ['./Windows/**'],
      dynamicMountsNote: 'Linux hosts also dynamically exclude mounts from /proc/mounts.',
    })
    vi.mocked(securityApi.fetchHostSbomChunks).mockResolvedValue({
      hostId: 'host-1',
      hostname: 'kube-host-01',
      runId: 'run-1',
      overallStatus: 'Completed',
      chunksCompleted: 3,
      chunksFailed: 0,
      chunksTotal: 3,
      defenderTempExclusionStatus: 'NotApplicable',
      chunks: [],
    })
    vi.mocked(securityApi.collectHostSbom).mockResolvedValue({
      dispatched: true,
      message: 'dispatched',
    })
    vi.mocked(securityApi.collectAllHostSboms).mockResolvedValue({
      dispatched: 0,
      skipped: 0,
      skippedHosts: [],
      message: 'No agent-managed hosts found for SBOM collection.',
    })
    vi.mocked(securityApi.cancelHostSbom).mockResolvedValue({
      cancelled: true,
      message: 'cancelled',
    })
    vi.mocked(securityApi.cancelAllHostSboms).mockResolvedValue({
      cancelled: 0,
      message: 'nothing to cancel',
    })
    vi.mocked(securityApi.updateHostSbomSettings).mockResolvedValue({
      hostId: 'host-1',
      sbomScanEnabled: true,
    })
    vi.mocked(securityApi.fetchHostOsInventory).mockResolvedValue({
      hostId: 'host-1',
      hostname: 'kube-host-01',
      lastInventoryAt: new Date().toISOString(),
      sources: ['dpkg', 'apt'],
      packageCount: 2,
      osDistro: 'ubuntu',
      osVersion: '24.04',
      isStale: false,
      warnings: [],
      items: [
        {
          name: 'openssl',
          version: '3.0.13',
          publisher: 'Ubuntu',
          architecture: 'amd64',
          source: 'dpkg',
          installDate: new Date().toISOString(),
        },
        {
          name: 'curl',
          version: '8.5.0',
          publisher: 'Ubuntu',
          architecture: 'amd64',
          source: 'dpkg',
          installDate: new Date().toISOString(),
        },
      ],
      totalCount: 2,
      page: 1,
      pageSize: 50,
    })
    vi.mocked(securityApi.collectHostOsInventory).mockResolvedValue({
      dispatched: true,
      message: 'OS inventory collection dispatched.',
    })
    vi.mocked(securityApi.fetchSecurityAuditSettings).mockResolvedValue({
      enabled: true,
      intervalHours: 24,
      notifyCriticalHigh: true,
      minSeverityToReport: 'Low',
    })
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue(HEALTH)
  })

  it('renders the amber Partial badge with the chunk rollup when overallStatus is Partial', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          ...HOST_BASE,
          overallStatus: 'Partial',
          chunksCompleted: 2,
          chunksFailed: 1,
          chunksTotal: 3,
        },
      ],
    })

    renderPanel()
    await waitForHostRows()

    const partialBadge = await screen.findByTestId('sbom-status-partial-host-1')
    expect(partialBadge).toHaveTextContent('Partial')
    expect(partialBadge).toHaveAttribute('title', expect.stringContaining('2/3 chunks completed'))
    expect(partialBadge).toHaveAttribute('title', expect.stringContaining('1 failed'))
  })

  it('renders the Auth Mismatch badge and Admin-only Rotate Token action', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          ...HOST_BASE,
          authMismatchDetected: true,
          wsAuthMode: 'HostToken',
          httpAuthMode: 'Rejected',
          lastHttpUploadStatus: 401,
        },
      ],
    })

    renderPanel()
    await waitForHostRows()

    const mismatchBadge = await screen.findByTestId('sbom-auth-mismatch-host-1')
    expect(mismatchBadge).toHaveTextContent('Auth Mismatch (401)')

    const rotateButton = screen.getByTestId('rotate-token-host-1')
    // Desktop renders the trigger as a compact icon button with an aria-label.
    expect(rotateButton).toHaveAttribute('aria-label', expect.stringContaining('Rotate agent token'))

    // Admin opens the rotation dialog: auth health loads and renders.
    fireEvent.click(rotateButton)
    const dialog = await screen.findByRole('dialog')
    await waitFor(() => expect(within(dialog).getByTestId('auth-mismatch-banner')).toBeInTheDocument())
    expect(within(dialog).getByTestId('auth-token-prefix')).toHaveTextContent('cp_ht_abc')
    expect(within(dialog).getByTestId('auth-last-upload')).toHaveTextContent('HTTP 401')
  })

  it('hides the Rotate Token action for Viewer role', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [{ ...HOST_BASE, authMismatchDetected: true, wsAuthMode: 'HostToken', httpAuthMode: 'Rejected' }],
    })

    renderPanel(['Viewer'])
    await waitForHostRows()

    // The badge itself is Viewer-readable...
    expect(await screen.findByTestId('sbom-auth-mismatch-host-1')).toBeInTheDocument()
    // ...but the Admin-only mutation trigger is not.
    expect(screen.queryByTestId('rotate-token-host-1')).not.toBeInTheDocument()
  })

  it('exposes the Admin auth/token action for HEALTHY hosts (no mismatch)', async () => {
    // Review fix: the action must be reachable proactively on hosts WITHOUT an
    // auth mismatch (rotate / revoke / re-adopt), not only when a mismatch is
    // already present.
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [{ ...HOST_BASE, authMismatchDetected: false, wsAuthMode: 'HostToken', httpAuthMode: 'HostToken', lastHttpUploadStatus: 200 }],
    })

    renderPanel()
    await waitForHostRows()

    // No mismatch badge...
    expect(screen.queryByTestId('sbom-auth-mismatch-host-1')).not.toBeInTheDocument()
    // ...but the Admin-only action IS present and opens the dialog.
    const authButton = await screen.findByTestId('rotate-token-host-1')
    expect(authButton).toBeInTheDocument()
    expect(authButton).toHaveAttribute('aria-label', expect.stringContaining('Manage agent auth token'))

    fireEvent.click(authButton)
    await screen.findByRole('dialog')
    await waitFor(() => expect(hostsApi.fetchHostAuthHealth).toHaveBeenCalledWith('host-1'))
  })

  it('keeps the Admin auth/token action hidden for Viewer on healthy hosts', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [{ ...HOST_BASE, authMismatchDetected: false, wsAuthMode: 'HostToken', httpAuthMode: 'HostToken' }],
    })

    renderPanel(['Viewer'])
    await waitForHostRows()

    expect(screen.queryByTestId('rotate-token-host-1')).not.toBeInTheDocument()
  })

  it('renders the Tier 1 inventory summary with View Inventory and Refresh Inventory actions', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          ...HOST_BASE,
          lastOsInventoryAt: new Date(Date.now() - 3600_000).toISOString(),
          osInventoryPackageCount: 640,
        },
      ],
    })

    renderPanel()
    await waitForHostRows()

    const summary = await screen.findByTestId('tier1-inventory-host-1')
    expect(summary).toHaveTextContent('640 pkgs')
    expect(summary).not.toHaveTextContent('Stale')

    // View Inventory opens the drawer with the package table.
    fireEvent.click(screen.getByTestId('view-inventory-host-1'))
    const dialog = await screen.findByRole('dialog')
    expect(await within(dialog).findAllByTestId('inventory-package-row')).toHaveLength(2)
    expect(within(dialog).getByText('openssl')).toBeInTheDocument()
    expect(within(dialog).getByTestId('inventory-source-dpkg')).toBeInTheDocument()

    // Refresh Inventory dispatches the Tier 1 collect endpoint.
    fireEvent.click(within(dialog).getByTestId('inventory-refresh'))
    await waitFor(() => expect(securityApi.collectHostOsInventory).toHaveBeenCalledWith('host-1'))
  })

  it('flags a stale Tier 1 inventory when no recent upload exists', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [{ ...HOST_BASE, lastOsInventoryAt: null, osInventoryPackageCount: 0 }],
    })

    renderPanel()
    await waitForHostRows()

    const summary = await screen.findByTestId('tier1-inventory-host-1')
    expect(summary).toHaveTextContent('Stale')
  })

  it('hides Refresh Inventory for Viewer role', async () => {
    renderPanel(['Viewer'])
    await waitForHostRows()

    expect(screen.queryByTestId('refresh-inventory-host-1')).not.toBeInTheDocument()
    // Read-only Chunks + View Inventory remain available.
    expect(screen.getByTestId('sbom-chunks-host-1')).toBeInTheDocument()
    expect(screen.getByTestId('view-inventory-host-1')).toBeInTheDocument()
  })

  it('dispatches a Tier 1 inventory refresh from the row action', async () => {
    renderPanel()
    await waitForHostRows()

    fireEvent.click(screen.getByTestId('refresh-inventory-host-1'))
    await waitFor(() => expect(securityApi.collectHostOsInventory).toHaveBeenCalledWith('host-1'))
    expect(await screen.findByText('OS inventory collection dispatched.')).toBeInTheDocument()
  })

  it('opens the chunks sheet from the per-host Chunks action', async () => {
    vi.mocked(securityApi.fetchHostSbomChunks).mockResolvedValue({
      hostId: 'host-1',
      hostname: 'kube-host-01',
      runId: 'run-9',
      overallStatus: 'Partial',
      chunksCompleted: 1,
      chunksFailed: 1,
      chunksTotal: 2,
      defenderTempExclusionStatus: 'Absent',
      chunks: [
        {
          chunkId: 'chunk-1',
          rootPath: '/',
          status: 'Completed',
          startedAt: new Date().toISOString(),
          completedAt: new Date().toISOString(),
          durationMs: 65000,
          compressedBytes: 204800,
          uncompressedBytes: 1048576,
          componentCount: 812,
          skippedPathsCount: 3,
          warningCount: 1,
          sampleWarnings: ['skipped symlink loop'],
          errorSummary: null,
          syftVersion: '1.58.0',
        },
        {
          chunkId: 'chunk-2',
          rootPath: '/var',
          status: 'TimedOut',
          startedAt: new Date().toISOString(),
          completedAt: null,
          durationMs: 900000,
          compressedBytes: 0,
          uncompressedBytes: 0,
          componentCount: 0,
          skippedPathsCount: 0,
          warningCount: 0,
          sampleWarnings: [],
          errorSummary: 'syft exceeded the per-chunk timeout',
          syftVersion: '1.58.0',
        },
      ],
    })

    renderPanel()
    await waitForHostRows()

    fireEvent.click(screen.getByTestId('sbom-chunks-host-1'))
    const dialog = await screen.findByRole('dialog')

    // Rollup + Defender read-only badge.
    expect(await within(dialog).findByTestId('sbom-chunks-rollup')).toHaveTextContent(
      '1 completed · 1 failed · 2 total'
    )
    expect(within(dialog).getByTestId('sbom-chunks-defender-badge')).toHaveTextContent(
      'Defender exclusion absent'
    )

    // Per-chunk rows render with status pills.
    const rows = await within(dialog).findAllByTestId('sbom-chunk-row')
    expect(rows).toHaveLength(2)
    expect(within(rows[0]).getByTestId('sbom-chunk-status-chunk-1')).toHaveTextContent('Completed')
    expect(within(rows[1]).getByTestId('sbom-chunk-status-chunk-2')).toHaveTextContent('TimedOut')

    // Warning expansion reveals the sample warning.
    fireEvent.click(within(rows[0]).getByTestId('sbom-chunk-warnings-toggle-chunk-1'))
    expect(
      within(dialog).getByTestId('sbom-chunk-warnings-chunk-1')
    ).toHaveTextContent('skipped symlink loop')

    // Per-chunk retry posts { chunkIds, roots } to the collect endpoint.
    fireEvent.click(within(rows[1]).getByTestId('retry-chunk-chunk-2'))
    await waitFor(() =>
      expect(securityApi.collectHostSbom).toHaveBeenCalledWith('host-1', {
        chunkIds: ['chunk-2'],
        roots: ['/var'],
      })
    )
  })

  it('keeps the chunk sheet read-only for Viewer (no retry actions)', async () => {
    // Seed a run with chunks so the sheet renders per-chunk retry actions
    // (which must be hidden for Viewer).
    vi.mocked(securityApi.fetchHostSbomChunks).mockResolvedValue({
      hostId: 'host-1',
      hostname: 'kube-host-01',
      runId: 'run-9',
      overallStatus: 'Completed',
      chunksCompleted: 1,
      chunksFailed: 0,
      chunksTotal: 1,
      defenderTempExclusionStatus: 'NotApplicable',
      chunks: [
        {
          chunkId: 'chunk-1',
          rootPath: '/',
          status: 'Completed',
          startedAt: new Date().toISOString(),
          completedAt: new Date().toISOString(),
          durationMs: 65000,
          compressedBytes: 204800,
          uncompressedBytes: 1048576,
          componentCount: 812,
          skippedPathsCount: 3,
          warningCount: 0,
          sampleWarnings: [],
          errorSummary: null,
          syftVersion: '1.58.0',
        },
      ],
    })

    renderPanel(['Viewer'])
    await waitForHostRows()

    fireEvent.click(screen.getByTestId('sbom-chunks-host-1'))
    const dialog = await screen.findByRole('dialog')
    await within(dialog).findAllByTestId('sbom-chunk-row')

    expect(within(dialog).queryByTestId('retry-chunk-chunk-1')).not.toBeInTheDocument()
    expect(within(dialog).queryByTestId('retry-chunk-chunk-2')).not.toBeInTheDocument()
  })
})