import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, expect, it, vi, beforeEach } from 'vitest'
import { InstallHelmModal } from './InstallHelmModal'
import * as helmApi from '../../../api/helm'

vi.mock('../../../api/helm', async () => {
  const actual = await vi.importActual<typeof import('../../../api/helm')>('../../../api/helm')
  return {
    ...actual,
    getHelmCatalog: vi.fn(),
    getHelmReleaseDetail: vi.fn(),
    installOrUpgradeHelmRelease: vi.fn(),
  }
})

vi.mock('../useKubernetesResources', async () => {
  const actual = await vi.importActual<typeof import('../useKubernetesResources')>('../useKubernetesResources')
  return {
    ...actual,
    useSecrets: () => ({ data: [] }),
  }
})

const BACKUP_KEY = 'helm_values_cluster-1_monitoring_promtail'
const RESET_NOTICE_PATTERN = /Values cleared — saving will reset this release to chart defaults/

function createQueryClient() {
  return new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
}

function renderModal(props: Partial<React.ComponentProps<typeof InstallHelmModal>> = {}) {
  const queryClient = createQueryClient()
  return render(
    <QueryClientProvider client={queryClient}>
      <InstallHelmModal
        open={true}
        onClose={vi.fn()}
        clusterId="cluster-1"
        {...props}
      />
    </QueryClientProvider>
  )
}

function getValuesTextarea(): HTMLTextAreaElement {
  return screen.getByPlaceholderText(/Custom values override/) as HTMLTextAreaElement
}

function openAdvancedOptions() {
  fireEvent.click(screen.getByRole('button', { name: /Show Advanced Options/i }))
}

describe('InstallHelmModal', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    localStorage.clear()
    vi.mocked(helmApi.getHelmCatalog).mockResolvedValue([])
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
    })
  })

  it('ignores legacy helm_chart_repo_ and persists only per-release helm_repo_ key', async () => {
    localStorage.setItem('helm_chart_repo_promtail', 'https://kube-ops.gitlab.io/helm/repository')
    vi.mocked(helmApi.installOrUpgradeHelmRelease).mockResolvedValue({
      success: true,
      message: 'Upgraded',
      releaseName: 'promtail',
      revision: 2,
    })

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false } },
    })

    render(
      <QueryClientProvider client={queryClient}>
        <InstallHelmModal
          open={true}
          onClose={vi.fn()}
          clusterId="cluster-1"
          initialData={{
            releaseName: 'promtail',
            namespace: 'monitoring',
            chartName: 'promtail',
            version: '6.16.6',
            valuesYaml: 'replicaCount: 1',
          }}
        />
      </QueryClientProvider>
    )

    const repoInput = screen.getByPlaceholderText('e.g. https://kubernetes.github.io/ingress-nginx') as HTMLInputElement
    expect(repoInput.value).toBe('')

    fireEvent.change(repoInput, { target: { value: 'https://grafana.github.io/helm-charts' } })
    fireEvent.click(screen.getByRole('button', { name: /Upgrade Release/i }))

    await waitFor(() => {
      expect(helmApi.installOrUpgradeHelmRelease).toHaveBeenCalled()
      expect(localStorage.getItem('helm_repo_cluster-1_monitoring_promtail')).toBe(
        'https://grafana.github.io/helm-charts'
      )
    })

    expect(localStorage.getItem('helm_chart_repo_promtail')).toBe(
      'https://kube-ops.gitlab.io/helm/repository'
    )
  })

  it('does not auto-fill the textarea from a stale localStorage backup and fetches live values instead', async () => {
    localStorage.setItem(BACKUP_KEY, 'image:\n  tag: 1.0.2')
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
      valuesYaml: null,
      computedValuesYaml: 'image:\n  repository: ghcr.io/kiwigrid/k8s-sidecar\n',
    })

    renderModal({
      initialData: {
        releaseName: 'promtail',
        namespace: 'monitoring',
        chartName: 'promtail',
      },
    })

    await waitFor(() => {
      expect(helmApi.getHelmReleaseDetail).toHaveBeenCalledWith('cluster-1', 'monitoring', 'promtail')
    })

    // Stale backup must NOT resurrect into the textarea; live cluster state wins.
    expect(getValuesTextarea().value).toBe('')
    expect(await screen.findByText('Release has no custom overrides; running on chart defaults.')).toBeInTheDocument()
    // Explicit recovery path stays available while a backup exists.
    expect(screen.getByRole('button', { name: /Restore Backup/i })).toBeInTheDocument()
  })

  it('Clear enables --reset-values, keeps the backup until save, and an empty save removes the backup', async () => {
    localStorage.setItem(BACKUP_KEY, 'image:\n  tag: 1.0.2')
    vi.mocked(helmApi.installOrUpgradeHelmRelease).mockResolvedValue({
      success: true,
      message: 'Upgraded',
      releaseName: 'promtail',
      revision: 2,
    })

    renderModal({
      initialData: {
        releaseName: 'promtail',
        namespace: 'monitoring',
        chartName: 'promtail',
        valuesYaml: 'image:\n  tag: 1.0.2',
      },
    })

    fireEvent.click(screen.getByRole('button', { name: 'Clear' }))

    expect(getValuesTextarea().value).toBe('')
    // Backup stays available for intentional recovery until the save succeeds.
    expect(localStorage.getItem(BACKUP_KEY)).toBe('image:\n  tag: 1.0.2')
    expect(screen.getByRole('button', { name: /Restore Backup/i })).toBeInTheDocument()
    expect(screen.getByText(RESET_NOTICE_PATTERN)).toBeInTheDocument()

    openAdvancedOptions()
    expect(screen.getByRole('checkbox', { name: /Reset values to chart defaults/i })).toBeChecked()
    expect(screen.getByRole('checkbox', { name: /Reuse existing release values/i })).not.toBeChecked()

    fireEvent.click(screen.getByRole('button', { name: /Save & Upgrade Release/i }))

    await waitFor(() => {
      expect(helmApi.installOrUpgradeHelmRelease).toHaveBeenCalled()
    })

    const [clusterIdArg, payload] = vi.mocked(helmApi.installOrUpgradeHelmRelease).mock.calls[0]
    expect(clusterIdArg).toBe('cluster-1')
    expect(payload.valuesYaml).toBeUndefined()
    expect(payload.reuseValues).toBe(false)
    expect(payload.resetValues).toBe(true)

    await waitFor(() => {
      expect(localStorage.getItem(BACKUP_KEY)).toBeNull()
    })
  })

  it('manually deleting all values text triggers the same auto-reset state and notice', async () => {
    renderModal({
      initialData: {
        releaseName: 'promtail',
        namespace: 'monitoring',
        chartName: 'promtail',
        valuesYaml: 'image:\n  tag: 1.0.2',
      },
    })

    fireEvent.change(getValuesTextarea(), { target: { value: '' } })

    expect(screen.getByText(RESET_NOTICE_PATTERN)).toBeInTheDocument()

    openAdvancedOptions()
    expect(screen.getByRole('checkbox', { name: /Reset values to chart defaults/i })).toBeChecked()
    expect(screen.getByRole('checkbox', { name: /Reuse existing release values/i })).not.toBeChecked()

    fireEvent.click(screen.getByRole('button', { name: /Save & Upgrade Release/i }))

    await waitFor(() => {
      expect(helmApi.installOrUpgradeHelmRelease).toHaveBeenCalled()
    })
    const [, payload] = vi.mocked(helmApi.installOrUpgradeHelmRelease).mock.calls[0]
    expect(payload.valuesYaml).toBeUndefined()
    expect(payload.reuseValues).toBe(false)
    expect(payload.resetValues).toBe(true)
  })

  it('checking --reuse-values under Advanced after Clear overrides the auto reset', async () => {
    vi.mocked(helmApi.installOrUpgradeHelmRelease).mockResolvedValue({
      success: true,
      message: 'Upgraded',
      releaseName: 'promtail',
      revision: 2,
    })

    renderModal({
      initialData: {
        releaseName: 'promtail',
        namespace: 'monitoring',
        chartName: 'promtail',
        valuesYaml: 'image:\n  tag: 1.0.2',
      },
    })

    fireEvent.click(screen.getByRole('button', { name: 'Clear' }))
    expect(screen.getByText(RESET_NOTICE_PATTERN)).toBeInTheDocument()

    openAdvancedOptions()
    fireEvent.click(screen.getByRole('checkbox', { name: /Reuse existing release values/i }))

    // The explicit Advanced choice is authoritative: reset turns off and the notice clears.
    expect(screen.getByRole('checkbox', { name: /Reuse existing release values/i })).toBeChecked()
    expect(screen.getByRole('checkbox', { name: /Reset values to chart defaults/i })).not.toBeChecked()
    expect(screen.queryByText(RESET_NOTICE_PATTERN)).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: /Save & Upgrade Release/i }))

    await waitFor(() => {
      expect(helmApi.installOrUpgradeHelmRelease).toHaveBeenCalled()
    })
    const [, payload] = vi.mocked(helmApi.installOrUpgradeHelmRelease).mock.calls[0]
    expect(payload.valuesYaml).toBeUndefined()
    expect(payload.reuseValues).toBe(true)
    expect(payload.resetValues).toBe(false)
  })

  it('Restore Backup after Clear brings values back and clears the auto-enabled reset', () => {
    localStorage.setItem(BACKUP_KEY, 'image:\n  tag: 1.0.2')

    renderModal({
      initialData: {
        releaseName: 'promtail',
        namespace: 'monitoring',
        chartName: 'promtail',
        valuesYaml: 'image:\n  tag: 1.0.2',
      },
    })

    fireEvent.click(screen.getByRole('button', { name: 'Clear' }))
    expect(getValuesTextarea().value).toBe('')

    fireEvent.click(screen.getByRole('button', { name: /Restore Backup/i }))

    expect(getValuesTextarea().value).toBe('image:\n  tag: 1.0.2')
    expect(screen.queryByText(RESET_NOTICE_PATTERN)).not.toBeInTheDocument()

    openAdvancedOptions()
    expect(screen.getByRole('checkbox', { name: /Reset values to chart defaults/i })).not.toBeChecked()
  })

  it('Cancel after Clear preserves the localStorage backup and performs no mutation', () => {
    localStorage.setItem(BACKUP_KEY, 'image:\n  tag: 1.0.2')
    const onClose = vi.fn()

    renderModal({
      onClose,
      initialData: {
        releaseName: 'promtail',
        namespace: 'monitoring',
        chartName: 'promtail',
        valuesYaml: 'image:\n  tag: 1.0.2',
      },
    })

    fireEvent.click(screen.getByRole('button', { name: 'Clear' }))
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))

    expect(onClose).toHaveBeenCalled()
    expect(helmApi.installOrUpgradeHelmRelease).not.toHaveBeenCalled()
    expect(localStorage.getItem(BACKUP_KEY)).toBe('image:\n  tag: 1.0.2')
  })

  it('a late live-values response never overwrites text the user already edited or cleared', async () => {
    let resolveDetail: ((detail: helmApi.HelmReleaseDetail) => void) | undefined
    vi.mocked(helmApi.getHelmReleaseDetail).mockImplementation(
      () =>
        new Promise<helmApi.HelmReleaseDetail>((resolve) => {
          resolveDetail = resolve
        })
    )

    renderModal({
      initialData: {
        releaseName: 'promtail',
        namespace: 'monitoring',
        chartName: 'promtail',
      },
    })

    // User edits the textarea while the live fetch is still in flight.
    fireEvent.change(getValuesTextarea(), { target: { value: 'replicaCount: 2' } })

    // Let the late response fully settle inside act(), then confirm the user's
    // text was preserved (the guard must skip the stale live values).
    await act(async () => {
      resolveDetail?.({
        name: 'promtail',
        namespace: 'monitoring',
        revision: 1,
        updated: '2026-10-03T00:00:00Z',
        status: 'deployed',
        chart: 'promtail-6.16.6',
        chartName: 'promtail',
        chartVersion: '6.16.6',
        appVersion: '2.9.3',
        valuesYaml: 'image:\n  tag: 1.0.2',
      })
    })

    expect(helmApi.getHelmReleaseDetail).toHaveBeenCalled()
    expect(getValuesTextarea().value).toBe('replicaCount: 2')
  })

  it('a late live-values response does not resurrect values after the user deleted all text', async () => {
    let resolveDetail: ((detail: helmApi.HelmReleaseDetail) => void) | undefined
    vi.mocked(helmApi.getHelmReleaseDetail).mockImplementation(
      () =>
        new Promise<helmApi.HelmReleaseDetail>((resolve) => {
          resolveDetail = resolve
        })
    )

    renderModal({
      initialData: {
        releaseName: 'promtail',
        namespace: 'monitoring',
        chartName: 'promtail',
      },
    })

    // User types then deletes everything while the live fetch is still in flight.
    fireEvent.change(getValuesTextarea(), { target: { value: 'replicaCount: 2' } })
    fireEvent.change(getValuesTextarea(), { target: { value: '' } })

    // Let the late response fully settle inside act(); it must be ignored.
    await act(async () => {
      resolveDetail?.({
        name: 'promtail',
        namespace: 'monitoring',
        revision: 1,
        updated: '2026-10-03T00:00:00Z',
        status: 'deployed',
        chart: 'promtail-6.16.6',
        chartName: 'promtail',
        chartVersion: '6.16.6',
        appVersion: '2.9.3',
        valuesYaml: 'image:\n  tag: 1.0.2',
      })
    })

    expect(getValuesTextarea().value).toBe('')
    // The delete-all action still armed --reset-values; the late response must not undo that.
    expect(screen.getByText(RESET_NOTICE_PATTERN)).toBeInTheDocument()
  })

  // --- Registry auth persistence (initialAuth pre-selection, clear, 401 auto-expand) ---

  const upgradeInitialData = {
    releaseName: 'resilience-reset',
    namespace: 'apps',
    chartName: 'resilience-reset',
  }

  it('pre-selects a persisted Cluster Secret binding from initialAuth', () => {
    renderModal({
      initialData: upgradeInitialData,
      initialAuth: { authType: 'secret', registrySecretName: 'ghcr-pull-secret' },
    })

    // Auth section auto-expanded with the saved secret pre-selected.
    expect(screen.getByRole('radio', { name: /Cluster Secret/i })).toBeChecked()
    expect(screen.getByRole('radio', { name: /None \(Public\)/i })).not.toBeChecked()
    const secretInput = screen.getByPlaceholderText('Or type secret name') as HTMLInputElement
    expect(secretInput.value).toBe('ghcr-pull-secret')
    // Collapsed header indicator reflects the saved binding.
    expect(screen.getByText('(Secret: ghcr-pull-secret)')).toBeInTheDocument()
  })

  it('pre-selects persisted credentials and shows the keep-saved-token helper', () => {
    renderModal({
      initialData: upgradeInitialData,
      initialAuth: {
        authType: 'credentials',
        registryUsername: 'ckchessmaster',
        hasRegistryCredentials: true,
      },
    })

    expect(screen.getByRole('radio', { name: /Username & Token \/ Password/i })).toBeChecked()
    const usernameInput = screen.getByPlaceholderText('e.g. ckchessmaster or GitHub username') as HTMLInputElement
    expect(usernameInput.value).toBe('ckchessmaster')
    expect(
      screen.getByText(/Saved token is active — leave blank to keep the existing token/)
    ).toBeInTheDocument()
    expect(screen.getByText('(Saved credentials: ckchessmaster)')).toBeInTheDocument()
  })

  it('omits registryPassword when left blank with a saved token so the backend keeps it', async () => {
    vi.mocked(helmApi.installOrUpgradeHelmRelease).mockResolvedValue({
      success: true,
      message: 'Upgraded',
      releaseName: 'resilience-reset',
      revision: 2,
    })

    renderModal({
      initialData: upgradeInitialData,
      initialAuth: {
        authType: 'credentials',
        registryUsername: 'ckchessmaster',
        hasRegistryCredentials: true,
      },
    })

    fireEvent.click(screen.getByRole('button', { name: /Save & Upgrade Release/i }))

    await waitFor(() => {
      expect(helmApi.installOrUpgradeHelmRelease).toHaveBeenCalled()
    })
    const [, payload] = vi.mocked(helmApi.installOrUpgradeHelmRelease).mock.calls[0]
    expect(payload.registryUsername).toBe('ckchessmaster')
    expect(payload.registryPassword).toBeUndefined()
    expect(payload.clearRegistryAuth).toBeUndefined()
  })

  it('sends clearRegistryAuth when switching a previously authenticated release back to None (Public)', async () => {
    vi.mocked(helmApi.installOrUpgradeHelmRelease).mockResolvedValue({
      success: true,
      message: 'Upgraded',
      releaseName: 'resilience-reset',
      revision: 2,
    })

    renderModal({
      initialData: upgradeInitialData,
      initialAuth: { authType: 'secret', registrySecretName: 'ghcr-pull-secret' },
    })

    fireEvent.click(screen.getByRole('radio', { name: /None \(Public\)/i }))
    fireEvent.click(screen.getByRole('button', { name: /Save & Upgrade Release/i }))

    await waitFor(() => {
      expect(helmApi.installOrUpgradeHelmRelease).toHaveBeenCalled()
    })
    const [, payload] = vi.mocked(helmApi.installOrUpgradeHelmRelease).mock.calls[0]
    expect(payload.clearRegistryAuth).toBe(true)
    expect(payload.registrySecretName).toBeUndefined()
  })

  it('does not send clearRegistryAuth for a release that never had auth saved', async () => {
    vi.mocked(helmApi.installOrUpgradeHelmRelease).mockResolvedValue({
      success: true,
      message: 'Upgraded',
      releaseName: 'resilience-reset',
      revision: 2,
    })

    renderModal({
      initialData: upgradeInitialData,
      initialAuth: null,
    })

    fireEvent.click(screen.getByRole('button', { name: /Save & Upgrade Release/i }))

    await waitFor(() => {
      expect(helmApi.installOrUpgradeHelmRelease).toHaveBeenCalled()
    })
    const [, payload] = vi.mocked(helmApi.installOrUpgradeHelmRelease).mock.calls[0]
    expect(payload.clearRegistryAuth).toBeUndefined()
  })

  it('blocks submit when Cluster Secret mode is selected without a secret name', async () => {
    renderModal({
      initialData: upgradeInitialData,
      initialAuth: null,
    })

    // Expand auth and pick Cluster Secret without typing a name.
    fireEvent.click(screen.getByRole('button', { name: /^Configure$/i }))
    fireEvent.click(screen.getByRole('radio', { name: /Cluster Secret/i }))
    fireEvent.click(screen.getByRole('button', { name: /Save & Upgrade Release/i }))

    await waitFor(() => {
      expect(screen.getByText(/Select or type a Cluster Secret name/i)).toBeInTheDocument()
    })
    expect(helmApi.installOrUpgradeHelmRelease).not.toHaveBeenCalled()
  })

  it('auto-expands the auth section with a prompt when the registry returns 401, keeping the error banner', async () => {
    vi.mocked(helmApi.installOrUpgradeHelmRelease).mockRejectedValue(
      new Error(
        'Helm operation failed (exit code 1): GET https://ghcr.io/v2/ckchessmaster/charts/resilience-reset/blobs/sha256: 401 unauthorized: authentication required'
      )
    )

    renderModal({
      initialData: upgradeInitialData,
      initialAuth: null,
    })

    fireEvent.click(screen.getByRole('button', { name: /Save & Upgrade Release/i }))

    await waitFor(() => {
      expect(screen.getByText(/401 unauthorized: authentication required/)).toBeInTheDocument()
    })
    // Error banner stays visible AND the auth section auto-expands with guidance.
    expect(screen.getByText('Helm Deployment Failed')).toBeInTheDocument()
    expect(screen.getByText(/The registry rejected this release/)).toBeInTheDocument()
    expect(screen.getByRole('radio', { name: /Cluster Secret/i })).toBeInTheDocument()
  })

  it('visibly surfaces 500 and network errors instead of swallowing them', async () => {
    vi.mocked(helmApi.installOrUpgradeHelmRelease).mockRejectedValue(
      new Error('Failed to fetch: server responded 500')
    )

    renderModal({
      initialData: upgradeInitialData,
    })

    fireEvent.click(screen.getByRole('button', { name: /Save & Upgrade Release/i }))

    await waitFor(() => {
      expect(screen.getByText(/server responded 500/)).toBeInTheDocument()
    })
  })

  it('does not reset edits, auth selection, or banners when initialData/availableNamespaces references change', async () => {
    const queryClient = createQueryClient()
    const modal = (
      <QueryClientProvider client={queryClient}>
        <InstallHelmModal
          open={true}
          onClose={vi.fn()}
          clusterId="cluster-1"
          availableNamespaces={['monitoring']}
          initialData={{ ...upgradeInitialData }}
        />
      </QueryClientProvider>
    )
    const { rerender } = render(modal)

    // User edits values and expands+selects auth while the modal is open.
    fireEvent.change(getValuesTextarea(), { target: { value: 'replicaCount: 3' } })
    fireEvent.click(screen.getByRole('button', { name: /^Configure$/i }))
    fireEvent.click(screen.getByRole('radio', { name: /Cluster Secret/i }))

    // Background list refetch produces NEW object references for the same entity identity.
    rerender(
      <QueryClientProvider client={queryClient}>
        <InstallHelmModal
          open={true}
          onClose={vi.fn()}
          clusterId="cluster-1"
          availableNamespaces={['monitoring', 'apps', 'kube-system']}
          initialData={{ ...upgradeInitialData }}
        />
      </QueryClientProvider>
    )

    // Nothing may be wiped: values, auth mode, and the expanded section all persist.
    expect(getValuesTextarea().value).toBe('replicaCount: 3')
    expect(screen.getByRole('radio', { name: /Cluster Secret/i })).toBeChecked()
  })

  it('syncs a changed initialAuth while open without wiping values when auth is untouched', async () => {
    const queryClient = createQueryClient()
    const renderWith = (initialAuth: helmApi.HelmReleaseAuth | null) => (
      <QueryClientProvider client={queryClient}>
        <InstallHelmModal
          open={true}
          onClose={vi.fn()}
          clusterId="cluster-1"
          initialData={{ ...upgradeInitialData }}
          initialAuth={initialAuth}
        />
      </QueryClientProvider>
    )

    const { rerender } = render(renderWith({ authType: 'secret', registrySecretName: 'old-secret' }))
    expect((screen.getByPlaceholderText('Or type secret name') as HTMLInputElement).value).toBe('old-secret')

    // User edits values but does NOT touch any auth input.
    fireEvent.change(getValuesTextarea(), { target: { value: 'replicaCount: 5' } })

    // Parent updates the persisted binding while the modal stays open.
    rerender(renderWith({ authType: 'secret', registrySecretName: 'new-secret' }))

    // The new binding is synced into the auth section ...
    await waitFor(() => {
      expect((screen.getByPlaceholderText('Or type secret name') as HTMLInputElement).value).toBe('new-secret')
    })
    // ... and nothing else was reset by a full-modal re-initialization.
    expect(getValuesTextarea().value).toBe('replicaCount: 5')
    expect(screen.getByRole('radio', { name: /Cluster Secret/i })).toBeChecked()
  })

  it('preserves the error banner and auth prompt when initialAuth changes while open', async () => {
    vi.mocked(helmApi.installOrUpgradeHelmRelease).mockRejectedValue(
      new Error('401 unauthorized: authentication required')
    )

    const queryClient = createQueryClient()
    const renderWith = (initialAuth: helmApi.HelmReleaseAuth | null) => (
      <QueryClientProvider client={queryClient}>
        <InstallHelmModal
          open={true}
          onClose={vi.fn()}
          clusterId="cluster-1"
          initialData={{ ...upgradeInitialData }}
          initialAuth={initialAuth}
        />
      </QueryClientProvider>
    )

    const { rerender } = render(renderWith(null))

    fireEvent.click(screen.getByRole('button', { name: /Save & Upgrade Release/i }))
    await waitFor(() => {
      expect(screen.getByText(/401 unauthorized: authentication required/)).toBeInTheDocument()
    })
    expect(screen.getByText(/The registry rejected this release/)).toBeInTheDocument()

    // Parent updates the binding while the modal is open and the user has not touched auth.
    rerender(renderWith({ authType: 'secret', registrySecretName: 'ghcr-pull-secret' }))

    // Error banner + prompt survive; the synced secret is applied without a full reset.
    expect(screen.getByText(/401 unauthorized: authentication required/)).toBeInTheDocument()
    expect(screen.getByText(/The registry rejected this release/)).toBeInTheDocument()
    await waitFor(() => {
      expect((screen.getByPlaceholderText('Or type secret name') as HTMLInputElement).value).toBe('ghcr-pull-secret')
    })
  })

  it('does not overwrite user auth edits when initialAuth changes while open', async () => {
    const queryClient = createQueryClient()
    const renderWith = (initialAuth: helmApi.HelmReleaseAuth | null) => (
      <QueryClientProvider client={queryClient}>
        <InstallHelmModal
          open={true}
          onClose={vi.fn()}
          clusterId="cluster-1"
          initialData={{ ...upgradeInitialData }}
          initialAuth={initialAuth}
        />
      </QueryClientProvider>
    )

    const { rerender } = render(renderWith({ authType: 'secret', registrySecretName: 'old-secret' }))

    // User switches to credentials mode (auth edited → sync must back off).
    fireEvent.click(screen.getByRole('radio', { name: /Username & Token \/ Password/i }))

    rerender(renderWith({ authType: 'credentials', registryUsername: 'serveruser', hasRegistryCredentials: true }))

    // The user's selection and empty username input are preserved — not stomped by the parent.
    expect(screen.getByRole('radio', { name: /Username & Token \/ Password/i })).toBeChecked()
    expect(screen.getByRole('radio', { name: /Cluster Secret/i })).not.toBeChecked()
    expect((screen.getByPlaceholderText('e.g. ckchessmaster or GitHub username') as HTMLInputElement).value).toBe('')
  })

  it('hydrates auth state from a late detail response when the user has not touched auth', async () => {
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
      valuesYaml: null,
      registryAuth: { authType: 'secret', registrySecretName: 'ghcr-pull-secret' },
    })

    renderModal({
      initialData: upgradeInitialData,
      initialAuth: null,
    })

    await waitFor(() => {
      expect(screen.getByRole('radio', { name: /Cluster Secret/i })).toBeChecked()
    })
    const secretInput = screen.getByPlaceholderText('Or type secret name') as HTMLInputElement
    expect(secretInput.value).toBe('ghcr-pull-secret')
  })
})