import { renderHook, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import type { ReactNode } from 'react'
import { useHelmReleases } from './useHelm'
import * as helmApi from '../../../api/helm'

vi.mock('../../../api/helm', async () => {
  const actual = await vi.importActual<typeof import('../../../api/helm')>('../../../api/helm')
  return {
    ...actual,
    getHelmReleases: vi.fn(),
  }
})

describe('useHelmReleases', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('does not fetch when disabled via options.enabled=false', () => {
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    )

    renderHook(() => useHelmReleases('cluster-1', undefined, { enabled: false }), { wrapper })
    expect(helmApi.getHelmReleases).not.toHaveBeenCalled()
  })

  it('fetches when enabled', async () => {
    vi.mocked(helmApi.getHelmReleases).mockResolvedValueOnce([])
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    )

    const { result } = renderHook(() => useHelmReleases('cluster-1', undefined, { enabled: true }), { wrapper })
    await waitFor(() => expect(result.current.isSuccess).toBe(true))
    expect(helmApi.getHelmReleases).toHaveBeenCalledTimes(1)
  })
})
