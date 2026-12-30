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
})