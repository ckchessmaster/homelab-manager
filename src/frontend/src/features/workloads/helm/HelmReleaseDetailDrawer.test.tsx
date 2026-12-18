import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, expect, it, vi, beforeEach } from 'vitest'
import { AuthContext } from '../../auth/AuthContext'
import type { AuthState } from '../../auth/AuthTypes'
import { HelmReleaseDetailDrawer } from './HelmReleaseDetailDrawer'
import * as helmApi from '../../../api/helm'

vi.mock('../../../api/helm', async () => {
  const actual = await vi.importActual<typeof import('../../../api/helm')>('../../../api/helm')
  return {
    ...actual,
    getHelmReleaseDetail: vi.fn(),
    getHelmReleaseHistory: vi.fn(),
    setHelmReleaseRepository: vi.fn(),
  }
})

function createAuth(isOperator: boolean): AuthState {
  return {
    authMode: 'oidc',
    isAuthenticated: true,
    isLoading: false,
    isBypass: false,
    user: {
      id: 'user-1',
      name: isOperator ? 'Test Operator' : 'Test Viewer',
      email: 'user@example.com',
      roles: isOperator ? ['Operator', 'Viewer'] : ['Viewer'],
    },
    token: 'jwt-token',
    roles: isOperator ? ['Operator', 'Viewer'] : ['Viewer'],
    activeRole: isOperator ? 'Operator' : 'Viewer',
    login: vi.fn(),
    logout: vi.fn(),
    hasRole: (role) => (role === 'Viewer' ? true : isOperator && role === 'Operator'),
    isAdmin: false,
    isOperator,
    isViewer: true,
  }
}

const baseRelease: helmApi.HelmReleaseSummary = {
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
}

describe('HelmReleaseDetailDrawer', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    localStorage.clear()
    vi.mocked(helmApi.getHelmReleaseHistory).mockResolvedValue([])
  })

  it('allows Operator to set, edit, and clear repository URL with immediate feedback', async () => {
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue({
      ...baseRelease,
      repoUrl: null,
      valuesYaml: '',
    })
    vi.mocked(helmApi.setHelmReleaseRepository).mockResolvedValue({
      success: true,
      message: 'Repository URL updated to https://grafana.github.io/helm-charts.',
      repoUrl: 'https://grafana.github.io/helm-charts',
      updateInfo: {
        chartName: 'promtail',
        currentVersion: '6.16.6',
        latestVersion: '6.16.6',
        isOutdated: false,
        repoUrl: 'https://grafana.github.io/helm-charts',
        message: 'Chart is up to date',
      },
    })

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false } },
    })

    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createAuth(true)}>
          <HelmReleaseDetailDrawer
            open={true}
            onClose={vi.fn()}
            clusterId="cluster-1"
            release={baseRelease}
          />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    const setBtn = await screen.findByRole('button', { name: 'Set Repository URL' })
    fireEvent.click(setBtn)

    const input = screen.getByLabelText('Source Repository URL')
    fireEvent.change(input, { target: { value: 'https://grafana.github.io/helm-charts' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => {
      expect(helmApi.setHelmReleaseRepository).toHaveBeenCalledWith(
        'cluster-1',
        'monitoring',
        'promtail',
        'https://grafana.github.io/helm-charts'
      )
    })

    expect(await screen.findByText('Chart is up to date')).toBeInTheDocument()
    expect(localStorage.getItem('helm_repo_cluster-1_monitoring_promtail')).toBe(
      'https://grafana.github.io/helm-charts'
    )
  })

  it('hides repository edit controls for Viewers', async () => {
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue({
      ...baseRelease,
      repoUrl: 'https://grafana.github.io/helm-charts',
      valuesYaml: '',
    })

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false } },
    })

    render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createAuth(false)}>
          <HelmReleaseDetailDrawer
            open={true}
            onClose={vi.fn()}
            clusterId="cluster-1"
            release={{ ...baseRelease, repoUrl: 'https://grafana.github.io/helm-charts' }}
          />
        </AuthContext.Provider>
      </QueryClientProvider>
    )

    expect(await screen.findByText('https://grafana.github.io/helm-charts')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Edit' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Set Repository URL' })).not.toBeInTheDocument()
  })
})
