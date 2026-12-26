import { render, screen, fireEvent, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { NetworkOverviewView } from './NetworkOverviewView'
import * as cloudflareApi from '../../api/cloudflare'

vi.mock('../../api/cloudflare', async () => {
  const actual = await vi.importActual<typeof cloudflareApi>('../../api/cloudflare')
  return {
    ...actual,
    fetchNetworkOverview: vi.fn(),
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
        category: 'orphaned_dns',
        severity: 'info',
        hostname: 'old.example.com',
        recordType: 'A',
        currentTarget: '203.0.113.10',
        expectedTarget: null,
        proxied: false,
        evidence: 'No matching ingress.',
        recommendation: 'Review or remove record.',
      },
    ],
  },
}

describe('NetworkOverviewView', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(cloudflareApi.fetchNetworkOverview).mockResolvedValue(mockOverview)
  })

  it('renders 3-layer traffic path, source status chips, filters findings, and navigates on click', async () => {
    const onSelect = vi.fn()
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    render(
      <QueryClientProvider client={qc}>
        <NetworkOverviewView onSelectFindingHostname={onSelect} />
      </QueryClientProvider>
    )

    await waitFor(() => {
      expect(screen.getByText('Cloudflare Edge')).toBeInTheDocument()
    })
    expect(screen.getByText('OPNsense Firewall')).toBeInTheDocument()
    expect(screen.getByText('UniFi & Kubernetes')).toBeInTheDocument()
    expect(screen.getByText('NAT / DNAT: unsupported')).toBeInTheDocument()
    expect(screen.getAllByText('vpn.example.com').length).toBeGreaterThan(0)
    expect(screen.getAllByText('old.example.com').length).toBeGreaterThan(0)

    fireEvent.click(screen.getByRole('button', { name: 'Proxy Warning (1)' }))
    expect(screen.getAllByText('vpn.example.com').length).toBeGreaterThan(0)
    expect(screen.queryByText('old.example.com')).not.toBeInTheDocument()

    fireEvent.click(screen.getAllByText('vpn.example.com')[0])
    expect(onSelect).toHaveBeenCalledWith('vpn.example.com')
  })
})
