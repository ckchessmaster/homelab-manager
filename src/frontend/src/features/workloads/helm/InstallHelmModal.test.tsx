import { fireEvent, render, screen, waitFor } from '@testing-library/react'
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
})
