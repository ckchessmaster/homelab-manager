import { render, screen, fireEvent, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { NetworkOverviewView } from './NetworkOverviewView'
import * as cloudflareApi from '../../api/cloudflare'

const { authState } = vi.hoisted(() => ({
  authState: {
    isAuthenticated: true,
    isAdmin: true,
    isOperator: true,
    isViewer: true,
    authMode: 'api_key',
  },
}))

vi.mock('../auth/useAuthUser', () => ({
  useAuthUser: () => authState,
}))

vi.mock('../../api/cloudflare', async () => {
  const actual = await vi.importActual<typeof cloudflareApi>('../../api/cloudflare')
  return {
    ...actual,
    fetchNetworkOverview: vi.fn(),
    fetchCloudflareZones: vi.fn(),
    updateCloudflareZone: vi.fn(),
  }
})

const mockOverview: cloudflareApi.NetworkOverviewDto = {
  cloudflare: {
    layer: 'Cloudflare Edge',
    status: 'ok',
    headline: '1 Zone(s) · 4 DNS Records',
    metrics: { Zones: '1', Proxied: '2', 'DNS-only': '2', 'Drift Findings': '2' },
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
    metrics: { 'K8s Clusters': '1', Ingresses: 'ok', 'UniFi Controllers': '1', 'UniFi Devices': '3' },
  },
  driftAudit: {
    generatedAt: '2026-12-26T12:00:00Z',
    detectedWanIp: '203.0.113.10',
    sourceStatuses: {
      cloudflare: { status: 'ok', message: '1 zone loaded' },
      opnsenseWan: { status: 'ok', message: '203.0.113.10' },
      opnsenseFilterRules: { status: 'ok', message: 'ok' },
      opnsenseNat: { status: 'unsupported', message: 'd_nat missing' },
      opnsenseWireGuard: { status: 'ok', message: 'ok' },
      kubernetes: { status: 'ok', message: '3 ingresses' },
    },
    findings: [
      {
        id: 'f1',
        zoneId: 'z1',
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
      {
        id: 'f2',
        zoneId: 'z1',
        zoneName: 'example.com',
        category: 'target_mismatch',
        severity: 'warning',
        hostname: 'old.example.com',
        recordType: 'A',
        currentTarget: '198.51.100.5',
        expectedTarget: '203.0.113.10',
        proxied: false,
        evidence: 'Record IP does not match detected OPNsense WAN IP.',
        recommendation: 'Update DNS target or add the intended IP to zone expected target overrides.',
      },
    ],
  },
}

const mockZone: cloudflareApi.CloudflareZoneDto = {
  id: 'z-db-1',
  zoneId: 'z1',
  name: 'example.com',
  status: 'active',
  planName: 'Free Website',
  enabled: true,
  expectedTargetIps: ['203.0.113.10'],
  expectedExposureOverrides: { 'ha.example.com': 'internal_only' },
  sslMode: 'strict',
  certExpiresAt: '2027-03-01T00:00:00Z',
  edgeMetrics: null,
  lastSyncedAt: '2026-12-26T12:00:00Z',
  recordCount: 4,
  proxiedCount: 2,
}

function renderView(onSelect?: (hostname: string) => void) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <QueryClientProvider client={qc}>
      <NetworkOverviewView onSelectFindingHostname={onSelect} />
    </QueryClientProvider>
  )
}

async function waitForOverview() {
  await waitFor(() => {
    expect(screen.getByText('Cloudflare Edge')).toBeInTheDocument()
  })
}

describe('NetworkOverviewView', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    authState.isAuthenticated = true
    authState.isAdmin = true
    authState.isOperator = true
    authState.isViewer = true
    authState.authMode = 'api_key'
    vi.mocked(cloudflareApi.fetchNetworkOverview).mockResolvedValue(mockOverview)
    vi.mocked(cloudflareApi.fetchCloudflareZones).mockResolvedValue([mockZone])
    vi.mocked(cloudflareApi.updateCloudflareZone).mockResolvedValue(mockZone)
  })

  it('renders 3-layer traffic path, source status chips, and filters findings by category', async () => {
    renderView()
    await waitForOverview()

    expect(screen.getByText('OPNsense Firewall')).toBeInTheDocument()
    expect(screen.getByText('UniFi & Kubernetes')).toBeInTheDocument()
    expect(screen.getByText('NAT / DNAT: unsupported')).toBeInTheDocument()
    expect(screen.getAllByText('vpn.example.com').length).toBeGreaterThan(0)
    expect(screen.getAllByText('old.example.com').length).toBeGreaterThan(0)

    // Orphaned chip must no longer exist
    expect(screen.queryByText(/Orphaned/i)).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Proxy Warning (1)' }))
    expect(screen.getAllByText('vpn.example.com').length).toBeGreaterThan(0)
    expect(screen.queryByText('old.example.com')).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Target Mismatch (1)' }))
    expect(screen.getAllByText('old.example.com').length).toBeGreaterThan(0)
    expect(screen.queryByText('vpn.example.com')).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'All (2)' }))
    expect(screen.getAllByText('vpn.example.com').length).toBeGreaterThan(0)
    expect(screen.getAllByText('old.example.com').length).toBeGreaterThan(0)
  })

  it('View DNS invokes onSelectFindingHostname from both the desktop row and mobile card actions', async () => {
    const onSelect = vi.fn()
    renderView(onSelect)
    await waitForOverview()

    // jsdom renders the desktop table and the mobile card stack; both carry discrete action buttons.
    const viewDnsButtons = screen.getAllByRole('button', { name: 'View DNS for vpn.example.com' })
    expect(viewDnsButtons.length).toBeGreaterThanOrEqual(2)

    fireEvent.click(viewDnsButtons[0])
    fireEvent.click(viewDnsButtons[viewDnsButtons.length - 1])
    expect(onSelect).toHaveBeenCalledWith('vpn.example.com')
    expect(onSelect).toHaveBeenCalledTimes(2)
  })

  it('Ignore sends merged expectedExposureOverrides without touching enabled/expectedTargetIps', async () => {
    renderView()
    await waitForOverview()

    fireEvent.click(screen.getAllByRole('button', { name: 'Ignore vpn.example.com' })[0])

    await waitFor(() => {
      expect(cloudflareApi.updateCloudflareZone).toHaveBeenCalledWith('z1', {
        expectedExposureOverrides: {
          'ha.example.com': 'internal_only',
          'vpn.example.com': 'ignored',
        },
      })
    })

    const [, request] = vi.mocked(cloudflareApi.updateCloudflareZone).mock.calls[0]
    expect(request).not.toHaveProperty('enabled')
    expect(request).not.toHaveProperty('expectedTargetIps')

    expect(await screen.findByRole('status')).toHaveTextContent('Ignoring vpn.example.com')
  })

  it('Ignore surfaces an alert banner when the API call fails', async () => {
    vi.mocked(cloudflareApi.updateCloudflareZone).mockRejectedValue(new Error('zone update failed'))
    renderView()
    await waitForOverview()

    fireEvent.click(screen.getAllByRole('button', { name: 'Ignore vpn.example.com' })[0])

    expect(await screen.findByRole('alert')).toHaveTextContent('zone update failed')
  })

  it('Classify opens the dialog, saves the selected mode, and shows a toast', async () => {
    renderView()
    await waitForOverview()

    fireEvent.click(screen.getAllByRole('button', { name: 'Classify vpn.example.com' })[0])

    const dialog = await screen.findByRole('dialog')
    expect(dialog).toHaveTextContent('Classify Finding')
    expect(dialog).toHaveTextContent('vpn.example.com')
    expect(dialog).toHaveTextContent('example.com')

    const modeSelect = within(dialog).getByLabelText('Exposure Classification')
    fireEvent.change(modeSelect, { target: { value: 'external' } })

    fireEvent.click(within(dialog).getByRole('button', { name: 'Save Classification' }))

    await waitFor(() => {
      expect(cloudflareApi.updateCloudflareZone).toHaveBeenCalledWith('z1', {
        expectedExposureOverrides: {
          'ha.example.com': 'internal_only',
          'vpn.example.com': 'external',
        },
      })
    })
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(await screen.findByRole('status')).toHaveTextContent('Classified vpn.example.com as "external"')
  })

  it('Classify dialog preserves zone settings by omitting enabled and expectedTargetIps', async () => {
    renderView()
    await waitForOverview()

    fireEvent.click(screen.getAllByRole('button', { name: 'Classify old.example.com' })[0])
    const dialog = await screen.findByRole('dialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Save Classification' }))

    await waitFor(() => {
      expect(cloudflareApi.updateCloudflareZone).toHaveBeenCalledTimes(1)
    })
    const [, request] = vi.mocked(cloudflareApi.updateCloudflareZone).mock.calls[0]
    expect(request).not.toHaveProperty('enabled')
    expect(request).not.toHaveProperty('expectedTargetIps')
    // Default classification when no override exists yet is "ignored"
    expect(request.expectedExposureOverrides).toMatchObject({ 'old.example.com': 'ignored' })
  })

  it('consecutive triage actions on different findings never drop the earlier override', async () => {
    // Simulate server semantics: PATCH replaces the whole expectedExposureOverrides map, and
    // zone refetches are slow — the second merge must come from the cache the first mutation
    // updated synchronously (setQueryData) and only settles after reconciliation.
    let serverOverrides: Record<string, string> = { 'ha.example.com': 'internal_only' }
    vi.mocked(cloudflareApi.fetchCloudflareZones).mockImplementation(async () => {
      // Deliberately slower than any second action could arrive after the first PATCH settles.
      await new Promise((resolve) => setTimeout(resolve, 300))
      return [{ ...mockZone, expectedExposureOverrides: { ...serverOverrides } }]
    })
    vi.mocked(cloudflareApi.updateCloudflareZone).mockImplementation(async (_zoneId, req) => {
      serverOverrides = { ...serverOverrides, ...(req.expectedExposureOverrides ?? {}) }
      return { ...mockZone, expectedExposureOverrides: { ...serverOverrides } }
    })

    renderView()
    await waitForOverview()

    // First triage: ignore vpn.example.com (wait for zones to load so the button enables).
    const ignoreVpn = screen.getAllByRole('button', { name: 'Ignore vpn.example.com' })[0]
    await waitFor(() => expect(ignoreVpn).toBeEnabled())
    fireEvent.click(ignoreVpn)
    // Toast only appears once the mutation has fully settled (cache reconciled).
    await screen.findByRole('status')

    // Second triage immediately after: old.example.com must merge on top of the first override.
    const ignoreOld = screen.getAllByRole('button', { name: 'Ignore old.example.com' })[0]
    await waitFor(() => expect(ignoreOld).toBeEnabled())
    fireEvent.click(ignoreOld)
    await waitFor(() => {
      expect(cloudflareApi.updateCloudflareZone).toHaveBeenCalledTimes(2)
    })

    const [, secondRequest] = vi.mocked(cloudflareApi.updateCloudflareZone).mock.calls[1]
    expect(secondRequest.expectedExposureOverrides).toEqual({
      'ha.example.com': 'internal_only',
      'vpn.example.com': 'ignored',
      'old.example.com': 'ignored',
    })
  })

  it('renders without crashing and disables triage when the zones payload is not an array', async () => {
    // E2E catch-all mocks (and some proxy/error responses) can resolve to a non-array body.
    vi.mocked(cloudflareApi.fetchCloudflareZones).mockResolvedValue({} as unknown as cloudflareApi.CloudflareZoneDto[])
    renderView()
    await waitForOverview()

    expect(screen.getAllByText('vpn.example.com').length).toBeGreaterThan(0)
    const ignoreButtons = screen.getAllByRole('button', { name: /^Ignore/ })
    expect(ignoreButtons.length).toBeGreaterThan(0)
    ignoreButtons.forEach((btn) => expect(btn).toBeDisabled())
  })

  it('Viewer role sees View DNS but not Classify or Ignore', async () => {
    authState.isOperator = false
    authState.isAdmin = false
    const onSelect = vi.fn()
    renderView(onSelect)
    await waitForOverview()

    expect(screen.getAllByRole('button', { name: 'View DNS for vpn.example.com' }).length).toBeGreaterThan(0)
    expect(screen.queryAllByRole('button', { name: /^Classify/ })).toHaveLength(0)
    expect(screen.queryAllByRole('button', { name: /^Ignore/ })).toHaveLength(0)

    fireEvent.click(screen.getAllByRole('button', { name: 'View DNS for vpn.example.com' })[0])
    expect(onSelect).toHaveBeenCalledWith('vpn.example.com')
  })
})