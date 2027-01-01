import { fireEvent, render, screen } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AuthContext } from '../auth/AuthContext'
import type { AuthState } from '../auth/AuthTypes'
import { HostTable } from './HostTable'
import { useHosts } from './useHosts'
import type { Host } from '../../api/hosts'

// ---------------------------------------------------------------------------
// Module mocks: keep HostTable's import graph inert so the test can drive the
// hosts query data directly and observe what the details drawer receives.
// ---------------------------------------------------------------------------

vi.mock('./useHosts', async () => {
  const actual = await vi.importActual<typeof import('./useHosts')>('./useHosts')
  return {
    ...actual,
    useHosts: vi.fn(),
  }
})

vi.mock('../security/useSecurityAudit', async () => {
  const actual = await vi.importActual<typeof import('../security/useSecurityAudit')>(
    '../security/useSecurityAudit'
  )
  return {
    ...actual,
    useSecurityAssetSummaries: vi.fn(() => ({ data: undefined })),
  }
})

vi.mock('./useAgentUpdates', async () => {
  const actual = await vi.importActual<typeof import('./useAgentUpdates')>('./useAgentUpdates')
  return {
    ...actual,
    useAgentVersionInfo: vi.fn(() => ({ data: undefined })),
  }
})

vi.mock('../orchestration/useJobs', async () => {
  const actual = await vi.importActual<typeof import('../orchestration/useJobs')>(
    '../orchestration/useJobs'
  )
  return {
    ...actual,
    useActiveJobsByHost: vi.fn(() => new Map()),
  }
})

// Spy on the details drawer: it must receive the LIVE host snapshot derived
// from the hosts query, not a frozen pre-action object.
vi.mock('./HostDetailsModal', () => ({
  HostDetailsModal: ({
    host,
    open,
  }: {
    host: Host | null
    open: boolean
  }) =>
    open ? (
      <div
        data-testid="details-drawer"
        data-hostname={host?.hostname ?? ''}
        data-proxmox-status={host?.proxmox?.status ?? ''}
      />
    ) : null,
}))

// ---------------------------------------------------------------------------

const stoppedGuest: Host = {
  id: 'host-px-1',
  hostname: 'lab-worker-offline',
  friendlyName: 'Offline Lab Worker VM',
  ipAddress: '192.168.1.109',
  osFamily: 'linux_debian',
  targetType: 'proxmox_qemu',
  proxmox: { node: 'proxmox', vmid: 109, status: 'stopped' },
  agent: { installed: false, pendingReboot: false, upgradablePackagesCount: 0 },
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
}

const runningHost: Host = {
  id: 'host-bare-1',
  hostname: 'k8s-control-01',
  friendlyName: 'Kubernetes Primary Control Plane',
  ipAddress: '192.168.1.10',
  osFamily: 'linux_debian',
  targetType: 'baremetal',
  agent: {
    installed: true,
    version: '1.2.0',
    lastSeenAt: new Date().toISOString(),
    pendingReboot: false,
    upgradablePackagesCount: 0,
  },
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
}

// Mutable fixture read by the useHosts mock on every render, so a test can
// simulate the post-invalidation refetch payload.
let currentHosts: Host[] = []

function createMockAuth(): AuthState {
  return {
    authMode: 'oidc',
    isAuthenticated: true,
    isLoading: false,
    isBypass: false,
    user: { id: 'u1', name: 'Op', email: 'op@example.com', roles: ['Operator', 'Viewer'] },
    token: 'tok',
    roles: ['Operator', 'Viewer'],
    activeRole: 'Operator',
    login: vi.fn(),
    logout: vi.fn(),
    hasRole: (r) => r !== 'Admin',
    isAdmin: false,
    isOperator: true,
    isViewer: true,
  }
}

function renderTable() {
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  const auth = createMockAuth()
  // Build a FRESH element tree per render: React bails out of re-rendering
  // subtrees when handed a referentially identical element, which would mask
  // the hosts-query update the test simulates.
  const makeUi = () => (
    <AuthContext.Provider value={auth}>
      <QueryClientProvider client={qc}>
        <HostTable onOpenAddModal={vi.fn()} />
      </QueryClientProvider>
    </AuthContext.Provider>
  )
  const result = render(makeUi())
  // Re-render the SAME root so HostTable re-runs and picks up the mutated
  // fixture (simulating a hosts-query refetch landing new data).
  return { ...result, rerenderTable: () => result.rerender(makeUi()) }
}

describe('HostTable — Proxmox details drawer freshness', () => {
  beforeEach(() => {
    currentHosts = [structuredClone(stoppedGuest), structuredClone(runningHost)]
    vi.mocked(useHosts).mockImplementation(
      () =>
        ({
          data: currentHosts,
          isLoading: false,
          isError: false,
          error: null,
          refetch: vi.fn(),
          isFetching: false,
        }) as unknown as ReturnType<typeof useHosts>
    )
  })

  it('re-derives the inspected host from the live hosts query after a power-task refetch', () => {
    const { rerenderTable } = renderTable()

    // Open the details drawer for the stopped Proxmox guest.
    fireEvent.click(screen.getByText('lab-worker-offline'))
    const drawer = screen.getByTestId('details-drawer')
    expect(drawer).toHaveAttribute('data-hostname', 'lab-worker-offline')
    expect(drawer).toHaveAttribute('data-proxmox-status', 'stopped')

    // Simulate the post-task invalidation refetch: the live hosts query now
    // reports the guest as running (e.g. ProxmoxPowerService cache invalidation
    // + useProxmoxTaskTracker invalidating ['hosts']).
    currentHosts = currentHosts.map((h) =>
      // Narrow `h.proxmox` to non-null before spreading: spreading a nullable
      // object makes every property optional (node?: string), which is not
      // assignable back to Host['proxmox'] (node: string required).
      h.id === stoppedGuest.id && h.proxmox
        ? { ...h, proxmox: { ...h.proxmox, status: 'running' } }
        : h
    )

    rerenderTable()

    // The drawer must reflect the live status without being closed/reopened.
    const refreshedDrawer = screen.getByTestId('details-drawer')
    expect(refreshedDrawer).toHaveAttribute('data-proxmox-status', 'running')
  })

  it('closes the drawer when the inspected host disappears from the live query', () => {
    const { rerenderTable } = renderTable()

    fireEvent.click(screen.getByText('lab-worker-offline'))
    expect(screen.getByTestId('details-drawer')).toBeVisible()

    currentHosts = currentHosts.filter((h) => h.id !== stoppedGuest.id)
    rerenderTable()

    expect(screen.queryByTestId('details-drawer')).not.toBeInTheDocument()
  })
})