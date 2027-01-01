import { useCallback, useEffect, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import {
  fetchProxmoxTaskStatus,
  type ProxmoxPowerActionResponse,
} from '../../api/hosts'
import { HOSTS_QUERY_KEY } from './useHosts'

/** Terminal banner states for a tracked Proxmox power task. */
export type ProxmoxTaskBannerStatus = 'polling' | 'success' | 'warning' | 'error'

export interface ProxmoxTaskState {
  upid: string
  /** Power action name ('start' | 'shutdown' | 'reboot' | 'stop' | 'reset'). */
  action: string
  hostname: string
  status: ProxmoxTaskBannerStatus
  message: string
}

const POLL_INTERVAL_MS = 1500
const POLL_DEADLINE_MS = 90_000

/** Present-tense verbs used by the progress banner per power action. */
export const PROXMOX_ACTION_VERBS: Record<string, string> = {
  start: 'Starting',
  shutdown: 'Shutting down',
  reboot: 'Rebooting',
  stop: 'Stopping',
  reset: 'Resetting',
}

/** Past participles used by terminal (completed/failed) banner messages. */
export const PROXMOX_ACTION_PAST: Record<string, string> = {
  start: 'started',
  shutdown: 'shut down',
  reboot: 'rebooted',
  stop: 'stopped',
  reset: 'reset',
}

/**
 * Tracks an asynchronous Proxmox power task (by UPID) with bounded polling.
 *
 * Design constraints (see plan §4):
 *  - Polling is keyed on the host ID string, never object references, so the
 *    10s `useHosts()` background refetch cannot wipe an active banner.
 *  - Every poll carries an `AbortSignal` plus a monotonic sequence guard; the
 *    loop is cancelled cleanly on unmount, on `scopeHostId` change, or when a
 *    newer task supersedes it.
 *  - When the task reaches a terminal state (`isStopped`), the hosts inventory
 *    and per-host vitals queries are invalidated so refreshed power state
 *    lands in the list views immediately.
 *  - Non-abort polling failures (403/500/502/network) stop the loop and
 *    surface the exact error message in the banner.
 */
export function useProxmoxTaskTracker(scopeHostId?: string | null) {
  const queryClient = useQueryClient()
  const [taskState, setTaskState] = useState<ProxmoxTaskState | null>(null)

  const seqRef = useRef(0)
  const abortRef = useRef<AbortController | null>(null)
  const timerRef = useRef<ReturnType<typeof setTimeout> | null>(null)

  const stopPolling = useCallback(() => {
    seqRef.current += 1
    if (timerRef.current !== null) {
      clearTimeout(timerRef.current)
      timerRef.current = null
    }
    if (abortRef.current) {
      abortRef.current.abort()
      abortRef.current = null
    }
  }, [])

  // Cancel in-flight polling and drop the banner when the component unmounts
  // or the scoped host changes (e.g. the details drawer switches hosts).
  useEffect(() => {
    return () => {
      stopPolling()
      setTaskState(null)
    }
  }, [scopeHostId, stopPolling])

  const trackTask = useCallback(
    (response: ProxmoxPowerActionResponse) => {
      stopPolling()
      const seq = seqRef.current
      const controller = new AbortController()
      abortRef.current = controller
      const startedAt = Date.now()

      setTaskState({
        upid: response.upid,
        action: response.action,
        hostname: response.hostname,
        status: 'polling',
        message: `${PROXMOX_ACTION_VERBS[response.action] ?? 'Processing'} ${response.hostname}...`,
      })

      const finish = (status: ProxmoxTaskBannerStatus, message: string) => {
        if (seq !== seqRef.current) return
        if (timerRef.current !== null) {
          clearTimeout(timerRef.current)
          timerRef.current = null
        }
        if (abortRef.current === controller) {
          abortRef.current = null
        }
        setTaskState({
          upid: response.upid,
          action: response.action,
          hostname: response.hostname,
          status,
          message,
        })
      }

      const poll = async () => {
        if (seq !== seqRef.current) return

        if (Date.now() - startedAt > POLL_DEADLINE_MS) {
          finish(
            'warning',
            `The ${response.action} task for ${response.hostname} is still running after ${Math.round(
              POLL_DEADLINE_MS / 1000
            )}s — verify completion in the Proxmox VE task queue.`
          )
          return
        }

        try {
          const status = await fetchProxmoxTaskStatus(
            response.hostId,
            response.upid,
            controller.signal
          )
          if (seq !== seqRef.current || controller.signal.aborted) return

          if (status.isStopped) {
            // Terminal state — refresh cached inventory + vitals immediately.
            queryClient.invalidateQueries({ queryKey: HOSTS_QUERY_KEY })
            queryClient.invalidateQueries({
              queryKey: [...HOSTS_QUERY_KEY, response.hostId, 'vitals'],
            })

            const past = PROXMOX_ACTION_PAST[response.action] ?? 'processed'
            if (status.isSuccess && !status.hasWarnings) {
              finish('success', `${response.hostname} ${past} successfully.`)
            } else if (status.isSuccess && status.hasWarnings) {
              finish(
                'warning',
                `${response.hostname} ${past} with warnings (exit status: ${status.exitStatus ?? 'unknown'}).`
              )
            } else {
              finish(
                'error',
                `The ${response.action} task for ${response.hostname} failed (exit status: ${status.exitStatus ?? 'unknown'}).`
              )
            }
            return
          }

          // Still running — schedule the next bounded poll.
          timerRef.current = setTimeout(poll, POLL_INTERVAL_MS)
        } catch (err) {
          // Intentional aborts (unmount, host switch, superseded task) are silent.
          if (controller.signal.aborted || seq !== seqRef.current) return
          finish(
            'error',
            err instanceof Error
              ? err.message
              : 'Failed to query the Proxmox task status.'
          )
        }
      }

      timerRef.current = setTimeout(poll, POLL_INTERVAL_MS)
    },
    [queryClient, stopPolling]
  )

  /** Dismiss the banner and cancel any in-flight polling. */
  const clearTask = useCallback(() => {
    stopPolling()
    setTaskState(null)
  }, [stopPolling])

  return {
    taskState,
    trackTask,
    clearTask,
    isPolling: taskState?.status === 'polling',
  }
}