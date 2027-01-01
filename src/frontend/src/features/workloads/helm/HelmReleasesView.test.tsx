import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, expect, it, vi, beforeEach } from 'vitest'
import { AuthContext } from '../../auth/AuthContext'
import type { AuthState } from '../../auth/AuthTypes'
import { HelmReleasesView } from './HelmReleasesView'
import * as helmApi from '../../../api/helm'

vi.mock('../../../api/helm', async () => {
  const actual = await vi.importActual<typeof import('../../../api/helm')>('../../../api/helm')
  return {
    ...actual,
    getHelmReleases: vi.fn(),
    getHelmReleaseDetail: vi.fn(),
    getHelmCatalog: vi.fn().mockResolvedValue([]),
  }
})

let latestInstallModalProps: any = null

vi.mock('./HelmCatalogModal', () => ({ HelmCatalogModal: () => null }))
vi.mock('./InstallHelmModal', () => ({
  InstallHelmModal: (props: any) => {
    latestInstallModalProps = props
    return props.open ? <div data-testid="install-helm-modal-mock" /> : null
  },
}))
vi.mock('./HelmReleaseDetailDrawer', () => ({ HelmReleaseDetailDrawer: () => null }))
vi.mock('./RollbackHelmModal', () => ({ RollbackHelmModal: () => null }))
vi.mock('./UninstallHelmModal', () => ({ UninstallHelmModal: () => null }))

function createMockAuth(): AuthState {
  return {
    authMode: 'oidc',
    isAuthenticated: true,
    isLoading: false,
    isBypass: false,
    user: {
      id: 'user-1',
      name: 'Test Operator',
      email: 'operator@example.com',
      roles: ['Operator', 'Viewer'],
    },
    token: 'jwt-token',
    roles: ['Operator', 'Viewer'],
    activeRole: 'Operator',
    login: vi.fn(),
    logout: vi.fn(),
    hasRole: (role) => role !== 'Admin',
    isAdmin: false,
    isOperator: true,
    isViewer: true,
  }
}

describe('HelmReleasesView', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('distinguishes Outdated, Up to date, and Unverified chart statuses', async () => {
    vi.mocked(helmApi.getHelmReleases).mockResolvedValue([
      {
        name: 'cilium',
        namespace: 'kube-system',
        revision: 1,
        updated: '2026-10-01T00:00:00Z',
        status: 'deployed',
        chart: 'cilium-1.19.0',
        chartName: 'cilium',
        chartVersion: '1.19.0',
        appVersion: '1.19.0',
        updateInfo: {
          chartName: 'cilium',
          currentVersion: '1.19.0',
          latestVersion: '1.20.4',
          isOutdated: true,
          updateType: 'minor',
          message: 'Minor update available: 1.19.0 -> 1.20.4',
        },
      },
      {
        name: 'ingress-nginx',
        namespace: 'ingress-nginx',
        revision: 2,
        updated: '2026-10-02T00:00:00Z',
        status: 'deployed',
        chart: 'ingress-nginx-4.15.1',
        chartName: 'ingress-nginx',
        chartVersion: '4.15.1',
        appVersion: '1.15.1',
        updateInfo: {
          chartName: 'ingress-nginx',
          currentVersion: '4.15.1',
          latestVersion: '4.15.1',
          isOutdated: false,
          message: 'Chart is up to date',
        },
      },
      {
        name: 'internal-app',
        namespace: 'apps',
        revision: 1,
        updated: '2026-10-03T00:00:00Z',
        status: 'deployed',
        chart: 'internal-app-0.1.0',
        chartName: 'internal-app',
        chartVersion: '0.1.0',
        appVersion: '0.1.0',
        updateInfo: {
          chartName: 'internal-app',
          currentVersion: '0.1.0',
          latestVersion: null,
          isOutdated: false,
          message: 'No remote repository or version found for chart',
        },
      },
    ])

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false } },
    })

    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth()}>
          <HelmReleasesView activeClusterId="cluster-1" />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    expect(await screen.findByText('Update: 1.20.4')).toBeInTheDocument()
    expect(screen.getByText('Up to date')).toBeInTheDocument()
    expect(screen.getByText('Unverified')).toBeInTheDocument()
  })

  it('opens Upgrade modal with blank repoUrl for unpinned release even when legacy helm_chart_repo_ exists', async () => {
    localStorage.setItem('helm_chart_repo_promtail', 'https://kube-ops.gitlab.io/helm/repository')
    localStorage.removeItem('helm_repo_cluster-1_monitoring_promtail')

    vi.mocked(helmApi.getHelmReleases).mockResolvedValue([
      {
        name: 'promtail',
        namespace: 'monitoring',
        revision: 1,
        updated: '2026-10-03T00:00:00Z',
        status: 'deployed',
        chart: 'promtail-6.16.6',
        chartName: 'promtail',
        chartVersion: '6.16.6',
        appVersion: '2.9.3',
        repoUrl: null,
        updateInfo: {
          chartName: 'promtail',
          currentVersion: '6.16.6',
          latestVersion: null,
          isOutdated: false,
          repoUrl: null,
          message: 'No repository URL configured for this release. Set a repository URL to check for updates.',
        },
      },
    ])
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue({
      name: 'promtail',
      namespace: 'monitoring',
      revision: 1,
      updated: '2026-10-03T00:00:00Z',
      status: 'deployed',
      chart: 'promtail-6.16.6',
      chartName: 'promtail',
      chartVersion: '6.16.6',
      appVersion: '2.9.3',
      repoUrl: null,
      valuesYaml: '',
    })

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false } },
    })

    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth()}>
          <HelmReleasesView activeClusterId="cluster-1" />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    const upgradeButton = await screen.findByTitle('Upgrade / Reconfigure Release')
    fireEvent.click(upgradeButton)

    await waitFor(() => {
      expect(screen.getByTestId('install-helm-modal-mock')).toBeInTheDocument()
    })

    expect(latestInstallModalProps?.initialData?.repoUrl).toBe('')
    expect(latestInstallModalProps?.initialData?.version).toBe('6.16.6')
    localStorage.removeItem('helm_chart_repo_promtail')
  })

  it('does not resurrect a cached helm_values_ backup when live release values are empty', async () => {
    localStorage.setItem('helm_values_cluster-1_monitoring_promtail', 'image:\n  tag: 1.0.2')

    vi.mocked(helmApi.getHelmReleases).mockResolvedValue([
      {
        name: 'promtail',
        namespace: 'monitoring',
        revision: 2,
        updated: '2026-10-03T00:00:00Z',
        status: 'deployed',
        chart: 'promtail-6.16.6',
        chartName: 'promtail',
        chartVersion: '6.16.6',
        appVersion: '2.9.3',
        repoUrl: null,
        updateInfo: null,
      },
    ])
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue({
      name: 'promtail',
      namespace: 'monitoring',
      revision: 2,
      updated: '2026-10-03T00:00:00Z',
      status: 'deployed',
      chart: 'promtail-6.16.6',
      chartName: 'promtail',
      chartVersion: '6.16.6',
      appVersion: '2.9.3',
      repoUrl: null,
      valuesYaml: null,
    })

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false } },
    })

    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth()}>
          <HelmReleasesView activeClusterId="cluster-1" />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    const upgradeButton = await screen.findByTitle('Upgrade / Reconfigure Release')
    fireEvent.click(upgradeButton)

    await waitFor(() => {
      expect(screen.getByTestId('install-helm-modal-mock')).toBeInTheDocument()
    })

    // Live cluster state (empty) is the source of truth; the stale backup must not leak in.
    expect(latestInstallModalProps?.initialData?.valuesYaml).toBe('')

    localStorage.removeItem('helm_values_cluster-1_monitoring_promtail')
  })

  // --- Auth required badge, saved-auth lock indicator, and modal auth forwarding ---

  it('renders a distinct Auth required badge (with tooltip) instead of Unverified', async () => {
    vi.mocked(helmApi.getHelmReleases).mockResolvedValue([
      {
        name: 'resilience-reset',
        namespace: 'apps',
        revision: 1,
        updated: '2026-10-03T00:00:00Z',
        status: 'deployed',
        chart: 'resilience-reset-1.2.0',
        chartName: 'resilience-reset',
        chartVersion: '1.2.0',
        appVersion: '1.2.0',
        updateInfo: {
          chartName: 'resilience-reset',
          currentVersion: '1.2.0',
          latestVersion: null,
          isOutdated: false,
          authRequired: true,
          message: 'Authentication required for oci://ghcr.io/ckchessmaster/charts/resilience-reset.',
        },
      },
    ])

    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth()}>
          <HelmReleasesView activeClusterId="cluster-1" />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    const badge = await screen.findByText('Auth required')
    expect(badge).toBeInTheDocument()
    expect(screen.queryByText('Unverified')).not.toBeInTheDocument()
    // Tooltip carries the diagnostic message.
    const tooltipContainer = badge.closest('[title]')
    expect(tooltipContainer?.getAttribute('title')).toContain('Authentication required for')
  })

  it('shows a lock indicator for releases with saved registry auth', async () => {
    vi.mocked(helmApi.getHelmReleases).mockResolvedValue([
      {
        name: 'resilience-reset',
        namespace: 'apps',
        revision: 1,
        updated: '2026-10-03T00:00:00Z',
        status: 'deployed',
        chart: 'resilience-reset-1.2.0',
        chartName: 'resilience-reset',
        chartVersion: '1.2.0',
        appVersion: '1.2.0',
        registryAuth: { authType: 'secret', registrySecretName: 'ghcr-pull-secret' },
        updateInfo: {
          chartName: 'resilience-reset',
          currentVersion: '1.2.0',
          latestVersion: '1.2.0',
          isOutdated: false,
          message: 'Chart is up to date',
        },
      },
      {
        name: 'public-chart',
        namespace: 'apps',
        revision: 1,
        updated: '2026-10-03T00:00:00Z',
        status: 'deployed',
        chart: 'public-chart-1.0.0',
        chartName: 'public-chart',
        chartVersion: '1.0.0',
        appVersion: '1.0.0',
        registryAuth: null,
        updateInfo: null,
      },
    ])

    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth()}>
          <HelmReleasesView activeClusterId="cluster-1" />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    const lock = await screen.findByTitle('Auth: Secret ghcr-pull-secret')
    expect(lock).toBeInTheDocument()
    // Releases without saved auth show no lock indicator.
    expect(screen.queryAllByTitle(/^Auth: /)).toHaveLength(1)
  })

  it('forwards the persisted registryAuth into InstallHelmModal when upgrading', async () => {
    vi.mocked(helmApi.getHelmReleases).mockResolvedValue([
      {
        name: 'resilience-reset',
        namespace: 'apps',
        revision: 1,
        updated: '2026-10-03T00:00:00Z',
        status: 'deployed',
        chart: 'resilience-reset-1.2.0',
        chartName: 'resilience-reset',
        chartVersion: '1.2.0',
        appVersion: '1.2.0',
        repoUrl: 'oci://ghcr.io/ckchessmaster/charts/resilience-reset',
        registryAuth: {
          authType: 'credentials',
          registryUsername: 'ckchessmaster',
          hasRegistryCredentials: true,
        },
        updateInfo: null,
      },
    ])
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue({
      name: 'resilience-reset',
      namespace: 'apps',
      revision: 1,
      updated: '2026-10-03T00:00:00Z',
      status: 'deployed',
      chart: 'resilience-reset-1.2.0',
      chartName: 'resilience-reset',
      chartVersion: '1.2.0',
      appVersion: '1.2.0',
      repoUrl: 'oci://ghcr.io/ckchessmaster/charts/resilience-reset',
      valuesYaml: '',
      // Detail without registryAuth: the modal must fall back to the summary's binding.
    })

    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth()}>
          <HelmReleasesView activeClusterId="cluster-1" />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    const upgradeButton = await screen.findByTitle('Upgrade / Reconfigure Release')
    fireEvent.click(upgradeButton)

    await waitFor(() => {
      expect(screen.getByTestId('install-helm-modal-mock')).toBeInTheDocument()
    })

    expect(latestInstallModalProps?.initialAuth).toMatchObject({
      authType: 'credentials',
      registryUsername: 'ckchessmaster',
      hasRegistryCredentials: true,
    })
  })

  it('prefers the live detail registryAuth when forwarding to InstallHelmModal', async () => {
    vi.mocked(helmApi.getHelmReleases).mockResolvedValue([
      {
        name: 'resilience-reset',
        namespace: 'apps',
        revision: 1,
        updated: '2026-10-03T00:00:00Z',
        status: 'deployed',
        chart: 'resilience-reset-1.2.0',
        chartName: 'resilience-reset',
        chartVersion: '1.2.0',
        appVersion: '1.2.0',
        repoUrl: 'oci://ghcr.io/ckchessmaster/charts/resilience-reset',
        registryAuth: { authType: 'secret', registrySecretName: 'old-secret' },
        updateInfo: null,
      },
    ])
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue({
      name: 'resilience-reset',
      namespace: 'apps',
      revision: 1,
      updated: '2026-10-03T00:00:00Z',
      status: 'deployed',
      chart: 'resilience-reset-1.2.0',
      chartName: 'resilience-reset',
      chartVersion: '1.2.0',
      appVersion: '1.2.0',
      repoUrl: 'oci://ghcr.io/ckchessmaster/charts/resilience-reset',
      valuesYaml: '',
      registryAuth: { authType: 'secret', registrySecretName: 'fresh-secret' },
    })

    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createMockAuth()}>
          <HelmReleasesView activeClusterId="cluster-1" />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    const upgradeButton = await screen.findByTitle('Upgrade / Reconfigure Release')
    fireEvent.click(upgradeButton)

    await waitFor(() => {
      expect(screen.getByTestId('install-helm-modal-mock')).toBeInTheDocument()
    })

    expect(latestInstallModalProps?.initialAuth).toMatchObject({
      authType: 'secret',
      registrySecretName: 'fresh-secret',
    })
  })
})
