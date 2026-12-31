import { render, screen, fireEvent, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AuthContext } from '../auth/AuthContext'
import type { AuthState } from '../auth/AuthTypes'
import { HostOsInventoryDrawer } from './HostOsInventoryDrawer'
import * as securityApi from '../../api/security'
import type { HostSbomStatusDto, HostOsInventoryResponse } from '../../api/security'

vi.mock('../../api/security', async () => {
  const actual = await vi.importActual<typeof import('../../api/security')>('../../api/security')
  return {
    ...actual,
    fetchHostOsInventory: vi.fn(),
    collectHostOsInventory: vi.fn(),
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

function renderDrawer(roles: AuthState['roles'] = ['Admin']) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  })
  return render(
    <QueryClientProvider client={queryClient}>
      <AuthContext.Provider value={createMockAuth(roles)}>
        <HostOsInventoryDrawer host={HOST} onClose={vi.fn()} />
      </AuthContext.Provider>
    </QueryClientProvider>
  )
}

const HOST: HostSbomStatusDto = {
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
  lastOsInventoryAt: new Date(Date.now() - 3600_000).toISOString(),
  osInventoryPackageCount: 2,
}

function inventoryResponse(overrides?: Partial<HostOsInventoryResponse>): HostOsInventoryResponse {
  return {
    hostId: 'host-1',
    hostname: 'kube-host-01',
    lastInventoryAt: new Date(Date.now() - 3600_000).toISOString(),
    sources: ['dpkg', 'apt'],
    packageCount: 3,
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
      {
        name: 'nginx',
        version: '1.24.0',
        publisher: 'Ubuntu',
        architecture: 'amd64',
        source: 'apt',
        installDate: new Date().toISOString(),
      },
    ],
    totalCount: 3,
    page: 1,
    pageSize: 50,
    ...overrides,
  }
}

describe('HostOsInventoryDrawer', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(securityApi.fetchHostOsInventory).mockResolvedValue(inventoryResponse())
    vi.mocked(securityApi.collectHostOsInventory).mockResolvedValue({
      dispatched: true,
      message: 'OS inventory collection dispatched.',
    })
  })

  it('requests the inventory with includePackages and renders the summary + package table', async () => {
    renderDrawer()

    await waitFor(() => expect(securityApi.fetchHostOsInventory).toHaveBeenCalled())
    const firstCall = vi.mocked(securityApi.fetchHostOsInventory).mock.calls.at(-1)
    expect(firstCall?.[0]).toBe('host-1')
    expect(firstCall?.[1]).toMatchObject({ includePackages: true, page: 1, pageSize: 50 })

    const rows = await screen.findAllByTestId('inventory-package-row')
    expect(rows).toHaveLength(3)
    expect(screen.getByText('openssl')).toBeInTheDocument()
    expect(screen.getByTestId('inventory-source-dpkg')).toBeInTheDocument()
    expect(screen.getByTestId('inventory-source-apt')).toBeInTheDocument()
    expect(screen.getByTestId('inventory-last-at')).toBeInTheDocument()
  })

  it('shows the stale indicator and collection warnings', async () => {
    vi.mocked(securityApi.fetchHostOsInventory).mockResolvedValue(
      inventoryResponse({
        isStale: true,
        warnings: ['dpkg database lock timeout on one source'],
      })
    )

    renderDrawer()

    expect(await screen.findByTestId('inventory-stale-badge')).toHaveTextContent('Stale')
    expect(screen.getByTestId('inventory-warnings')).toHaveTextContent(
      'dpkg database lock timeout on one source'
    )
  })

  it('passes the debounced search term to the inventory query', async () => {
    renderDrawer()
    await screen.findAllByTestId('inventory-package-row')

    fireEvent.change(screen.getByTestId('inventory-search-input'), {
      target: { value: 'nginx' },
    })

    await waitFor(
      () => {
        const lastCall = vi.mocked(securityApi.fetchHostOsInventory).mock.calls.at(-1)
        expect(lastCall?.[1]?.search).toBe('nginx')
      },
      { timeout: 3000 }
    )
  })

  it('filters by source and resets to page 1', async () => {
    // totalCount 60 with pageSize 50 -> 2 pages so Next is enabled.
    vi.mocked(securityApi.fetchHostOsInventory).mockResolvedValue(inventoryResponse({ totalCount: 60 }))
    renderDrawer()
    await screen.findAllByTestId('inventory-package-row')

    // Move to page 2 first so the source filter must reset it.
    fireEvent.click(screen.getByTestId('inventory-next-page'))
    await waitFor(() => expect(screen.getByTestId('inventory-page-label')).toHaveTextContent('Page 2'))

    fireEvent.change(screen.getByTestId('inventory-source-filter'), {
      target: { value: 'apt' },
    })

    await waitFor(() => {
      const lastCall = vi.mocked(securityApi.fetchHostOsInventory).mock.calls.at(-1)
      expect(lastCall?.[1]?.source).toBe('apt')
      expect(lastCall?.[1]?.page).toBe(1)
    })
    expect(screen.getByTestId('inventory-page-label')).toHaveTextContent('Page 1')
  })

  it('paginates the package list', async () => {
    // totalCount 60 with pageSize 50 -> 2 pages so Next is enabled.
    vi.mocked(securityApi.fetchHostOsInventory)
      .mockResolvedValueOnce(inventoryResponse({ totalCount: 60, page: 1 }))
      .mockResolvedValue(inventoryResponse({ totalCount: 60, page: 2 }))

    renderDrawer()
    await screen.findAllByTestId('inventory-package-row')

    fireEvent.click(screen.getByTestId('inventory-next-page'))

    await waitFor(() => {
      const lastCall = vi.mocked(securityApi.fetchHostOsInventory).mock.calls.at(-1)
      expect(lastCall?.[1]?.page).toBe(2)
    })
    expect(await screen.findByTestId('inventory-page-label')).toHaveTextContent('Page 2 of 2')
  })

  it('dispatches Refresh Inventory (Operator) with a pending state', async () => {
    let resolveCollect: ((value: { dispatched: boolean; message: string }) => void) | undefined
    vi.mocked(securityApi.collectHostOsInventory).mockReturnValue(
      new Promise((resolve) => {
        resolveCollect = resolve
      })
    )

    renderDrawer()
    await screen.findAllByTestId('inventory-package-row')

    const refreshButton = screen.getByTestId('inventory-refresh')
    fireEvent.click(refreshButton)

    await waitFor(() => expect(securityApi.collectHostOsInventory).toHaveBeenCalledWith('host-1'))
    // Pending state while the dispatch is in flight.
    expect(refreshButton).toHaveTextContent('Refreshing…')

    resolveCollect?.({ dispatched: true, message: 'OS inventory collection dispatched.' })
    expect(await screen.findByTestId('inventory-notice')).toHaveTextContent(
      'OS inventory collection dispatched.'
    )
  })

  it('hides the Refresh Inventory action for Viewer role', async () => {
    renderDrawer(['Viewer'])
    await screen.findAllByTestId('inventory-package-row')

    expect(screen.queryByTestId('inventory-refresh')).not.toBeInTheDocument()
    // The drawer itself stays read-only visible for Viewers.
    expect(within(screen.getByRole('dialog')).getByText('OS Inventory (Tier 1)')).toBeInTheDocument()
  })
})