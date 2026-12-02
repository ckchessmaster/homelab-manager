import { render, screen } from '@testing-library/react'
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
    getHelmCatalog: vi.fn().mockResolvedValue([]),
  }
})

vi.mock('./HelmCatalogModal', () => ({ HelmCatalogModal: () => null }))
vi.mock('./InstallHelmModal', () => ({ InstallHelmModal: () => null }))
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
})
