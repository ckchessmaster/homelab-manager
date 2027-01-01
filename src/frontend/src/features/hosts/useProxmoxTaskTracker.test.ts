import { createElement } from 'react'
import type { ReactNode } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, renderHook } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useProxmoxTaskTracker } from './useProxmoxTaskTracker'
import * as hostsApi from '../../api/hosts'
import type {
  ProxmoxPowerActionResponse,
  ProxmoxTaskStatusDto,
} from '../../api/hosts'

vi.mock('../../api/hosts', async () => {
  const actual = await vi.importActual<typeof import('../../api/hosts')>(
    '../../api/hosts'
  )
  return {
    ...actual,
    fetchProxmoxTaskStatus: vi.fn(),
  }
})

const powerResponse: ProxmoxPowerActionResponse = {
  hostId: 'host-1',
  hostname: 'lab-worker-offline',
  node: 'pve1',
  vmid: 109,
  vmType: 'qemu',
  action: 'start',
  upid: 'UPID:pve1:00000001:00000001:00000001:qmstart:109:root@pam:',
  initiatedBy: 'operator@test',
  message: 'Proxmox start action accepted.',
}

function taskStatus(overrides: Partial<ProxmoxTaskStatusDto> = {}): ProxmoxTaskStatusDto {
  return {
    upid: powerResponse.upid,
    node: 'pve1',
    status: 'running',
    exitStatus: null,
    isStopped: false,
    isSuccess: false,
    hasWarnings: false,
    type: 'qmstart',
    user: 'root@pam',
    startTime: 1767225600,
    ...overrides,
  }
}

function makeWrapper() {
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  const invalidateSpy = vi.spyOn(qc, 'invalidateQueries')
  const wrapper = ({ children }: { children: ReactNode }) =>
    createElement(QueryClientProvider, { client: qc }, children)
  return { qc, wrapper, invalidateSpy }
}

describe('useProxmoxTaskTracker', () => {
  beforeEach(() => {
    vi.useFakeTimers()
    vi.mocked(hostsApi.fetchProxmoxTaskStatus).mockReset()
  })

  afterEach(() => {
    vi.useRealTimers()
    vi.restoreAllMocks()
  })

  it('polls with an AbortSignal and completes with a success banner + cache invalidation', async () => {
    vi.mocked(hostsApi.fetchProxmoxTaskStatus)
      .mockResolvedValueOnce(taskStatus()) // still running
      .mockResolvedValueOnce(
        taskStatus({ status: 'stopped', isStopped: true, exitStatus: 'OK', isSuccess: true })
      )
    const { wrapper, invalidateSpy } = makeWrapper()
    const { result } = renderHook(() => useProxmoxTaskTracker('host-1'), { wrapper })

    act(() => {
      result.current.trackTask(powerResponse)
    })
    expect(result.current.taskState?.status).toBe('polling')
    expect(result.current.taskState?.message).toContain('Starting lab-worker-offline')
    expect(result.current.isPolling).toBe(true)

    await act(async () => {
      await vi.advanceTimersByTimeAsync(1500)
    })
    expect(hostsApi.fetchProxmoxTaskStatus).toHaveBeenCalledTimes(1)
    expect(hostsApi.fetchProxmoxTaskStatus).toHaveBeenCalledWith(
      powerResponse.hostId,
      powerResponse.upid,
      expect.any(AbortSignal)
    )
    expect(result.current.taskState?.status).toBe('polling')

    await act(async () => {
      await vi.advanceTimersByTimeAsync(1500)
    })
    expect(result.current.taskState?.status).toBe('success')
    expect(result.current.taskState?.message).toContain('started successfully')
    expect(result.current.isPolling).toBe(false)
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ['hosts'] })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ['hosts', 'host-1', 'vitals'] })

    // Terminal state → no further polls.
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5000)
    })
    expect(hostsApi.fetchProxmoxTaskStatus).toHaveBeenCalledTimes(2)
  })

  it('surfaces a warning banner when the task completes with warnings', async () => {
    vi.mocked(hostsApi.fetchProxmoxTaskStatus).mockResolvedValue(
      taskStatus({
        status: 'stopped',
        isStopped: true,
        exitStatus: 'OKAY',
        isSuccess: true,
        hasWarnings: true,
      })
    )
    const { wrapper } = makeWrapper()
    const { result } = renderHook(() => useProxmoxTaskTracker('host-1'), { wrapper })

    act(() => {
      result.current.trackTask(powerResponse)
    })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1500)
    })

    expect(result.current.taskState?.status).toBe('warning')
    expect(result.current.taskState?.message).toContain('with warnings')
    expect(result.current.taskState?.message).toContain('OKAY')
  })

  it('surfaces an error banner when the task exits non-OK', async () => {
    vi.mocked(hostsApi.fetchProxmoxTaskStatus).mockResolvedValue(
      taskStatus({
        status: 'stopped',
        isStopped: true,
        exitStatus: 'ERROR',
        isSuccess: false,
      })
    )
    const { wrapper } = makeWrapper()
    const { result } = renderHook(() => useProxmoxTaskTracker('host-1'), { wrapper })

    act(() => {
      result.current.trackTask(powerResponse)
    })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1500)
    })

    expect(result.current.taskState?.status).toBe('error')
    expect(result.current.taskState?.message).toContain('failed')
    expect(result.current.taskState?.message).toContain('ERROR')
  })

  it('stops polling and visibly surfaces non-abort polling errors (500/502/network)', async () => {
    vi.mocked(hostsApi.fetchProxmoxTaskStatus).mockRejectedValue(new Error('HTTP 502'))
    const { wrapper } = makeWrapper()
    const { result } = renderHook(() => useProxmoxTaskTracker('host-1'), { wrapper })

    act(() => {
      result.current.trackTask(powerResponse)
    })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1500)
    })

    expect(result.current.taskState?.status).toBe('error')
    expect(result.current.taskState?.message).toContain('HTTP 502')
    expect(result.current.isPolling).toBe(false)

    // Polling stopped — no retry loop after a surfaced failure.
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5000)
    })
    expect(hostsApi.fetchProxmoxTaskStatus).toHaveBeenCalledTimes(1)
  })

  it('aborts in-flight polling and timers on unmount', async () => {
    vi.mocked(hostsApi.fetchProxmoxTaskStatus).mockResolvedValue(taskStatus())
    const { wrapper } = makeWrapper()
    const { result, unmount } = renderHook(() => useProxmoxTaskTracker('host-1'), {
      wrapper,
    })

    act(() => {
      result.current.trackTask(powerResponse)
    })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1500)
    })
    expect(hostsApi.fetchProxmoxTaskStatus).toHaveBeenCalledTimes(1)
    const signal = vi.mocked(hostsApi.fetchProxmoxTaskStatus).mock.calls[0][2] as AbortSignal

    unmount()
    expect(signal.aborted).toBe(true)

    await act(async () => {
      await vi.advanceTimersByTimeAsync(10_000)
    })
    expect(hostsApi.fetchProxmoxTaskStatus).toHaveBeenCalledTimes(1)
  })

  it('aborts polling and clears the banner when the scoped host changes', async () => {
    vi.mocked(hostsApi.fetchProxmoxTaskStatus).mockResolvedValue(taskStatus())
    const { wrapper } = makeWrapper()
    const { result, rerender } = renderHook(
      ({ hostId }: { hostId: string }) => useProxmoxTaskTracker(hostId),
      { wrapper, initialProps: { hostId: 'host-a' } }
    )

    act(() => {
      result.current.trackTask(powerResponse)
    })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1500)
    })
    const signal = vi.mocked(hostsApi.fetchProxmoxTaskStatus).mock.calls[0][2] as AbortSignal
    expect(result.current.taskState?.status).toBe('polling')

    rerender({ hostId: 'host-b' })
    expect(result.current.taskState).toBeNull()
    expect(signal.aborted).toBe(true)

    await act(async () => {
      await vi.advanceTimersByTimeAsync(10_000)
    })
    expect(hostsApi.fetchProxmoxTaskStatus).toHaveBeenCalledTimes(1)
  })

  it('stops with a warning banner after the 90s polling deadline', async () => {
    vi.mocked(hostsApi.fetchProxmoxTaskStatus).mockResolvedValue(taskStatus()) // never stops
    const { wrapper } = makeWrapper()
    const { result } = renderHook(() => useProxmoxTaskTracker('host-1'), { wrapper })

    act(() => {
      result.current.trackTask(powerResponse)
    })
    for (let i = 0; i < 61; i++) {
      await act(async () => {
        await vi.advanceTimersByTimeAsync(1500)
      })
    }

    expect(result.current.taskState?.status).toBe('warning')
    expect(result.current.taskState?.message).toContain('still running')
    expect(result.current.isPolling).toBe(false)
  })

  it('clearTask cancels polling and dismisses the banner', async () => {
    vi.mocked(hostsApi.fetchProxmoxTaskStatus).mockResolvedValue(taskStatus())
    const { wrapper } = makeWrapper()
    const { result } = renderHook(() => useProxmoxTaskTracker('host-1'), { wrapper })

    act(() => {
      result.current.trackTask(powerResponse)
    })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1500)
    })

    act(() => {
      result.current.clearTask()
    })
    expect(result.current.taskState).toBeNull()

    await act(async () => {
      await vi.advanceTimersByTimeAsync(10_000)
    })
    expect(hostsApi.fetchProxmoxTaskStatus).toHaveBeenCalledTimes(1)
  })

  it('a newer trackTask supersedes the previous poll without leaking requests', async () => {
    vi.mocked(hostsApi.fetchProxmoxTaskStatus).mockResolvedValue(taskStatus())
    const { wrapper } = makeWrapper()
    const { result } = renderHook(() => useProxmoxTaskTracker('host-1'), { wrapper })

    act(() => {
      result.current.trackTask(powerResponse)
    })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1500)
    })
    const firstSignal = vi.mocked(hostsApi.fetchProxmoxTaskStatus).mock.calls[0][2] as AbortSignal
    expect(firstSignal.aborted).toBe(false)

    const shutdownResponse: ProxmoxPowerActionResponse = {
      ...powerResponse,
      action: 'shutdown',
      upid: 'UPID:pve1:00000002:00000001:00000001:qmshutdown:109:root@pam:',
    }
    act(() => {
      result.current.trackTask(shutdownResponse)
    })
    expect(result.current.taskState?.action).toBe('shutdown')
    // Superseded task's in-flight controller is aborted.
    expect(firstSignal.aborted).toBe(true)

    await act(async () => {
      await vi.advanceTimersByTimeAsync(1500)
    })
    expect(result.current.taskState?.status).toBe('polling')
    // The superseding task polls with its own UPID; the old one never resumes.
    const secondCall = vi.mocked(hostsApi.fetchProxmoxTaskStatus).mock.calls.at(-1)
    expect(secondCall?.[1]).toBe(shutdownResponse.upid)
  })
})