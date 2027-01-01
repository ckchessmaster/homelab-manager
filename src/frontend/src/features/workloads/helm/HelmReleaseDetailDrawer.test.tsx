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
    setHelmReleaseAuth: vi.fn(),
  }
})

vi.mock('../useKubernetesResources', async () => {
  const actual = await vi.importActual<typeof import('../useKubernetesResources')>('../useKubernetesResources')
  return {
    ...actual,
    useSecrets: () => ({
      data: [{ name: 'ghcr-pull-secret', type: 'kubernetes.io/dockerconfigjson' }],
    }),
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

  // --- Registry authentication editor & Auth required badge ---

  function renderDrawer(props: {
    release?: helmApi.HelmReleaseSummary
    isOperator?: boolean
    onUpgrade?: (release: helmApi.HelmReleaseSummary, detail?: helmApi.HelmReleaseDetail | null, overrideValuesYaml?: string) => void
  } = {}) {
    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
    })

    return render(
      <QueryClientProvider client={queryClient}>
        <AuthContext.Provider value={createAuth(props.isOperator ?? true)}>
          <HelmReleaseDetailDrawer
            open={true}
            onClose={vi.fn()}
            clusterId="cluster-1"
            release={props.release ?? baseRelease}
            onUpgrade={props.onUpgrade}
          />
        </AuthContext.Provider>
      </QueryClientProvider>
    )
  }

  it('displays the persisted auth summary with an Edit Auth control for Operators', async () => {
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue({
      ...baseRelease,
      repoUrl: 'oci://ghcr.io/ckchessmaster/charts/resilience-reset',
      valuesYaml: '',
      registryAuth: { authType: 'secret', registrySecretName: 'ghcr-pull-secret' },
    })

    renderDrawer()

    expect(await screen.findByText(/Secret: ghcr-pull-secret/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Edit Auth' })).toBeInTheDocument()
  })

  it('renders a distinct Auth required badge instead of Unverified', async () => {
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue({
      ...baseRelease,
      repoUrl: 'oci://ghcr.io/ckchessmaster/charts/resilience-reset',
      valuesYaml: '',
      updateInfo: {
        chartName: 'promtail',
        currentVersion: '6.16.6',
        latestVersion: null,
        isOutdated: false,
        authRequired: true,
        message: 'Authentication required for oci://ghcr.io/ckchessmaster/charts/resilience-reset.',
      },
    })

    renderDrawer()

    expect(await screen.findByText('Auth required')).toBeInTheDocument()
    expect(screen.queryByText('Unverified')).not.toBeInTheDocument()
  })

  it('saves a Cluster Secret binding through PUT .../auth with immediate feedback', async () => {
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue({
      ...baseRelease,
      repoUrl: 'oci://ghcr.io/ckchessmaster/charts/resilience-reset',
      valuesYaml: '',
    })
    vi.mocked(helmApi.setHelmReleaseAuth).mockResolvedValue({
      success: true,
      message: "Saved Cluster Secret 'ghcr-pull-secret' for release 'promtail'.",
      registryAuth: { authType: 'secret', registrySecretName: 'ghcr-pull-secret' },
      updateInfo: {
        chartName: 'promtail',
        currentVersion: '6.16.6',
        latestVersion: '6.17.0',
        isOutdated: true,
        updateType: 'minor',
        message: 'Minor update available: 6.16.6 -> 6.17.0',
      },
    })

    renderDrawer()

    const configureBtn = await screen.findByRole('button', { name: 'Configure Auth' })
    fireEvent.click(configureBtn)

    fireEvent.click(screen.getByRole('radio', { name: /Cluster Secret/i }))
    fireEvent.change(screen.getByLabelText('Registry Cluster Secret'), {
      target: { value: 'ghcr-pull-secret' },
    })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => {
      expect(helmApi.setHelmReleaseAuth).toHaveBeenCalledWith('cluster-1', 'monitoring', 'promtail', {
        authType: 'secret',
        registrySecretName: 'ghcr-pull-secret',
      })
    })

    // Success feedback shows the fresh update result and the editor closes.
    expect(await screen.findByText('Minor update available: 6.16.6 -> 6.17.0')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Save' })).not.toBeInTheDocument()
  })

  it('saves username & token credentials and keeps the saved token when the password is blank', async () => {
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue({
      ...baseRelease,
      repoUrl: 'oci://ghcr.io/ckchessmaster/charts/resilience-reset',
      valuesYaml: '',
      registryAuth: {
        authType: 'credentials',
        registryUsername: 'ckchessmaster',
        hasRegistryCredentials: true,
      },
    })
    vi.mocked(helmApi.setHelmReleaseAuth).mockResolvedValue({
      success: true,
      message: "Saved registry credentials for user 'ckchessmaster'.",
      registryAuth: {
        authType: 'credentials',
        registryUsername: 'ckchessmaster',
        hasRegistryCredentials: true,
      },
    })

    renderDrawer()

    const editBtn = await screen.findByRole('button', { name: 'Edit Auth' })
    fireEvent.click(editBtn)

    fireEvent.click(screen.getByRole('radio', { name: /Username & Token \/ Password/i }))
    fireEvent.change(screen.getByLabelText('Registry username'), { target: { value: 'ckchessmaster' } })
    // Password intentionally left blank → keep the saved token.
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => {
      expect(helmApi.setHelmReleaseAuth).toHaveBeenCalledWith('cluster-1', 'monitoring', 'promtail', {
        authType: 'credentials',
        registryUsername: 'ckchessmaster',
        registryPassword: undefined,
      })
    })
  })

  it('Clear removes the persisted auth binding', async () => {
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue({
      ...baseRelease,
      repoUrl: 'oci://ghcr.io/ckchessmaster/charts/resilience-reset',
      valuesYaml: '',
      registryAuth: { authType: 'secret', registrySecretName: 'ghcr-pull-secret' },
    })
    vi.mocked(helmApi.setHelmReleaseAuth).mockResolvedValue({
      success: true,
      message: "Registry authentication cleared for release 'promtail'.",
      registryAuth: null,
      updateInfo: {
        chartName: 'promtail',
        currentVersion: '6.16.6',
        latestVersion: null,
        isOutdated: false,
        authRequired: true,
        message: 'Authentication required for oci://ghcr.io/ckchessmaster/charts/resilience-reset.',
      },
    })

    renderDrawer()

    fireEvent.click(await screen.findByRole('button', { name: 'Edit Auth' }))
    fireEvent.click(screen.getByRole('button', { name: 'Clear' }))

    await waitFor(() => {
      expect(helmApi.setHelmReleaseAuth).toHaveBeenCalledWith('cluster-1', 'monitoring', 'promtail', {
        authType: 'none',
      })
    })
  })

  it('surfaces 400/500 save errors inline without wiping editor inputs', async () => {
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue({
      ...baseRelease,
      repoUrl: 'oci://ghcr.io/ckchessmaster/charts/resilience-reset',
      valuesYaml: '',
    })
    vi.mocked(helmApi.setHelmReleaseAuth).mockResolvedValue({
      success: false,
      message: "Cluster Secret 'nope' was not found in namespace 'monitoring' or 'default'.",
    })

    renderDrawer()

    fireEvent.click(await screen.findByRole('button', { name: 'Configure Auth' }))
    fireEvent.click(screen.getByRole('radio', { name: /Cluster Secret/i }))
    fireEvent.change(screen.getByLabelText('Registry Cluster Secret name'), {
      target: { value: 'nope' },
    })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText(/was not found in namespace 'monitoring'/)).toBeInTheDocument()
    // Editor stays open with the typed value preserved for retry.
    expect((screen.getByLabelText('Registry Cluster Secret name') as HTMLInputElement).value).toBe('nope')
  })

  it('hides auth controls for Viewers', async () => {
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue({
      ...baseRelease,
      repoUrl: 'oci://ghcr.io/ckchessmaster/charts/resilience-reset',
      valuesYaml: '',
      registryAuth: { authType: 'secret', registrySecretName: 'ghcr-pull-secret' },
    })

    renderDrawer({ isOperator: false })

    expect(await screen.findByText(/Secret: ghcr-pull-secret/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Configure Auth' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Edit Auth' })).not.toBeInTheDocument()
  })

  it('passes the detail (carrying registryAuth) through onUpgrade', async () => {
    const detail: helmApi.HelmReleaseDetail = {
      ...baseRelease,
      repoUrl: 'oci://ghcr.io/ckchessmaster/charts/resilience-reset',
      valuesYaml: '',
      registryAuth: { authType: 'secret', registrySecretName: 'ghcr-pull-secret' },
    }
    vi.mocked(helmApi.getHelmReleaseDetail).mockResolvedValue(detail)
    const onUpgrade = vi.fn()

    renderDrawer({ onUpgrade })

    // Wait for the detail query to settle so the upgrade call carries the loaded detail.
    expect(await screen.findByText(/Secret: ghcr-pull-secret/)).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: /Configure \/ Upgrade Values/i }))

    await waitFor(() => {
      expect(onUpgrade).toHaveBeenCalled()
    })
    const [, passedDetail] = onUpgrade.mock.calls[0]
    expect(passedDetail).toMatchObject({ registryAuth: { authType: 'secret', registrySecretName: 'ghcr-pull-secret' } })
  })
})
