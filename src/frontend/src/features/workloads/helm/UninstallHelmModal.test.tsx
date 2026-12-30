import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, expect, it, vi, beforeEach } from 'vitest'
import { UninstallHelmModal } from './UninstallHelmModal'
import * as helmApi from '../../../api/helm'

vi.mock('../../../api/helm', async () => {
  const actual = await vi.importActual<typeof import('../../../api/helm')>('../../../api/helm')
  return {
    ...actual,
    uninstallHelmRelease: vi.fn(),
  }
})

const release: helmApi.HelmReleaseSummary = {
  name: 'promtail',
  namespace: 'monitoring',
  revision: 1,
  updated: '2026-10-03T00:00:00Z',
  status: 'deployed',
  chart: 'promtail-6.16.6',
  chartName: 'promtail',
  chartVersion: '6.16.6',
  appVersion: '2.9.3',
}

describe('UninstallHelmModal', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    localStorage.clear()
  })

  it('removes both the repo and values backup keys from localStorage on successful uninstall', async () => {
    localStorage.setItem('helm_repo_cluster-1_monitoring_promtail', 'https://grafana.github.io/helm-charts')
    localStorage.setItem('helm_values_cluster-1_monitoring_promtail', 'image:\n  tag: 1.0.2')

    vi.mocked(helmApi.uninstallHelmRelease).mockResolvedValue({
      success: true,
      message: "Release 'promtail' uninstalled successfully.",
      releaseName: 'promtail',
    })

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
    })

    render(
      <QueryClientProvider client={queryClient}>
        <UninstallHelmModal
          open={true}
          onClose={vi.fn()}
          clusterId="cluster-1"
          release={release}
        />
      </QueryClientProvider>
    )

    fireEvent.change(screen.getByPlaceholderText('promtail'), { target: { value: 'promtail' } })
    fireEvent.click(screen.getByRole('button', { name: /Uninstall Release/i }))

    await waitFor(() => {
      expect(helmApi.uninstallHelmRelease).toHaveBeenCalledWith('cluster-1', 'monitoring', 'promtail')
    })

    await waitFor(() => {
      expect(localStorage.getItem('helm_repo_cluster-1_monitoring_promtail')).toBeNull()
      expect(localStorage.getItem('helm_values_cluster-1_monitoring_promtail')).toBeNull()
    })
  })
})