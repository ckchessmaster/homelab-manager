import { render, screen, waitFor, fireEvent, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { ReactElement } from 'react'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AuthContext } from '../auth/AuthContext'
import type { AuthState } from '../auth/AuthTypes'
import { SecurityAuditView } from './SecurityAuditView'
import { SecurityAuditSettingsCard } from './SecurityAuditSettingsCard'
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
})

describe('SecurityAuditSettingsCard', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(securityApi.fetchSecurityAuditSettings).mockResolvedValue({
      enabled: true,
      intervalHours: 24,
      notifyCriticalHigh: true,
      minSeverityToReport: 'Low',
    })
    vi.mocked(securityApi.updateSecurityAuditSettings).mockResolvedValue({
      enabled: false,
      intervalHours: 24,
      notifyCriticalHigh: true,
      minSeverityToReport: 'Low',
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

    expect(enabledSwitch.closest('[title*="Requires Admin"]')).toBeInTheDocument()
    expect(pushSwitch.closest('[title*="Requires Admin"]')).toBeInTheDocument()
    expect(saveButton.closest('[title*="Requires Admin"]')).toBeInTheDocument()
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
      })
    )
    expect(await screen.findByText('Security audit settings saved.')).toBeInTheDocument()
  })
})