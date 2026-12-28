import { fireEvent, render, screen } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AuthContext } from '../auth/AuthContext'
import type { AuthState } from '../auth/AuthTypes'
import { WorkloadsPage } from './WorkloadsPage'

const helmRenderSpy = vi.fn()
const configRenderSpy = vi.fn()
const networkRenderSpy = vi.fn()
const storageRenderSpy = vi.fn()
const vitalsRenderSpy = vi.fn()

vi.mock('../../api/workloads', async () => {
  const actual = await vi.importActual<typeof import('../../api/workloads')>('../../api/workloads')
  return {
    ...actual,
    getWorkloads: vi.fn().mockResolvedValue({
      items: [],
      clusters: ['k3s-prod'],
      namespaces: ['default'],
      totalDeployments: 0,
      healthyDeployments: 0,
    }),
    getClusterEvents: vi.fn().mockResolvedValue([]),
  }
})

vi.mock('./helm/HelmReleasesView', () => ({
  HelmReleasesView: (props: { isActive?: boolean }) => {
    helmRenderSpy(props.isActive)
    return <div data-testid="helm-tab">Helm:{String(props.isActive)}</div>
  },
}))
vi.mock('./ConfigSecretsView', () => ({
  ConfigSecretsView: (props: { isActive?: boolean }) => {
    configRenderSpy(props.isActive)
    return <div data-testid="config-tab">Config:{String(props.isActive)}</div>
  },
}))
vi.mock('./NetworkIngressView', () => ({
  NetworkIngressView: (props: { isActive?: boolean }) => {
    networkRenderSpy(props.isActive)
    return <div data-testid="network-tab">Network:{String(props.isActive)}</div>
  },
}))
vi.mock('./StorageView', () => ({
  StorageView: (props: { isActive?: boolean }) => {
    storageRenderSpy(props.isActive)
    return <div data-testid="storage-tab">Storage:{String(props.isActive)}</div>
  },
}))
vi.mock('./ClusterVitalsView', () => ({
  ClusterVitalsView: (props: { isActive?: boolean }) => {
    vitalsRenderSpy(props.isActive)
    return <div data-testid="vitals-tab">Vitals:{String(props.isActive)}</div>
  },
}))
vi.mock('./ClusterEventsDock', () => ({
  ClusterEventsDock: () => null,
}))
vi.mock('./CreateResourceModal', () => ({
  CreateResourceModal: ({
    open,
    onSuccess,
  }: {
    open: boolean
    onSuccess?: (name: string, kind: 'Secret' | 'ConfigMap' | 'Manifest') => void
  }) =>
    open ? (
      <div data-testid="create-resource-modal">
        <button type="button" onClick={() => onSuccess?.('my-secret', 'Secret')}>
          Mock Create Secret
        </button>
        <button type="button" onClick={() => onSuccess?.('my-cm', 'ConfigMap')}>
          Mock Create ConfigMap
        </button>
      </div>
    ) : null,
}))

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

describe('WorkloadsPage lazy sub-tabs', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('does not mount inactive sub-tabs until first visit and toggles isActive on switch', () => {
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth()}>
          <WorkloadsPage />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    // Initially only Applications is mounted
    expect(screen.queryByTestId('helm-tab')).not.toBeInTheDocument()
    expect(screen.queryByTestId('config-tab')).not.toBeInTheDocument()
    expect(screen.queryByTestId('network-tab')).not.toBeInTheDocument()
    expect(screen.queryByTestId('storage-tab')).not.toBeInTheDocument()
    expect(screen.queryByTestId('vitals-tab')).not.toBeInTheDocument()

    // Visit Helm tab -> mounted & active
    fireEvent.click(screen.getByRole('button', { name: /Helm Releases/i }))
    expect(screen.getByTestId('helm-tab')).toHaveTextContent('Helm:true')

    // Switch back to Applications -> Helm stays mounted but isActive=false
    fireEvent.click(screen.getByRole('button', { name: /Applications & Workloads/i }))
    expect(screen.getByTestId('helm-tab')).toHaveTextContent('Helm:false')
  })

  it('mounts and activates Config & Secrets tab when creating a Secret or ConfigMap before visiting it', () => {
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth()}>
          <WorkloadsPage />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    // Config tab is not mounted yet
    expect(screen.queryByTestId('config-tab')).not.toBeInTheDocument()

    // Open New Resource modal from Applications tab and simulate creating a Secret
    fireEvent.click(screen.getByRole('button', { name: /New Resource/i }))
    fireEvent.click(screen.getByRole('button', { name: /Mock Create Secret/i }))

    // Config tab must be mounted and active (not blank!)
    expect(screen.getByTestId('config-tab')).toHaveTextContent('Config:true')
  })
})
