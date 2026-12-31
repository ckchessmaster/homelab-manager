import { render, screen, waitFor, fireEvent, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { ReactElement } from 'react'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AuthContext } from '../auth/AuthContext'
import type { AuthState } from '../auth/AuthTypes'
import { SecurityAuditView } from './SecurityAuditView'
import { SecurityAuditSettingsCard } from './SecurityAuditSettingsCard'
import { VulnerabilityInspectorSheet } from './VulnerabilityInspectorSheet'
import * as securityApi from '../../api/security'
import type {
  SecurityFindingDto,
  SecurityScanRunDto,
  SecuritySummaryDto,
} from '../../api/security'

vi.mock('../../api/security', async () => {
  const actual = await vi.importActual<typeof import('../../api/security')>('../../api/security')
  return {
    ...actual,
    fetchSecuritySummary: vi.fn(),
    fetchSecurityFindings: vi.fn(),
    fetchSecurityAssetSummaries: vi.fn(),
    fetchSecurityScans: vi.fn(),
    triggerSecurityScan: vi.fn(),
    updateSecurityFindingStatus: vi.fn(),
    fetchSecurityAuditSettings: vi.fn(),
    updateSecurityAuditSettings: vi.fn(),
    fetchSuppressionRules: vi.fn(),
    createSuppressionRule: vi.fn(),
    updateSuppressionRule: vi.fn(),
    deleteSuppressionRule: vi.fn(),
    fetchHostSboms: vi.fn(),
    fetchSbomDefaultExcludes: vi.fn(),
    collectHostSbom: vi.fn(),
    collectAllHostSboms: vi.fn(),
    cancelHostSbom: vi.fn(),
    cancelAllHostSboms: vi.fn(),
    updateHostSbomSettings: vi.fn(),
  }
})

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

function renderWithProviders(ui: ReactElement) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  })
  return render(
    <QueryClientProvider client={queryClient}>
      <AuthContext.Provider value={createMockAuth()}>{ui}</AuthContext.Provider>
    </QueryClientProvider>
  )
}

const SUMMARY: SecuritySummaryDto = {
  criticalCount: 2,
  highCount: 4,
  mediumCount: 7,
  lowCount: 1,
  unknownCount: 0,
  totalOpen: 14,
  newSinceLastScan: 3,
  affectedAssets: 5,
  fixAvailableCount: 6,
  kevCount: 1,
  internetFacingCount: 2,
  misconfigCount: 1,
  suppressedCount: 0,
  lastScan: {
    id: 'scan-1',
    startedAt: new Date(Date.now() - 3600_000).toISOString(),
    completedAt: new Date(Date.now() - 3000_000).toISOString(),
    status: 'Completed',
    triggeredBy: 'Scheduled',
    scope: 'all',
    hostsScanned: 3,
    workloadsScanned: 8,
    appliancesScanned: 2,
    findingsNew: 3,
    findingsTotal: 14,
    durationSeconds: 42,
    error: null,
  },
}

const FINDING: SecurityFindingDto = {
  id: 'finding-1',
  scanRunId: 'scan-1',
  assetType: 'host',
  assetId: 'host-1',
  assetName: 'k8s-node-01',
  severity: 'Critical',
  cvssScore: 9.8,
  cveId: 'CVE-2026-0001',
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

const FINDING_2: SecurityFindingDto = {
  ...FINDING,
  id: 'finding-2',
  severity: 'High',
  cveId: 'CVE-2026-0002',
  title: 'libcurl authentication bypass',
  packageName: 'libcurl4',
  installedVersion: '7.88.1',
  fixedVersion: null,
  fixAvailable: false,
  isNew: false,
}

const SCAN_RUN: SecurityScanRunDto = SUMMARY.lastScan!

describe('SecurityAuditView', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(securityApi.fetchSecuritySummary).mockResolvedValue(SUMMARY)
    vi.mocked(securityApi.fetchSecurityFindings).mockResolvedValue({
      items: [FINDING, FINDING_2],
      totalCount: 2,
      page: 1,
      pageSize: 25,
    })
    vi.mocked(securityApi.fetchSecurityAssetSummaries).mockResolvedValue({ assets: [] })
    vi.mocked(securityApi.fetchSecurityScans).mockResolvedValue([SCAN_RUN])
    vi.mocked(securityApi.triggerSecurityScan).mockResolvedValue({
      run: SCAN_RUN,
      message: 'Scan dispatched',
    })
    vi.mocked(securityApi.fetchSuppressionRules).mockResolvedValue([])
    vi.mocked(securityApi.createSuppressionRule).mockResolvedValue({
      rule: {
        id: 'rule-1',
        matchType: 'cve',
        matchValue: 'CVE-2026-0001',
        assetId: null,
        reason: 'test',
        createdBy: 'Test Admin',
        createdAt: new Date().toISOString(),
        expiresAt: null,
        isActive: true,
      },
      suppressedFindings: 1,
    })
    vi.mocked(securityApi.updateSuppressionRule).mockResolvedValue({
      id: 'rule-1',
      matchType: 'cve',
      matchValue: 'CVE-2026-0001',
      assetId: null,
      reason: 'test',
      createdBy: 'Test Admin',
      createdAt: new Date().toISOString(),
      expiresAt: null,
      isActive: true,
    })
    vi.mocked(securityApi.deleteSuppressionRule).mockResolvedValue({
      id: 'rule-1',
      deleted: true,
      reopenedFindings: 1,
    })
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({ hosts: [] })
    vi.mocked(securityApi.fetchSbomDefaultExcludes).mockResolvedValue({
      linux: ['./proc/**', './sys/**', './data/replicas/**'],
      windows: ['./Windows/**', './AgentMesh/**', './GitLab-Runner/**', '**/OneDrive/**'],
      dynamicMountsNote: 'Linux hosts also dynamically exclude mounts from /proc/mounts.',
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
      message: 'SBOM collection cancelled for kube-host-01.',
    })
    vi.mocked(securityApi.cancelAllHostSboms).mockResolvedValue({
      cancelled: 0,
      message: 'No SBOM collections are currently in progress.',
    })
    vi.mocked(securityApi.updateHostSbomSettings).mockResolvedValue({
      hostId: 'host-1',
      sbomScanEnabled: false,
    })
    vi.mocked(securityApi.updateSecurityFindingStatus).mockImplementation(async (id, status) => ({
      ...FINDING,
      id,
      status,
    }))
  })

  it('renders the metric strip with severity counts and affected assets', async () => {
    renderWithProviders(<SecurityAuditView />)

    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())
    expect(screen.getByText('High:')).toBeInTheDocument()
    expect(screen.getByText('Medium:')).toBeInTheDocument()
    expect(screen.getByText('Affected Assets:')).toBeInTheDocument()
    expect(screen.getByText('Last Scan:')).toBeInTheDocument()

    // Critical count from mocked summary
    expect(securityApi.fetchSecuritySummary).toHaveBeenCalled()
  })

  it('renders findings in the desktop table', async () => {
    renderWithProviders(<SecurityAuditView />)

    await waitFor(() =>
      expect(screen.getAllByTestId('security-finding-row')).toHaveLength(2)
    )
    expect(screen.getByText('CVE-2026-0001')).toBeInTheDocument()
    expect(screen.getByText('OpenSSL remote code execution vulnerability')).toBeInTheDocument()
    expect(screen.getByText('openssl')).toBeInTheDocument()
  })

  it('passes severity filters to the findings query when chips are toggled', async () => {
    renderWithProviders(<SecurityAuditView />)

    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())

    fireEvent.click(screen.getByRole('button', { name: 'High' }))

    await waitFor(() => {
      const lastCall =
        vi.mocked(securityApi.fetchSecurityFindings).mock.calls.at(-1)?.[0]
      expect(lastCall?.severity).toBe('High')
      expect(lastCall?.status).toBe('Open')
    })
  })

  it('passes search text to the findings query (debounced)', async () => {
    renderWithProviders(<SecurityAuditView />)

    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())

    const searchInput = screen.getByPlaceholderText(/Search CVE, package/i)
    fireEvent.change(searchInput, { target: { value: 'openssl' } })

    await waitFor(
      () => {
        const lastCall = vi.mocked(securityApi.fetchSecurityFindings).mock.calls.at(-1)?.[0]
        expect(lastCall?.search).toBe('openssl')
      },
      { timeout: 3000 }
    )
  })

  it('opens the vulnerability inspector when a finding row is clicked', async () => {
    renderWithProviders(<SecurityAuditView />)

    await waitFor(() =>
      expect(screen.getAllByTestId('security-finding-row')).toHaveLength(2)
    )

    fireEvent.click(screen.getAllByTestId('security-finding-row')[0])

    const dialog = await screen.findByRole('dialog')
    expect(dialog).toBeInTheDocument()
    expect(within(dialog).getAllByText('CVE-2026-0001').length).toBeGreaterThan(0)
    expect(
      within(dialog).getByText('OpenSSL remote code execution vulnerability')
    ).toBeInTheDocument()
    // Status actions visible for Operator+ (mocked Admin)
    expect(within(dialog).getByRole('button', { name: /Mark Resolved/i })).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: /Ignore/i })).toBeInTheDocument()
  })

  it('triggers a scan when Scan Now is clicked', async () => {
    renderWithProviders(<SecurityAuditView />)

    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())

    fireEvent.click(screen.getByRole('button', { name: /Scan Now/i }))

    await waitFor(() => expect(securityApi.triggerSecurityScan).toHaveBeenCalledWith('all'))
    expect(await screen.findByText('Scan dispatched')).toBeInTheDocument()
  })

  it('hides Scan Now and status actions for Viewer role', async () => {
    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 0 } },
    })
    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth(['Viewer'])}>
          <SecurityAuditView />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())

    // RoleGate mode="disable" keeps the button in the DOM but inert & wrapped.
    const scanButton = screen.getByRole('button', { name: /Scan Now/i })
    expect(scanButton.closest('[title*="Requires Operator"]')).toBeInTheDocument()
  })

  it('clears the Scanning indicator and invalidates summary/findings when a running scan finishes', async () => {
    const runningScan: SecurityScanRunDto = {
      ...SCAN_RUN,
      id: 'scan-running',
      status: 'Running',
      completedAt: null,
    }
    const completedScan: SecurityScanRunDto = {
      ...runningScan,
      status: 'Completed',
      completedAt: new Date().toISOString(),
    }

    vi.mocked(securityApi.fetchSecuritySummary)
      .mockResolvedValueOnce({ ...SUMMARY, lastScan: runningScan })
      .mockResolvedValue({ ...SUMMARY, criticalCount: 0, lastScan: completedScan })
    vi.mocked(securityApi.fetchSecurityScans)
      .mockResolvedValueOnce([runningScan])
      .mockResolvedValue([completedScan])

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 0 } },
    })

    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth(['Admin'])}>
          <SecurityAuditView />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    // Initially shows Scanning... while the scan is Running
    await waitFor(() =>
      expect(screen.getByRole('button', { name: /Scanning/i })).toBeInTheDocument()
    )

    // Simulate the scans query poll observing scan completion
    await queryClient.refetchQueries({ queryKey: ['security', 'scans'] })

    // Summary & findings should be invalidated and the button should return to Scan Now
    await waitFor(() =>
      expect(screen.getByRole('button', { name: /Scan Now/i })).toBeInTheDocument()
    )
    expect(vi.mocked(securityApi.fetchSecuritySummary).mock.calls.length).toBeGreaterThanOrEqual(2)
    expect(vi.mocked(securityApi.fetchSecurityFindings).mock.calls.length).toBeGreaterThanOrEqual(2)
  })

  // -----------------------------------------------------------------
  // Trivy Security Scanning Enhancements
  // -----------------------------------------------------------------

  const KEV_FINDING: SecurityFindingDto = {
    ...FINDING,
    id: 'finding-kev',
    cveId: 'CVE-2021-44228',
    title: 'Log4Shell JNDI injection',
    packageName: 'log4j-core',
    isKev: true,
    kevDueDate: '2021-12-24T00:00:00Z',
    epssScore: 0.975,
    epssPercentile: 0.99,
    riskScore: 96,
    cvssSource: 'nvd',
    isInternetFacing: true,
    exposedHostnames: ['app.chriskingdon.com'],
  }

  const MISCONFIG_FINDING: SecurityFindingDto = {
    ...FINDING,
    id: 'finding-misconfig',
    assetType: 'workload',
    assetId: 'home/kube-system/coredns',
    assetName: 'kube-system/coredns',
    cveId: null,
    advisoryId: 'AVD-KSV-005',
    findingType: 'misconfiguration',
    severity: 'High',
    packageName: 'coredns',
    title: 'Container is running as root',
    metadataJson: JSON.stringify({
      resolution: 'Set securityContext.runAsNonRoot=true',
      message: 'container running as root',
    }),
  }

  it('renders KEV / Internet-Facing / Misconfig KPI tiles from the summary', async () => {
    renderWithProviders(<SecurityAuditView />)

    await waitFor(() => expect(screen.getByText('KEV:')).toBeInTheDocument())
    expect(screen.getByText('Internet-Facing:')).toBeInTheDocument()
    expect(screen.getByText('Misconfigs:')).toBeInTheDocument()
  })

  it('passes the KEV filter chip to the findings query', async () => {
    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())

    fireEvent.click(screen.getByTestId('kev-filter-chip'))

    await waitFor(() => {
      const lastCall = vi.mocked(securityApi.fetchSecurityFindings).mock.calls.at(-1)?.[0]
      expect(lastCall?.isKev).toBe(true)
    })
  })

  it('passes the internet-facing filter chip to the findings query', async () => {
    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())

    fireEvent.click(screen.getByTestId('internet-facing-filter-chip'))

    await waitFor(() => {
      const lastCall = vi.mocked(securityApi.fetchSecurityFindings).mock.calls.at(-1)?.[0]
      expect(lastCall?.isInternetFacing).toBe(true)
    })
  })

  it('passes the finding type filter to the findings query', async () => {
    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())

    fireEvent.change(screen.getByTestId('finding-type-filter'), {
      target: { value: 'misconfiguration' },
    })

    await waitFor(() => {
      const lastCall = vi.mocked(securityApi.fetchSecurityFindings).mock.calls.at(-1)?.[0]
      expect(lastCall?.findingType).toBe('misconfiguration')
    })
  })

  it('renders KEV, risk score, and exposure badges on enriched findings', async () => {
    vi.mocked(securityApi.fetchSecurityFindings).mockResolvedValue({
      items: [KEV_FINDING, MISCONFIG_FINDING],
      totalCount: 2,
      page: 1,
      pageSize: 25,
    })

    renderWithProviders(<SecurityAuditView />)

    await waitFor(() =>
      expect(screen.getAllByTestId('security-finding-row')).toHaveLength(2)
    )

    expect(screen.getAllByText('KEV').length).toBeGreaterThan(0)
    expect(screen.getAllByText('96').length).toBeGreaterThan(0) // risk pill
    expect(screen.getAllByText('MISCONFIG').length).toBeGreaterThan(0)
  })

  it('uses the selected scan scope when Scan Now is clicked', async () => {
    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())

    fireEvent.change(screen.getByTestId('scan-scope-select'), { target: { value: 'sbom' } })
    fireEvent.click(screen.getByRole('button', { name: /Scan Now/i }))

    await waitFor(() => expect(securityApi.triggerSecurityScan).toHaveBeenCalledWith('sbom'))
  })

  it('switches to the Suppression Rules and Host SBOMs tabs', async () => {
    vi.mocked(securityApi.fetchSuppressionRules).mockResolvedValue([
      {
        id: 'rule-1',
        matchType: 'cve',
        matchValue: 'CVE-2005-1119',
        assetId: null,
        reason: 'No fix available for ancient advisory',
        createdBy: 'admin',
        createdAt: new Date().toISOString(),
        expiresAt: null,
        isActive: true,
      },
    ])
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          hostId: 'host-1',
          hostname: 'kube-host-01',
          friendlyName: 'kube-host-01',
          sbomScanEnabled: true,
          syftVersion: '1.4.1',
          hasSbom: true,
          packageCount: 812,
          compressedBytes: 204800,
          uncompressedBytes: 1048576,
          uploadedAt: new Date().toISOString(),
          lastScannedAt: new Date().toISOString(),
          sha256: 'abc',
        },
      ],
    })

    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())

    fireEvent.click(screen.getByTestId('security-tab-rules'))
    const rulesPanel = await screen.findByTestId('suppression-rules-panel')
    expect(await within(rulesPanel).findByText('CVE-2005-1119')).toBeInTheDocument()

    fireEvent.click(screen.getByTestId('security-tab-sboms'))
    const sbomPanel = await screen.findByTestId('host-sbom-panel')
    expect((await within(sbomPanel).findAllByText('kube-host-01')).length).toBeGreaterThan(0)
    expect(within(sbomPanel).getByText('812')).toBeInTheDocument()
  })

  it('exposes the Identity (Authentik) sub-tab alongside the other sections', async () => {
    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())

    // Findings | Suppression Rules | Host SBOMs | Identity (Authentik)
    expect(screen.getAllByRole('tab')).toHaveLength(4)
    const identityTab = screen.getByTestId('security-tab-identity')
    expect(identityTab).toHaveTextContent('Identity (Authentik)')
  })

  it('renders the Collecting badge and a Cancel action while an SBOM collection is in flight', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          hostId: 'host-1',
          hostname: 'kube-host-01',
          friendlyName: 'kube-host-01',
          sbomScanEnabled: true,
          syftVersion: null,
          hasSbom: false,
          packageCount: 0,
          compressedBytes: 0,
          uncompressedBytes: 0,
          uploadedAt: null,
          lastScannedAt: null,
          sha256: null,
          lastCollectAttemptAt: new Date().toISOString(),
          lastCollectStatus: 'Collecting',
          lastCollectError: null,
        },
      ],
    })

    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())
    fireEvent.click(screen.getByTestId('security-tab-sboms'))

    const sbomPanel = await screen.findByTestId('host-sbom-panel')
    expect(await within(sbomPanel).findByTestId('sbom-status-collecting-host-1')).toBeInTheDocument()
    expect(within(sbomPanel).getAllByText('Collecting…').length).toBeGreaterThan(0)

    // While collecting, the action swaps from Collect to Cancel (re-runnable).
    expect(within(sbomPanel).queryByTestId('collect-sbom-host-1')).not.toBeInTheDocument()
    const cancelButton = within(sbomPanel).getByTestId('cancel-sbom-host-1')
    expect(cancelButton).not.toBeDisabled()
    expect(cancelButton).toHaveTextContent('Cancel')
  })

  it('cancels a single in-progress SBOM collection from the row action', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          hostId: 'host-1',
          hostname: 'kube-host-01',
          friendlyName: 'kube-host-01',
          sbomScanEnabled: true,
          syftVersion: null,
          hasSbom: false,
          packageCount: 0,
          compressedBytes: 0,
          uncompressedBytes: 0,
          uploadedAt: null,
          lastScannedAt: null,
          sha256: null,
          lastCollectAttemptAt: new Date().toISOString(),
          lastCollectStatus: 'Collecting',
          lastCollectError: null,
        },
      ],
    })
    vi.mocked(securityApi.cancelHostSbom).mockResolvedValue({
      cancelled: true,
      message: 'SBOM collection cancelled for kube-host-01.',
    })

    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())
    fireEvent.click(screen.getByTestId('security-tab-sboms'))

    const sbomPanel = await screen.findByTestId('host-sbom-panel')
    fireEvent.click(await within(sbomPanel).findByTestId('cancel-sbom-host-1'))

    await waitFor(() => expect(securityApi.cancelHostSbom).toHaveBeenCalledWith('host-1'))
    expect(
      await within(sbomPanel).findByText('SBOM collection cancelled for kube-host-01.')
    ).toBeInTheDocument()
  })

  it('shows and hides the Cancel all toolbar action based on collecting hosts', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          hostId: 'host-1',
          hostname: 'kube-host-01',
          friendlyName: 'kube-host-01',
          sbomScanEnabled: true,
          syftVersion: '1.58.0',
          hasSbom: true,
          packageCount: 10,
          compressedBytes: 1024,
          uncompressedBytes: 4096,
          uploadedAt: new Date().toISOString(),
          lastScannedAt: new Date().toISOString(),
          sha256: 'abc',
        },
      ],
    })

    const { unmount } = renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())
    fireEvent.click(screen.getByTestId('security-tab-sboms'))

    const sbomPanel = await screen.findByTestId('host-sbom-panel')
    expect(await within(sbomPanel).findByTestId('collect-all-sbom')).toBeInTheDocument()
    expect(within(sbomPanel).queryByTestId('cancel-all-sbom')).not.toBeInTheDocument()
    unmount()

    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          hostId: 'host-1',
          hostname: 'kube-host-01',
          friendlyName: 'kube-host-01',
          sbomScanEnabled: true,
          syftVersion: null,
          hasSbom: false,
          packageCount: 0,
          compressedBytes: 0,
          uncompressedBytes: 0,
          uploadedAt: null,
          lastScannedAt: null,
          sha256: null,
          lastCollectAttemptAt: new Date().toISOString(),
          lastCollectStatus: 'Collecting',
          lastCollectError: null,
        },
        {
          hostId: 'host-2',
          hostname: 'kube-host-02',
          friendlyName: 'kube-host-02',
          sbomScanEnabled: true,
          syftVersion: null,
          hasSbom: false,
          packageCount: 0,
          compressedBytes: 0,
          uncompressedBytes: 0,
          uploadedAt: null,
          lastScannedAt: null,
          sha256: null,
          lastCollectAttemptAt: new Date().toISOString(),
          lastCollectStatus: 'Collecting',
          lastCollectError: null,
        },
      ],
    })
    vi.mocked(securityApi.cancelAllHostSboms).mockResolvedValue({
      cancelled: 2,
      message: 'Cancelled 2 in-progress SBOM collection(s).',
    })

    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())
    fireEvent.click(screen.getByTestId('security-tab-sboms'))

    const collectingPanel = await screen.findByTestId('host-sbom-panel')
    const cancelAllButton = await within(collectingPanel).findByTestId('cancel-all-sbom')
    fireEvent.click(cancelAllButton)

    await waitFor(() => expect(securityApi.cancelAllHostSboms).toHaveBeenCalled())
    expect(
      await within(collectingPanel).findByText('Cancelled 2 in-progress SBOM collection(s).')
    ).toBeInTheDocument()
  })

  it('renders the Cancelled badge cleanly without an error line', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          hostId: 'host-1',
          hostname: 'kube-host-01',
          friendlyName: 'kube-host-01',
          sbomScanEnabled: true,
          syftVersion: null,
          hasSbom: false,
          packageCount: 0,
          compressedBytes: 0,
          uncompressedBytes: 0,
          uploadedAt: null,
          lastScannedAt: null,
          sha256: null,
          lastCollectAttemptAt: new Date().toISOString(),
          lastCollectStatus: 'Cancelled',
          lastCollectError: null,
        },
      ],
    })

    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())
    fireEvent.click(screen.getByTestId('security-tab-sboms'))

    const sbomPanel = await screen.findByTestId('host-sbom-panel')
    const cancelledBadge = await within(sbomPanel).findByTestId('sbom-status-cancelled-host-1')
    expect(cancelledBadge).toHaveTextContent('Cancelled')
    expect(cancelledBadge).toHaveAttribute('title', 'Last SBOM collection was cancelled.')
    expect(within(sbomPanel).queryByTestId('sbom-error-host-1')).not.toBeInTheDocument()
    // Cancelled does not lock the button: a re-run is allowed.
    expect(within(sbomPanel).getByTestId('collect-sbom-host-1')).not.toBeDisabled()
  })

  it('renders the Failed badge with the collection error diagnostic', async () => {
    const errorMessage = 'syft is not installed or not on PATH; install syft or disable SBOM scanning'
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          hostId: 'host-1',
          hostname: 'kube-host-01',
          friendlyName: 'kube-host-01',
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
          lastCollectError: errorMessage,
        },
      ],
    })

    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())
    fireEvent.click(screen.getByTestId('security-tab-sboms'))

    const sbomPanel = await screen.findByTestId('host-sbom-panel')
    expect(await within(sbomPanel).findByTestId('sbom-status-failed-host-1')).toBeInTheDocument()
    expect(within(sbomPanel).getByText('Failed')).toBeInTheDocument()

    const errorLine = within(sbomPanel).getByTestId('sbom-error-host-1')
    expect(errorLine).toHaveTextContent(errorMessage)
    expect(errorLine).toHaveAttribute('title', errorMessage)

    // Failed does not lock the button: a retry is allowed.
    expect(within(sbomPanel).getByTestId('collect-sbom-host-1')).not.toBeDisabled()
  })

  it('dispatches fleet-wide SBOM collection from the panel toolbar', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          hostId: 'host-1',
          hostname: 'kube-host-01',
          friendlyName: 'kube-host-01',
          sbomScanEnabled: true,
          syftVersion: '1.58.0',
          hasSbom: false,
          packageCount: 0,
          compressedBytes: 0,
          uncompressedBytes: 0,
          uploadedAt: null,
          lastScannedAt: null,
          sha256: null,
          lastCollectStatus: 'Failed',
          lastCollectError: 'syft is not installed or not on PATH',
        },
        {
          hostId: 'host-2',
          hostname: 'kube-host-02',
          friendlyName: 'kube-host-02',
          sbomScanEnabled: true,
          syftVersion: null,
          hasSbom: false,
          packageCount: 0,
          compressedBytes: 0,
          uncompressedBytes: 0,
          uploadedAt: null,
          lastScannedAt: null,
          sha256: null,
        },
      ],
    })
    vi.mocked(securityApi.collectAllHostSboms).mockResolvedValue({
      dispatched: 2,
      skipped: 0,
      skippedHosts: [],
      message: 'SBOM collection dispatched to 2 host(s); 0 skipped.',
    })

    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())
    fireEvent.click(screen.getByTestId('security-tab-sboms'))

    const sbomPanel = await screen.findByTestId('host-sbom-panel')
    fireEvent.click(within(sbomPanel).getByTestId('collect-all-sbom'))

    await waitFor(() => expect(securityApi.collectAllHostSboms).toHaveBeenCalled())
    expect(
      await within(sbomPanel).findByText(/dispatched to 2 host\(s\); 0 skipped/)
    ).toBeInTheDocument()
  })

  it('surfaces per-host skip reasons from fleet-wide SBOM collection', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          hostId: 'host-1',
          hostname: 'kube-host-01',
          friendlyName: 'kube-host-01',
          sbomScanEnabled: true,
          syftVersion: null,
          hasSbom: false,
          packageCount: 0,
          compressedBytes: 0,
          uncompressedBytes: 0,
          uploadedAt: null,
          lastScannedAt: null,
          sha256: null,
        },
      ],
    })
    vi.mocked(securityApi.collectAllHostSboms).mockResolvedValue({
      dispatched: 1,
      skipped: 2,
      skippedHosts: [
        { hostId: 'host-2', hostname: 'kube-host-02', reason: 'agent offline' },
        { hostId: 'host-3', hostname: 'kube-host-03', reason: 'collection already in progress' },
      ],
      message: 'SBOM collection dispatched to 1 host(s); 2 skipped.',
    })

    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())
    fireEvent.click(screen.getByTestId('security-tab-sboms'))

    const sbomPanel = await screen.findByTestId('host-sbom-panel')
    fireEvent.click(within(sbomPanel).getByTestId('collect-all-sbom'))

    expect(
      await within(sbomPanel).findByText(
        /Skipped: kube-host-02 \(agent offline\); kube-host-03 \(collection already in progress\)\./
      )
    ).toBeInTheDocument()
  })

  it('dispatches SBOM collection and toggles per-host SBOM scanning', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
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
        },
      ],
    })

    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())
    fireEvent.click(screen.getByTestId('security-tab-sboms'))

    const sbomPanel = await screen.findByTestId('host-sbom-panel')
    expect(await within(sbomPanel).findByText('Collected')).toBeInTheDocument()

    // Collect dispatch -> mutation + dispatched notice.
    fireEvent.click(within(sbomPanel).getByTestId('collect-sbom-host-1'))
    await waitFor(() => expect(securityApi.collectHostSbom).toHaveBeenCalledWith('host-1'))
    expect(await within(sbomPanel).findByText(/SBOM collection dispatched to kube-host-01/)).toBeInTheDocument()

    // Toggle -> PATCH with ONLY the flipped value (custom excludes untouched).
    fireEvent.click(within(sbomPanel).getByTestId('sbom-toggle-host-1'))
    await waitFor(() =>
      expect(securityApi.updateHostSbomSettings).toHaveBeenCalledWith({
        hostId: 'host-1',
        sbomScanEnabled: false,
      })
    )
  })

  // -----------------------------------------------------------------
  // Configurable SBOM exclude patterns (per-host dialog + badges)
  // -----------------------------------------------------------------

  const SBOM_HOST_BASE = {
    hostId: 'host-1',
    hostname: 'kube-host-01',
    friendlyName: 'kube-host-01',
    sbomScanEnabled: true,
    syftVersion: '1.58.0',
    hasSbom: true,
    packageCount: 10,
    compressedBytes: 1024,
    uncompressedBytes: 4096,
    uploadedAt: new Date().toISOString(),
    lastScannedAt: new Date().toISOString(),
    sha256: 'abc',
    lastCollectStatus: 'Succeeded' as const,
    lastCollectError: null,
  }

  async function openSbomsTab() {
    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())
    fireEvent.click(screen.getByTestId('security-tab-sboms'))
    const panel = await screen.findByTestId('host-sbom-panel')
    // Wait for the SBOMs query to resolve so the host rows are rendered.
    await within(panel).findAllByTestId('sbom-host-row')
    return panel
  }

  it('renders the excludes badge only when a host has custom patterns', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        { ...SBOM_HOST_BASE },
        { ...SBOM_HOST_BASE, hostId: 'host-2', hostname: 'kube-host-02', sbomExcludePatterns: ['./data/custom/**'] },
      ],
    })

    const sbomPanel = await openSbomsTab()

    expect(within(sbomPanel).queryByTestId('sbom-excludes-badge-host-1')).not.toBeInTheDocument()
    expect(within(sbomPanel).getByTestId('sbom-excludes-badge-host-2')).toHaveTextContent('1 exclude')
  })

  it('saves edited per-host exclude patterns through the dialog', async () => {
    // First list fetch: no custom excludes. After the save the invalidated
    // refetch returns the persisted patterns (badge must appear immediately).
    vi.mocked(securityApi.fetchHostSboms)
      .mockResolvedValueOnce({ hosts: [{ ...SBOM_HOST_BASE }] })
      .mockResolvedValue({
        hosts: [{ ...SBOM_HOST_BASE, sbomExcludePatterns: ['./data/custom/**', './sessions/**'] }],
      })
    vi.mocked(securityApi.updateHostSbomSettings).mockResolvedValue({
      hostId: 'host-1',
      sbomScanEnabled: true,
      sbomExcludePatterns: ['./data/custom/**', './sessions/**'],
    })

    const sbomPanel = await openSbomsTab()
    fireEvent.click(within(sbomPanel).getByTestId('edit-sbom-excludes-host-1'))

    const dialog = await screen.findByRole('dialog')
    const textarea = within(dialog).getByTestId('host-sbom-excludes-textarea')
    expect(textarea).toHaveValue('')

    fireEvent.change(textarea, { target: { value: './data/custom/**\n./sessions/**\n\n' } })
    fireEvent.click(within(dialog).getByTestId('save-host-sbom-excludes'))

    await waitFor(() =>
      expect(securityApi.updateHostSbomSettings).toHaveBeenCalledWith({
        hostId: 'host-1',
        sbomExcludePatterns: ['./data/custom/**', './sessions/**'],
      })
    )
    // Dialog closes, notice displays, badge updates from the refetch.
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(await within(sbomPanel).findByTestId('sbom-excludes-badge-host-1')).toHaveTextContent('2 excludes')
    expect(await within(sbomPanel).findByText(/Saved 2 custom exclude pattern\(s\) for kube-host-01/)).toBeInTheDocument()
  })

  it('clears per-host exclude patterns with an empty list', async () => {
    vi.mocked(securityApi.fetchHostSboms)
      .mockResolvedValueOnce({
        hosts: [{ ...SBOM_HOST_BASE, sbomExcludePatterns: ['./data/custom/**'] }],
      })
      .mockResolvedValue({ hosts: [{ ...SBOM_HOST_BASE }] })
    vi.mocked(securityApi.updateHostSbomSettings).mockResolvedValue({
      hostId: 'host-1',
      sbomScanEnabled: true,
      sbomExcludePatterns: [],
    })

    const sbomPanel = await openSbomsTab()
    expect(within(sbomPanel).getByTestId('sbom-excludes-badge-host-1')).toHaveTextContent('1 exclude')

    fireEvent.click(within(sbomPanel).getByTestId('edit-sbom-excludes-host-1'))
    const dialog = await screen.findByRole('dialog')
    const textarea = within(dialog).getByTestId('host-sbom-excludes-textarea')
    expect(textarea).toHaveValue('./data/custom/**')

    fireEvent.change(textarea, { target: { value: '' } })
    fireEvent.click(within(dialog).getByTestId('save-host-sbom-excludes'))

    await waitFor(() =>
      expect(securityApi.updateHostSbomSettings).toHaveBeenCalledWith({
        hostId: 'host-1',
        sbomExcludePatterns: [],
      })
    )
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    await waitFor(() =>
      expect(within(sbomPanel).queryByTestId('sbom-excludes-badge-host-1')).not.toBeInTheDocument()
    )
  })

  it('rejects invalid per-host exclude patterns inside the dialog', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({ hosts: [{ ...SBOM_HOST_BASE }] })

    const sbomPanel = await openSbomsTab()
    fireEvent.click(within(sbomPanel).getByTestId('edit-sbom-excludes-host-1'))

    const dialog = await screen.findByRole('dialog')
    fireEvent.change(within(dialog).getByTestId('host-sbom-excludes-textarea'), {
      target: { value: './ok/**\n/abs/path/**' },
    })
    fireEvent.click(within(dialog).getByTestId('save-host-sbom-excludes'))

    // Client-side validation blocks the PATCH and keeps the dialog open.
    expect(securityApi.updateHostSbomSettings).not.toHaveBeenCalled()
    expect(screen.getByRole('dialog')).toBeInTheDocument()
    const error = within(dialog).getByTestId('host-sbom-excludes-error')
    expect(error).toHaveTextContent('/abs/path/**')
  })

  it('cancels the per-host exclude edit without patching', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [{ ...SBOM_HOST_BASE, sbomExcludePatterns: ['./seeded/**'] }],
    })

    const sbomPanel = await openSbomsTab()
    fireEvent.click(within(sbomPanel).getByTestId('edit-sbom-excludes-host-1'))

    const dialog = await screen.findByRole('dialog')
    fireEvent.change(within(dialog).getByTestId('host-sbom-excludes-textarea'), {
      target: { value: './draft/**' },
    })
    fireEvent.click(within(dialog).getByTestId('cancel-host-sbom-excludes'))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(securityApi.updateHostSbomSettings).not.toHaveBeenCalled()
  })

  it('hides the per-host Excludes editor for non-Admin roles', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({ hosts: [{ ...SBOM_HOST_BASE }] })

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 0 } },
    })
    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth(['Viewer'])}>
          <SecurityAuditView />
        </AuthContext.Provider>
      </QueryClientProvider>
    )
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())
    fireEvent.click(screen.getByTestId('security-tab-sboms'))

    const sbomPanel = await screen.findByTestId('host-sbom-panel')
    // RoleGate mode="hide": the Admin-only editor button is absent for Viewers.
    expect(within(sbomPanel).queryByTestId('edit-sbom-excludes-host-1')).not.toBeInTheDocument()
    // The Operator collect action is absent too (Viewer), proving gating works.
    expect(within(sbomPanel).queryByTestId('collect-sbom-host-1')).not.toBeInTheDocument()
  })

  it('shows built-in default excludes inside SecurityAuditSettingsCard disclosure', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)
    const toggle = await screen.findByTestId('toggle-builtin-sbom-excludes')
    expect(screen.queryByTestId('builtin-sbom-excludes-panel')).not.toBeInTheDocument()

    fireEvent.click(toggle)
    const panel = await screen.findByTestId('builtin-sbom-excludes-panel')
    expect(within(panel).getByTestId('builtin-sbom-excludes-linux')).toHaveTextContent('./data/replicas/**')
    expect(within(panel).getByTestId('builtin-sbom-excludes-windows')).toHaveTextContent('./AgentMesh/**')
    expect(within(panel).getByText(/\/proc\/mounts/i)).toBeInTheDocument()
  })

  it('shows inherited defaults, dynamic mounts, and global excludes in HostSbomExcludesDialog', async () => {
    vi.mocked(securityApi.fetchSecurityAuditSettings).mockResolvedValue({
      enabled: true,
      intervalHours: 24,
      notifyCriticalHigh: true,
      minSeverityToReport: 'Low',
      sbomExtraExcludes: ['./data/global-extra/**'],
    })
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          ...SBOM_HOST_BASE,
          osFamily: 'linux_ubuntu',
          defaultExcludePatterns: ['./proc/**', './data/replicas/**'],
          dynamicExcludePatterns: ['./data/kubelet/plugins/longhorn/**'],
          sbomExcludePatterns: ['./custom/**'],
        },
      ],
    })

    const sbomPanel = await openSbomsTab()
    fireEvent.click(within(sbomPanel).getByTestId('edit-sbom-excludes-host-1'))
    const dialog = await screen.findByRole('dialog')

    fireEvent.click(within(dialog).getByTestId('toggle-host-inherited-excludes'))
    const inherited = await within(dialog).findByTestId('host-inherited-excludes-panel')
    expect(inherited).toHaveTextContent('./data/replicas/**')
    expect(inherited).toHaveTextContent('./data/kubelet/plugins/longhorn/**')
    expect(inherited).toHaveTextContent('./data/global-extra/**')
  })

  it('displays stale-token HTTP 401 remediation hint on Host SBOMs', async () => {
    vi.mocked(securityApi.fetchHostSboms).mockResolvedValue({
      hosts: [
        {
          ...SBOM_HOST_BASE,
          hasSbom: false,
          lastCollectStatus: 'Failed',
          lastCollectError: 'Process error: SBOM collection failed: API returned HTTP 401:',
          hasAuthError: true,
        },
      ],
    })

    const sbomPanel = await openSbomsTab()
    const hint = await within(sbomPanel).findByTestId('sbom-auth-hint-host-1')
    expect(hint).toHaveTextContent(/Stale node token \(HTTP 401\)/i)
    expect(hint).toHaveTextContent(/re-adopt/i)
  })

  it('captures an ignore reason and submits it with the status change', async () => {
    renderWithProviders(<SecurityAuditView />)
    await waitFor(() =>
      expect(screen.getAllByTestId('security-finding-row')).toHaveLength(2)
    )

    fireEvent.click(screen.getAllByTestId('security-finding-row')[0])
    const dialog = await screen.findByRole('dialog')

    fireEvent.click(within(dialog).getByTestId('ignore-button'))
    fireEvent.change(within(dialog).getByTestId('ignore-reason-input'), {
      target: { value: 'Ancient unfixable advisory' },
    })
    fireEvent.click(within(dialog).getByTestId('confirm-ignore-button'))

    await waitFor(() =>
      expect(securityApi.updateSecurityFindingStatus).toHaveBeenCalledWith(
        'finding-1',
        'Ignored',
        'Ancient unfixable advisory'
      )
    )
  })

  it('sends clearExpiresAt when an edited suppression rule has its expiry blanked', async () => {
    vi.mocked(securityApi.fetchSuppressionRules).mockResolvedValue([
      {
        id: 'rule-1',
        matchType: 'cve',
        matchValue: 'CVE-2026-0001',
        assetId: null,
        reason: 'Temporary suppression',
        createdBy: 'admin',
        createdAt: new Date().toISOString(),
        expiresAt: '2027-06-01T00:00:00.000Z',
        isActive: true,
      },
    ])

    renderWithProviders(<SecurityAuditView />)
    await waitFor(() => expect(screen.getByText('Critical:')).toBeInTheDocument())

    fireEvent.click(screen.getByTestId('security-tab-rules'))
    const panel = await screen.findByTestId('suppression-rules-panel')
    expect(await within(panel).findByText('CVE-2026-0001')).toBeInTheDocument()

    // Open the edit form for the expiring rule.
    fireEvent.click(within(panel).getByRole('button', { name: /Edit rule CVE-2026-0001/i }))
    const form = await within(panel).findByTestId('rule-form')
    expect(within(form).getByTestId('form-expires')).toHaveValue('2027-06-01')

    // Blank the expiry and save: the payload must carry clearExpiresAt so the API
    // actually removes the date (expiresAt: null alone is indistinguishable from omitted).
    fireEvent.change(within(form).getByTestId('form-expires'), { target: { value: '' } })
    fireEvent.click(within(form).getByTestId('form-save'))

    await waitFor(() =>
      expect(securityApi.updateSuppressionRule).toHaveBeenCalledWith(
        'rule-1',
        expect.objectContaining({ clearExpiresAt: true, expiresAt: null })
      )
    )
  })

  it('creates a suppression rule from the inspector shortcut', async () => {
    renderWithProviders(<SecurityAuditView />)
    await waitFor(() =>
      expect(screen.getAllByTestId('security-finding-row')).toHaveLength(2)
    )

    fireEvent.click(screen.getAllByTestId('security-finding-row')[0])
    const dialog = await screen.findByRole('dialog')

    fireEvent.click(within(dialog).getByTestId('suppress-rule-button'))
    fireEvent.change(within(dialog).getByTestId('rule-reason'), {
      target: { value: 'Backported distro package, no upstream fix needed' },
    })
    fireEvent.click(within(dialog).getByTestId('create-rule-button'))

    await waitFor(() =>
      expect(securityApi.createSuppressionRule).toHaveBeenCalledWith(
        expect.objectContaining({
          matchType: 'cve',
          matchValue: 'CVE-2026-0001',
          reason: 'Backported distro package, no upstream fix needed',
        })
      )
    )

    // Regression: the confirmation used to render INSIDE the form block and vanished
    // the moment the form closed on success. It must stay visible after closing.
    const notice = await screen.findByTestId('rule-notice')
    expect(notice).toHaveTextContent('Suppression rule created')
    expect(screen.queryByTestId('suppression-rule-form')).not.toBeInTheDocument()
  })

  it('prefers fresh findings-list data over the stale per-finding mutation cache', async () => {
    // Regression: the per-finding mutation cache used to win over the refreshed
    // findings list and was never cleared, so reopening a finding after a later
    // scan (KEV auto-resurface, rule expiry, …) silently reverted the sheet to a
    // stale snapshot. The list is now the primary source; the cache is only a
    // fallback for filtered-out findings and is dropped on close.
    renderWithProviders(<SecurityAuditView />)
    await waitFor(() =>
      expect(screen.getAllByTestId('security-finding-row')).toHaveLength(2)
    )

    fireEvent.click(screen.getAllByTestId('security-finding-row')[0])
    const dialog = await screen.findByRole('dialog')

    // Ignore the finding: this populates the stale per-finding mutation cache.
    fireEvent.click(within(dialog).getByTestId('ignore-button'))
    fireEvent.change(within(dialog).getByTestId('ignore-reason-input'), {
      target: { value: 'Triaged: no action needed' },
    })
    fireEvent.click(within(dialog).getByTestId('confirm-ignore-button'))
    await waitFor(() => expect(securityApi.updateSecurityFindingStatus).toHaveBeenCalled())

    // A later scan resurfaces the finding as Open again; the list refetch returns
    // the fresh snapshot. The open sheet must follow the LIST, not the cache.
    vi.mocked(securityApi.fetchSecurityFindings).mockResolvedValue({
      items: [{ ...FINDING, status: 'Open' as const }, FINDING_2],
      totalCount: 2,
      page: 1,
      pageSize: 25,
    })
    fireEvent.click(screen.getByTitle('Refresh security audit data'))

    await waitFor(() =>
      expect(within(dialog).getByRole('button', { name: /^Ignore$/i })).toBeInTheDocument()
    )
    expect(within(dialog).queryByRole('button', { name: /Reopen/i })).not.toBeInTheDocument()
  })

  it('syncs the open inspector after a status mutation', async () => {
    renderWithProviders(<SecurityAuditView />)
    await waitFor(() =>
      expect(screen.getAllByTestId('security-finding-row')).toHaveLength(2)
    )

    fireEvent.click(screen.getAllByTestId('security-finding-row')[0])
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).queryByRole('button', { name: /Reopen/i })).not.toBeInTheDocument()

    // Simulate the server reflecting the ignore once the mutation's invalidation
    // refetches the list; the open sheet must update instead of staying stale.
    vi.mocked(securityApi.fetchSecurityFindings).mockResolvedValue({
      items: [{ ...FINDING, status: 'Ignored' as const }, FINDING_2],
      totalCount: 2,
      page: 1,
      pageSize: 25,
    })

    fireEvent.click(within(dialog).getByTestId('ignore-button'))
    fireEvent.change(within(dialog).getByTestId('ignore-reason-input'), {
      target: { value: 'Triaged: no action needed' },
    })
    fireEvent.click(within(dialog).getByTestId('confirm-ignore-button'))

    // The synced sheet now shows the Ignored state (Reopen action appears).
    await waitFor(() =>
      expect(within(dialog).getByRole('button', { name: /Reopen/i })).toBeInTheDocument()
    )
  })
})

describe('SecurityAuditSettingsCard', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(securityApi.fetchSecurityAuditSettings).mockResolvedValue({
      enabled: true,
      intervalHours: 24,
      notifyCriticalHigh: true,
      minSeverityToReport: 'Low',
      sbomScanTimeoutMinutes: 15,
    })
    vi.mocked(securityApi.updateSecurityAuditSettings).mockResolvedValue({
      enabled: false,
      intervalHours: 24,
      notifyCriticalHigh: true,
      minSeverityToReport: 'Low',
      sbomScanTimeoutMinutes: 15,
    })
  })

  it('disables toggles and Save Settings for Operator role (requires Admin)', async () => {
    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 0 } },
    })
    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth(['Operator'])}>
          <SecurityAuditSettingsCard />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    const enabledSwitch = await screen.findByRole('switch', {
      name: /Enable scheduled security audits/i,
    })
    const pushSwitch = screen.getByRole('switch', {
      name: /Push notify on critical and high findings/i,
    })
    const saveButton = screen.getByRole('button', { name: /Save Settings/i })
    const sbomTimeoutInput = screen.getByTestId('input-sbom-timeout-minutes')

    expect(enabledSwitch.closest('[title*="Requires Admin"]')).toBeInTheDocument()
    expect(pushSwitch.closest('[title*="Requires Admin"]')).toBeInTheDocument()
    expect(saveButton.closest('[title*="Requires Admin"]')).toBeInTheDocument()
    expect(sbomTimeoutInput.closest('[title*="Requires Admin"]')).toBeInTheDocument()
  })

  it('allows Admin role to toggle and save security audit settings', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const enabledSwitch = await screen.findByRole('switch', {
      name: /Enable scheduled security audits/i,
    })
    expect(enabledSwitch.closest('[title*="Requires Admin"]')).toBeNull()

    fireEvent.click(enabledSwitch)
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith({
        enabled: false,
        intervalHours: 24,
        notifyCriticalHigh: true,
        minSeverityToReport: 'Low',
        enableSbomScanning: true,
        enableK8sMisconfigScanning: true,
        enableNvdEnrichment: true,
        enableMsrcEnrichment: true,
        autoResurfaceSuppressedOnKev: true,
        sbomScanTimeoutMinutes: 15,
        sbomExtraExcludes: [],
      })
    )
    expect(await screen.findByText('Security audit settings saved.')).toBeInTheDocument()
  })

  it('saves the enhancement toggles when flipped by an Admin', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const sbomSwitch = await screen.findByRole('switch', {
      name: /Enable host SBOM scanning/i,
    })
    fireEvent.click(sbomSwitch)
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({ enableSbomScanning: false })
      )
    )
  })

  it('allows an Admin to update the SBOM scan timeout', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const input = await screen.findByTestId('input-sbom-timeout-minutes')
    expect(input.closest('[title*="Requires Admin"]')).toBeNull()
    expect(input).toHaveValue(15)

    fireEvent.change(input, { target: { value: '30' } })
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({ sbomScanTimeoutMinutes: 30 })
      )
    )
    expect(await screen.findByText('Security audit settings saved.')).toBeInTheDocument()
  })

  it('clamps out-of-range SBOM scan timeout input on submit', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const input = await screen.findByTestId('input-sbom-timeout-minutes')
    fireEvent.change(input, { target: { value: '200' } })
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({ sbomScanTimeoutMinutes: 120 })
      )
    )
  })

  it('falls back to the default SBOM scan timeout for invalid input', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const input = await screen.findByTestId('input-sbom-timeout-minutes')
    fireEvent.change(input, { target: { value: 'abc' } })
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({ sbomScanTimeoutMinutes: 15 })
      )
    )
  })

  it('saves edited global extra SBOM exclude patterns', async () => {
    vi.mocked(securityApi.fetchSecurityAuditSettings).mockResolvedValue({
      enabled: true,
      intervalHours: 24,
      notifyCriticalHigh: true,
      minSeverityToReport: 'Low',
      sbomScanTimeoutMinutes: 15,
      sbomExtraExcludes: ['./seeded/**'],
    })

    renderWithProviders(<SecurityAuditSettingsCard />)

    const textarea = await screen.findByTestId('input-sbom-extra-excludes')
    expect(textarea).toHaveValue('./seeded/**')

    // One glob per line; blank lines and surrounding whitespace are dropped.
    fireEvent.change(textarea, { target: { value: './seeded/**\n./data/custom/**\n\n' } })
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({
          sbomExtraExcludes: ['./seeded/**', './data/custom/**'],
        })
      )
    )
    expect(await screen.findByText('Security audit settings saved.')).toBeInTheDocument()
  })

  it('blocks saving invalid global extra SBOM exclude patterns', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const textarea = await screen.findByTestId('input-sbom-extra-excludes')
    fireEvent.change(textarea, { target: { value: '/abs/path/**\nC:\\foo\\**' } })
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    // Client-side validation blocks the request entirely (persisted value untouched).
    expect(securityApi.updateSecurityAuditSettings).not.toHaveBeenCalled()
    const notice = await screen.findByTestId('security-settings-notice')
    expect(notice).toHaveTextContent('Invalid SBOM exclude pattern(s)')
    expect(notice).toHaveTextContent('/abs/path/**')
    expect(notice).toHaveTextContent('C:/foo/**')
  })

  it('disables the global excludes textarea for Operator role (requires Admin)', async () => {
    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 0 } },
    })
    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth(['Operator'])}>
          <SecurityAuditSettingsCard />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    const textarea = await screen.findByTestId('input-sbom-extra-excludes')
    expect(textarea.closest('[title*="Requires Admin"]')).toBeInTheDocument()
  })
})
describe('VulnerabilityInspectorSheet transient state across refetches', () => {
  // Regression coverage: SecurityAuditView syncs the open sheet to a REFRESHED
  // list object on every findings refetch (same id, new reference). Transient
  // state (rule-confirmation banner, in-progress ignore/rule form input) must
  // survive that reference change and only reset when the finding ID changes.
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(securityApi.updateSecurityFindingStatus).mockImplementation(async (id, status) => ({
      ...FINDING,
      id,
      status,
    }))
    vi.mocked(securityApi.createSuppressionRule).mockResolvedValue({
      rule: {
        id: 'rule-1',
        matchType: 'cve',
        matchValue: 'CVE-2026-0001',
        assetId: null,
        reason: 'test',
        createdBy: 'Test Admin',
        createdAt: new Date().toISOString(),
        expiresAt: null,
        isActive: true,
      },
      suppressedFindings: 1,
    })
  })

  function inspectorElement(finding: SecurityFindingDto | null, queryClient: QueryClient): ReactElement {
    return (
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth()}>
          <VulnerabilityInspectorSheet finding={finding} open onClose={vi.fn()} />
        </AuthContext.Provider>
      </QueryClientProvider>
    )
  }

  function freshQueryClient(): QueryClient {
    return new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
  }

  it('keeps the rule-creation notice when the same finding id arrives with a new object reference', async () => {
    const queryClient = freshQueryClient()
    const { rerender } = render(inspectorElement(FINDING, queryClient))

    fireEvent.click(screen.getByTestId('suppress-rule-button'))
    const form = await screen.findByTestId('suppression-rule-form')
    fireEvent.change(within(form).getByTestId('rule-reason'), {
      target: { value: 'Backported distro package' },
    })
    fireEvent.click(within(form).getByTestId('create-rule-button'))

    const notice = await screen.findByTestId('rule-notice')
    expect(notice).toHaveTextContent('Suppression rule created')

    // Production sync: a findings refetch replaces the sheet's finding object
    // (same id, NEW reference). The confirmation banner must survive.
    rerender(inspectorElement({ ...FINDING }, queryClient))

    expect(screen.getByTestId('rule-notice')).toBeInTheDocument()
    expect(screen.queryByTestId('suppression-rule-form')).not.toBeInTheDocument()
  })

  it('keeps in-progress ignore and rule form input across a same-id object refresh', async () => {
    const queryClient = freshQueryClient()
    const { rerender } = render(inspectorElement(FINDING, queryClient))

    // Start the ignore flow with a draft reason.
    fireEvent.click(screen.getByTestId('ignore-button'))
    fireEvent.change(screen.getByTestId('ignore-reason-input'), {
      target: { value: 'draft ignore reason' },
    })

    // Also open the suppression-rule form with a draft reason.
    fireEvent.click(screen.getByTestId('suppress-rule-button'))
    const form = await screen.findByTestId('suppression-rule-form')
    fireEvent.change(within(form).getByTestId('rule-reason'), {
      target: { value: 'draft rule reason' },
    })

    // Same finding id, refreshed object reference.
    rerender(inspectorElement({ ...FINDING }, queryClient))

    expect(screen.getByTestId('ignore-reason-input')).toHaveValue('draft ignore reason')
    const stillOpen = screen.getByTestId('suppression-rule-form')
    expect(within(stillOpen).getByTestId('rule-reason')).toHaveValue('draft rule reason')
  })

  it('still resets transient state when switching to a different finding id', async () => {
    const otherFinding: SecurityFindingDto = { ...FINDING, id: 'finding-2', cveId: 'CVE-2026-0002' }
    const queryClient = freshQueryClient()
    const { rerender } = render(inspectorElement(FINDING, queryClient))

    fireEvent.click(screen.getByTestId('suppress-rule-button'))
    const form = await screen.findByTestId('suppression-rule-form')
    fireEvent.change(within(form).getByTestId('rule-reason'), {
      target: { value: 'draft for finding-1' },
    })

    // Switching findings MUST reset the transient flows.
    rerender(inspectorElement(otherFinding, queryClient))
    expect(screen.queryByTestId('suppression-rule-form')).not.toBeInTheDocument()

    fireEvent.click(screen.getByTestId('suppress-rule-button'))
    const freshForm = await screen.findByTestId('suppression-rule-form')
    expect(within(freshForm).getByTestId('rule-reason')).toHaveValue('')
    // Prefill tracks the new finding's CVE id.
    expect(within(freshForm).getByTestId('rule-match-value')).toHaveValue('CVE-2026-0002')
  })
})
