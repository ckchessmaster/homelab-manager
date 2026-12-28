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
    expect(systemApi.fetchSystemLogs).toHaveBeenNthCalledWith(
      1,
      {
        minLevel: undefined,
        category: undefined,
        search: undefined,
        limit: 300,
        tail: true,
      },
      { signal: expect.any(AbortSignal) }
    )

    // Manual refresh triggers incremental fetch with sinceId=10
    fireEvent.click(screen.getByTitle('Refresh now'))

    expect(await screen.findByText('Incremental line 11')).toBeInTheDocument()
    expect(screen.getByText('Initial line 10')).toBeInTheDocument()
    expect(systemApi.fetchSystemLogs).toHaveBeenNthCalledWith(
      2,
      {
        minLevel: undefined,
        category: undefined,
        search: undefined,
        sinceId: 10,
        limit: 300,
        tail: true,
      },
      { signal: expect.any(AbortSignal) }
    )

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

  it('displays 0 totalAvailable when filter matches no lines even if buffer has entries', async () => {
    vi.mocked(systemApi.fetchSystemLogs).mockResolvedValueOnce({
      logs: [],
      stats: { totalCount: 1200, errorCount: 2, warningCount: 5, infoCount: 1193, debugCount: 0, capacity: 2500 },
      totalAvailable: 0,
    })

    renderView()

    expect(await screen.findByText('Showing 0 / 0 lines')).toBeInTheDocument()
  })

  it('ignores stale in-flight poll responses after filter change', async () => {
    let resolveStale!: (value: systemApi.SystemLogResponseDto) => void
    const stalePromise = new Promise<systemApi.SystemLogResponseDto>((resolve) => {
      resolveStale = resolve
    })

    vi.mocked(systemApi.fetchSystemLogs)
      .mockImplementationOnce((_params, options) => {
        expect(options?.signal).toBeInstanceOf(AbortSignal)
        return stalePromise
      })
      .mockResolvedValueOnce({
        logs: [
          {
            id: 50,
            timestamp: '2026-12-28T01:05:00Z',
            logLevel: 'Error',
            category: 'ControlPlane.Api.Filtered',
            message: 'Filtered error line 50',
          },
        ],
        stats: { totalCount: 100, errorCount: 1, warningCount: 0, infoCount: 99, debugCount: 0, capacity: 2500 },
        totalAvailable: 1,
      })

    renderView()

    // Change min-level filter while the initial unfiltered poll is still in flight
    fireEvent.change(screen.getByRole('combobox'), { target: { value: 'Error' } })

    expect(await screen.findByText('Filtered error line 50')).toBeInTheDocument()

    // Now resolve the stale unfiltered response (even ignoring AbortSignal)
    resolveStale({
      logs: [
        {
          id: 99,
          timestamp: '2026-12-28T01:04:00Z',
          logLevel: 'Information',
          category: 'ControlPlane.Api.Stale',
          message: 'Stale unfiltered line 99',
        },
      ],
      stats: { totalCount: 100, errorCount: 1, warningCount: 0, infoCount: 99, debugCount: 0, capacity: 2500 },
      totalAvailable: 100,
    })

    await waitFor(() => {
      expect(screen.queryByText('Stale unfiltered line 99')).not.toBeInTheDocument()
      expect(screen.getByText('Filtered error line 50')).toBeInTheDocument()
      expect(screen.getByText('Showing 1 / 1 lines')).toBeInTheDocument()
    })
  })

  it('ignores stale in-flight poll responses after clear', async () => {
    let resolveInFlight!: (value: systemApi.SystemLogResponseDto) => void
    const inFlightPromise = new Promise<systemApi.SystemLogResponseDto>((resolve) => {
      resolveInFlight = resolve
    })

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
      .mockImplementationOnce(() => inFlightPromise)
      .mockResolvedValueOnce({
        logs: [],
        stats: { totalCount: 0, errorCount: 0, warningCount: 0, infoCount: 0, debugCount: 0, capacity: 2500 },
        totalAvailable: 0,
      })

    vi.mocked(systemApi.clearSystemLogs).mockResolvedValueOnce({ message: 'cleared' })

    renderView()

    expect(await screen.findByText('Initial line 10')).toBeInTheDocument()

    // Start an incremental poll that stays in flight
    fireEvent.click(screen.getByTitle('Refresh now'))

    // Clear logs while that poll is still in flight
    fireEvent.click(screen.getByTitle('Clear in-memory logs buffer'))
    fireEvent.click(screen.getByRole('button', { name: /Clear All Logs/i }))

    await waitFor(() => {
      expect(systemApi.clearSystemLogs).toHaveBeenCalledTimes(1)
      expect(screen.queryByText('Initial line 10')).not.toBeInTheDocument()
    })

    // Resolve the pre-clear poll late; it must NOT re-populate logs or overwrite stats/totalAvailable
    resolveInFlight({
      logs: [
        {
          id: 11,
          timestamp: '2026-12-28T01:00:02Z',
          logLevel: 'Warning',
          category: 'ControlPlane.Api.PreClear',
          message: 'Pre-clear stale line 11',
        },
      ],
      stats: { totalCount: 2, errorCount: 0, warningCount: 1, infoCount: 1, debugCount: 0, capacity: 2500 },
      totalAvailable: 1,
    })

    await waitFor(() => {
      expect(screen.queryByText('Pre-clear stale line 11')).not.toBeInTheDocument()
      expect(screen.getByText('Showing 0 / 0 lines')).toBeInTheDocument()
    })
  })
})
