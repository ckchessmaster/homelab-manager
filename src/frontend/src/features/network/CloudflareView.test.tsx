import { render, screen, fireEvent, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { CloudflareView } from './CloudflareView'
import * as cloudflareApi from '../../api/cloudflare'

vi.mock('../auth/useAuthUser', () => ({
  useAuthUser: () => ({
    isAuthenticated: true,
    isAdmin: true,
    isOperator: true,
    isViewer: true,
    authMode: 'api_key',
  }),
}))

vi.mock('../../api/cloudflare', async () => {
  const actual = await vi.importActual<typeof cloudflareApi>('../../api/cloudflare')
  return {
    ...actual,
    fetchCloudflareConfig: vi.fn(),
    fetchCloudflareZones: vi.fn(),
    fetchCloudflareZoneStatus: vi.fn(),
    fetchCloudflareDnsRecords: vi.fn(),
    syncCloudflareZone: vi.fn(),
    createCloudflareDnsRecord: vi.fn(),
    updateCloudflareDnsRecord: vi.fn(),
    deleteCloudflareDnsRecord: vi.fn(),
    purgeCloudflareCache: vi.fn(),
  }
})

const mockZone: cloudflareApi.CloudflareZoneDto = {
  id: 'z-db-1',
  zoneId: 'zone-1',
  name: 'example.com',
  status: 'active',
  planName: 'Free Website',
  enabled: true,
  expectedTargetIps: [],
  expectedExposureOverrides: {},
  sslMode: 'strict',
  certExpiresAt: '2027-03-01T00:00:00Z',
  edgeMetrics: { sourceStatus: 'ok', requests24h: 1200, cacheHitPercent: 75 },
  lastSyncedAt: '2026-12-26T12:00:00Z',
  recordCount: 2,
  proxiedCount: 1,
}

const mockRecords: cloudflareApi.CloudflareDnsRecordDto[] = [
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
]

function renderView() {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <QueryClientProvider client={qc}>
      <CloudflareView />
    </QueryClientProvider>
  )
}

describe('CloudflareView', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(cloudflareApi.fetchCloudflareConfig).mockResolvedValue({
      hasApiToken: true,
      apiTokenMasked: '••••••••',
      syncIntervalMinutes: 60,
      tokenScopes: [],
    })
    vi.mocked(cloudflareApi.fetchCloudflareZones).mockResolvedValue([mockZone])
    vi.mocked(cloudflareApi.fetchCloudflareZoneStatus).mockResolvedValue({
      zoneId: 'zone-1',
      name: 'example.com',
      status: 'active',
      enabled: true,
      sslMode: 'strict',
      certDaysRemaining: 64,
      edgeMetrics: mockZone.edgeMetrics,
      totalRecords: 2,
      proxiedRecords: 1,
      dnsOnlyRecords: 1,
    })
    vi.mocked(cloudflareApi.fetchCloudflareDnsRecords).mockResolvedValue(mockRecords)
    vi.mocked(cloudflareApi.syncCloudflareZone).mockResolvedValue({
      zoneId: 'zone-1',
      zoneName: 'example.com',
      recordCount: 2,
      snapshotCreated: true,
      deduplicated: false,
      sourceStatus: 'ok',
    })
    vi.mocked(cloudflareApi.updateCloudflareDnsRecord).mockResolvedValue({
      ...mockRecords[1],
      proxied: true,
    })
    vi.mocked(cloudflareApi.createCloudflareDnsRecord).mockResolvedValue({
      id: 'r3',
      name: 'docs.example.com',
      type: 'CNAME',
      content: 'app.example.com',
      ttl: 1,
      proxied: true,
      proxiable: true,
    })
    vi.mocked(cloudflareApi.deleteCloudflareDnsRecord).mockResolvedValue(undefined)
  })

  it('renders KPI strip, DNS records, syncs zone, toggles proxy, adds and deletes records', async () => {
    renderView()

    await waitFor(() => {
      expect(screen.getAllByText('app.example.com').length).toBeGreaterThan(0)
    })

    // Sync Now
    fireEvent.click(screen.getByRole('button', { name: /Sync Now/i }))
    await waitFor(() => {
      expect(cloudflareApi.syncCloudflareZone).toHaveBeenCalledWith('zone-1')
    })

    // Toggle proxy pill on vpn.example.com (DNS-only -> Proxied)
    fireEvent.click(screen.getAllByRole('button', { name: 'DNS-only' })[0])
    await waitFor(() => {
      expect(cloudflareApi.updateCloudflareDnsRecord).toHaveBeenCalledWith(
        'zone-1',
        'r2',
        expect.objectContaining({ name: 'vpn.example.com', proxied: true })
      )
    })

    // Add Record modal flow
    fireEvent.click(screen.getByRole('button', { name: /Add Record/i }))
    fireEvent.change(screen.getByPlaceholderText(/sub\.example\.com/i), {
      target: { value: 'docs.example.com' },
    })
    fireEvent.change(screen.getByPlaceholderText('203.0.113.10'), {
      target: { value: '203.0.113.20' },
    })
    fireEvent.click(screen.getByRole('button', { name: 'Create Record' }))
    await waitFor(() => {
      expect(cloudflareApi.createCloudflareDnsRecord).toHaveBeenCalledWith(
        'zone-1',
        expect.objectContaining({ name: 'docs.example.com', content: '203.0.113.20' })
      )
    })

    // Delete Record confirmation modal flow
    fireEvent.click(screen.getAllByRole('button', { name: 'Delete vpn.example.com' })[0])
    fireEvent.click(screen.getByRole('button', { name: 'Delete Record' }))
    await waitFor(() => {
      expect(cloudflareApi.deleteCloudflareDnsRecord).toHaveBeenCalledWith('zone-1', 'r2')
    })
  })

  it('shows error alerts instead of unhandled rejections when Sync Now or Proxy toggle fail', async () => {
    vi.mocked(cloudflareApi.syncCloudflareZone).mockRejectedValueOnce(new Error('Sync endpoint 502'))
    vi.mocked(cloudflareApi.updateCloudflareDnsRecord).mockRejectedValueOnce(new Error('Proxy update denied'))

    renderView()

    await waitFor(() => {
      expect(screen.getAllByText('vpn.example.com').length).toBeGreaterThan(0)
    })

    // Sync Now failure -> rose alert toast
    fireEvent.click(screen.getByRole('button', { name: /Sync Now/i }))
    await waitFor(() => {
      expect(screen.getByRole('alert')).toHaveTextContent('Sync endpoint 502')
    })

    // Inline Proxy pill failure -> rose alert toast
    fireEvent.click(screen.getAllByRole('button', { name: 'DNS-only' })[0])
    await waitFor(() => {
      expect(screen.getByRole('alert')).toHaveTextContent('Proxy update denied')
    })
  })

  it('shows error alert when Sync Now returns unsuccessful status', async () => {
    vi.mocked(cloudflareApi.syncCloudflareZone).mockResolvedValueOnce({
      zoneId: 'zone-1',
      zoneName: 'example.com',
      recordCount: 0,
      snapshotCreated: false,
      deduplicated: false,
      sourceStatus: 'unavailable',
      message: 'Cloudflare API unavailable',
    })

    renderView()

    await waitFor(() => {
      expect(screen.getAllByText('app.example.com').length).toBeGreaterThan(0)
    })

    fireEvent.click(screen.getByRole('button', { name: /Sync Now/i }))
    await waitFor(() => {
      expect(screen.getByRole('alert')).toHaveTextContent('Cloudflare API unavailable')
    })
  })

  it('submits both files and hosts when mixed URLs and hostnames are entered in Purge Cache modal', async () => {
    vi.mocked(cloudflareApi.purgeCloudflareCache).mockResolvedValueOnce({
      success: true,
      scope: 'files+hosts',
      itemCount: 2,
      message: 'Purged',
    })

    renderView()

    await waitFor(() => {
      expect(screen.getAllByText('app.example.com').length).toBeGreaterThan(0)
    })

    fireEvent.click(screen.getByRole('button', { name: /Purge Cache/i }))
    fireEvent.click(screen.getByRole('button', { name: /Specific URLs \/ Hosts/i }))
    fireEvent.change(screen.getByPlaceholderText(/assets\/app\.js/i), {
      target: { value: 'https://example.com/app.js\napp.example.com' },
    })
    const submitButtons = screen.getAllByRole('button', { name: 'Purge Cache' })
    fireEvent.click(submitButtons[submitButtons.length - 1])

    await waitFor(() => {
      expect(cloudflareApi.purgeCloudflareCache).toHaveBeenCalledWith('zone-1', {
        purgeEverything: false,
        files: ['https://example.com/app.js'],
        hosts: ['app.example.com'],
      })
    })
  })
})
