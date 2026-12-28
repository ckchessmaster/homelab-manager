import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { SystemLogsView } from './SystemLogsView'
import * as systemApi from '../../api/system'

vi.mock('../../api/system', async () => {
  const actual = await vi.importActual<typeof import('../../api/system')>('../../api/system')
  return {
    ...actual,
    fetchSystemLogs: vi.fn(),
    clearSystemLogs: vi.fn(),
  }
})

function renderView() {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false } },
  })
  return render(
    <QueryClientProvider client={queryClient}>
      <SystemLogsView />
    </QueryClientProvider>
  )
}

describe('SystemLogsView', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('loads initial logs, appends incrementally with sinceId on refresh, and resets on clear', async () => {
    vi.mocked(systemApi.fetchSystemLogs)
      .mockResolvedValueOnce({
        logs: [
          {
            id: 10,
            timestamp: '2026-12-28T01:00:00Z',
            logLevel: 'Information',
            category: 'ControlPlane.Api.Test',
            message: 'Initial line 10',
          },
        ],
        stats: { totalCount: 1, errorCount: 0, warningCount: 0, infoCount: 1, debugCount: 0, capacity: 2500 },
        totalAvailable: 1,
      })
      .mockResolvedValueOnce({
        logs: [
          {
            id: 11,
            timestamp: '2026-12-28T01:00:02Z',
            logLevel: 'Warning',
            category: 'ControlPlane.Api.Test',
            message: 'Incremental line 11',
          },
        ],
        stats: { totalCount: 2, errorCount: 0, warningCount: 1, infoCount: 1, debugCount: 0, capacity: 2500 },
        totalAvailable: 1,
      })

    vi.mocked(systemApi.clearSystemLogs).mockResolvedValueOnce({ message: 'cleared' })

    renderView()

    expect(await screen.findByText('Initial line 10')).toBeInTheDocument()
    expect(systemApi.fetchSystemLogs).toHaveBeenNthCalledWith(1, {
      minLevel: undefined,
      category: undefined,
      search: undefined,
      limit: 300,
      tail: true,
    })

    // Manual refresh triggers incremental fetch with sinceId=10
    fireEvent.click(screen.getByTitle('Refresh now'))

    expect(await screen.findByText('Incremental line 11')).toBeInTheDocument()
    expect(screen.getByText('Initial line 10')).toBeInTheDocument()
    expect(systemApi.fetchSystemLogs).toHaveBeenNthCalledWith(2, {
      minLevel: undefined,
      category: undefined,
      search: undefined,
      sinceId: 10,
      limit: 300,
      tail: true,
    })

    // Clear resets displayed logs and cursor
    vi.mocked(systemApi.fetchSystemLogs).mockResolvedValueOnce({
      logs: [],
      stats: { totalCount: 0, errorCount: 0, warningCount: 0, infoCount: 0, debugCount: 0, capacity: 2500 },
      totalAvailable: 0,
    })

    fireEvent.click(screen.getByTitle('Clear in-memory logs buffer'))
    fireEvent.click(screen.getByRole('button', { name: /Clear All Logs/i }))

    await waitFor(() => {
      expect(systemApi.clearSystemLogs).toHaveBeenCalledTimes(1)
      expect(screen.queryByText('Initial line 10')).not.toBeInTheDocument()
    })
  })
})
