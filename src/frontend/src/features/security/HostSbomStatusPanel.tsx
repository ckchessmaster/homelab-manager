import { useEffect, useRef, useState } from 'react'
import { Badge } from '../../components/ui/badge'
import { Button } from '../../components/ui/button'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../../components/ui/table'
import { RoleGate } from '../auth/RoleGate'
import { useIsMobile } from '../../hooks/useMediaQuery'
import {
  useCancelAllHostSboms,
  useCancelHostSbom,
  useCollectAllHostSboms,
  useCollectHostSbom,
  useHostSboms,
  useUpdateHostSbomSettings,
} from './useSecurityAudit'
import type { HostSbomStatusDto } from '../../api/security'
import { FileArchive, Play, RefreshCw, Radar, Square, XCircle } from 'lucide-react'

export interface HostSbomStatusPanelProps {
  /** Called after a successful collect dispatch so the parent can surface a toast. */
  onCollectDispatched?: (hostname: string) => void
}

function formatBytes(bytes: number): string {
  if (!bytes) return '—'
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`
}

function formatRelativeTime(iso?: string | null): string {
  if (!iso) return 'Never'
  try {
    const diffMs = Date.now() - new Date(iso).getTime()
    const minutes = Math.round(diffMs / 60000)
    if (minutes < 1) return 'Just now'
    if (minutes < 60) return `${minutes}m ago`
    const hours = Math.round(minutes / 60)
    if (hours < 24) return `${hours}h ago`
    const days = Math.round(hours / 24)
    return `${days}d ago`
  } catch {
    return 'Unknown'
  }
}

/**
 * Collection status badge: surfaces the in-flight 'Collecting' state and
 * persistent 'Failed' diagnostics (with the truncated API error as tooltip)
 * instead of the previous binary None/Collected pill.
 */
function SbomStatusBadge({ host, mobile = false }: { host: HostSbomStatusDto; mobile?: boolean }) {
  if (host.lastCollectStatus === 'Collecting') {
    return (
      <Badge
        variant="info"
        pulse
        className="text-[10px] px-1.5 py-0 shrink-0"
        title={`Collection dispatched ${formatRelativeTime(host.lastCollectAttemptAt)}`}
        data-testid={`sbom-status-collecting-${host.hostId}`}
      >
        Collecting…
      </Badge>
    )
  }

  if (host.lastCollectStatus === 'Failed') {
    return (
      <Badge
        variant="destructive"
        className="text-[10px] px-1.5 py-0 shrink-0"
        title={host.lastCollectError ?? 'Last SBOM collection attempt failed.'}
        data-testid={`sbom-status-failed-${host.hostId}`}
      >
        Failed
      </Badge>
    )
  }

  if (host.lastCollectStatus === 'Cancelled') {
    return (
      <Badge
        variant="warning"
        className="text-[10px] px-1.5 py-0 shrink-0"
        title="Last SBOM collection was cancelled."
        data-testid={`sbom-status-cancelled-${host.hostId}`}
      >
        Cancelled
      </Badge>
    )
  }

  if (host.hasSbom) {
    return (
      <Badge variant="success" className="text-[10px] px-1.5 py-0 shrink-0">
        {mobile ? `${host.packageCount} pkgs` : 'Collected'}
      </Badge>
    )
  }

  return (
    <Badge variant="default" className="text-[10px] px-1.5 py-0 shrink-0">
      {mobile ? 'No SBOM' : 'None'}
    </Badge>
  )
}

function collectButtonTitle(host: HostSbomStatusDto): string {
  if (!host.sbomScanEnabled) return 'SBOM scanning disabled for this host'
  if (host.lastCollectStatus === 'Collecting') return 'SBOM collection already in progress…'
  return 'Collect SBOM now (auto-installs syft from API if missing)'
}

function SbomToggle({ host }: { host: HostSbomStatusDto }) {
  const updateMutation = useUpdateHostSbomSettings()
  const [localEnabled, setLocalEnabled] = useState<boolean | null>(null)
  const enabled = localEnabled ?? host.sbomScanEnabled

  return (
    <button
      type="button"
      role="switch"
      aria-checked={enabled}
      aria-label={`SBOM scanning for ${host.hostname}`}
      data-testid={`sbom-toggle-${host.hostId}`}
      disabled={updateMutation.isPending}
      onClick={() => {
        const next = !enabled
        setLocalEnabled(next)
        updateMutation.mutate(
          { hostId: host.hostId, sbomScanEnabled: next },
          {
            onError: () => setLocalEnabled(null), // rollback + refetch on failure
            onSettled: () => setLocalEnabled(null),
          }
        )
      }}
      className="relative inline-flex h-6 w-11 min-w-[44px] min-h-[44px] items-center justify-center shrink-0 cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sky-500 rounded-lg"
    >
      <span
        className={`relative inline-flex h-5 w-10 items-center rounded-full transition-colors ${
          enabled ? 'bg-sky-500' : 'bg-zinc-700'
        }`}
      >
        <span
          className={`inline-block h-4 w-4 transform rounded-full bg-white transition-transform ${
            enabled ? 'translate-x-5' : 'translate-x-1'
          }`}
        />
      </span>
    </button>
  )
}

export function HostSbomStatusPanel({ onCollectDispatched }: HostSbomStatusPanelProps) {
  const sbomsQuery = useHostSboms()
  const collectMutation = useCollectHostSbom()
  const collectAllMutation = useCollectAllHostSboms()
  const cancelMutation = useCancelHostSbom()
  const cancelAllMutation = useCancelAllHostSboms()
  const isMobile = useIsMobile()
  const [collectNotice, setCollectNotice] = useState<string | null>(null)
  const noticeTimeoutRef = useRef<ReturnType<typeof setTimeout> | null>(null)

  // Clear any pending auto-dismiss timer on unmount and supersede it when a new
  // notice arrives, so stale timers can't dismiss (or resurrect) a newer notice.
  useEffect(() => () => {
    if (noticeTimeoutRef.current) clearTimeout(noticeTimeoutRef.current)
  }, [])

  const showNotice = (message: string, durationMs: number) => {
    if (noticeTimeoutRef.current) clearTimeout(noticeTimeoutRef.current)
    setCollectNotice(message)
    noticeTimeoutRef.current = setTimeout(() => setCollectNotice(null), durationMs)
  }

  const hosts = sbomsQuery.data?.hosts ?? []
  const anyCollecting = hosts.some((h) => h.lastCollectStatus === 'Collecting')

  const handleCancel = (host: HostSbomStatusDto) => {
    setCollectNotice(null)
    cancelMutation.mutate(host.hostId, {
      onSuccess: (result) => {
        showNotice(result.message || `SBOM collection cancelled for ${host.hostname}.`, 6000)
      },
      onError: (err) => {
        setCollectNotice(err instanceof Error ? err.message : 'Failed to cancel SBOM collection.')
      },
    })
  }

  const handleCancelAll = () => {
    setCollectNotice(null)
    cancelAllMutation.mutate(undefined, {
      onSuccess: (result) => {
        showNotice(
          result.message || `Cancelled ${result.cancelled} in-progress SBOM collection(s).`,
          6000
        )
      },
      onError: (err) => {
        setCollectNotice(err instanceof Error ? err.message : 'Failed to cancel SBOM collections.')
      },
    })
  }

  const handleCollect = (host: HostSbomStatusDto) => {
    setCollectNotice(null)
    collectMutation.mutate(host.hostId, {
      onSuccess: () => {
        showNotice(`SBOM collection dispatched to ${host.hostname}.`, 6000)
        onCollectDispatched?.(host.hostname)
      },
      onError: (err) => {
        setCollectNotice(err instanceof Error ? err.message : 'Failed to dispatch SBOM collection.')
      },
    })
  }

  const handleCollectAll = () => {
    setCollectNotice(null)
    collectAllMutation.mutate(undefined, {
      onSuccess: (result) => {
        // Surface the API's per-host skip reasons (offline / scanning disabled /
        // already in progress) instead of only the aggregate message.
        const skipped = result.skippedHosts ?? []
        const skipDetail = skipped.length
          ? ` Skipped: ${skipped
              .slice(0, 3)
              .map((s) => `${s.hostname} (${s.reason})`)
              .join('; ')}${skipped.length > 3 ? ` +${skipped.length - 3} more` : ''}.`
          : ''
        showNotice(
          (result.message ||
            `SBOM collection dispatched to ${result.dispatched} host(s); ${result.skipped} skipped.`) +
            skipDetail,
          8000
        )
      },
      onError: (err) => {
        setCollectNotice(err instanceof Error ? err.message : 'Failed to dispatch bulk SBOM collection.')
      },
    })
  }

  return (
    <div className="space-y-3" data-testid="host-sbom-panel">
      <div className="flex items-center justify-between gap-2">
        <h3 className="text-xs font-semibold uppercase tracking-wider text-zinc-400 flex items-center gap-1.5">
          <FileArchive className="h-3.5 w-3.5 text-sky-400" />
          Host SBOMs
          <span className="text-zinc-600 font-normal normal-case">
            (syft → central trivy sbom)
          </span>
        </h3>
        <div className="flex flex-wrap items-center justify-end gap-2">
          <RoleGate requiredRole="Operator" mode="hide">
            <Button
              variant="outline"
              size="sm"
              className="h-8 gap-1.5 min-h-[44px] md:min-h-0"
              disabled={collectAllMutation.isPending}
              onClick={handleCollectAll}
              title="Collect SBOM on all online hosts with scanning enabled (auto-installs syft from API if missing)"
              data-testid="collect-all-sbom"
            >
              <Play className="h-3.5 w-3.5" />
              {collectAllMutation.isPending ? 'Dispatching…' : 'Collect all'}
            </Button>
          </RoleGate>
          {anyCollecting && (
            <RoleGate requiredRole="Operator" mode="hide">
              <Button
                variant="outline"
                size="sm"
                className="h-8 gap-1.5 min-h-[44px] md:min-h-0 border-rose-800/60 text-rose-300 hover:bg-rose-950/40"
                disabled={cancelAllMutation.isPending}
                onClick={handleCancelAll}
                title="Cancel every in-progress/queued SBOM collection"
                data-testid="cancel-all-sbom"
              >
                <XCircle className="h-3.5 w-3.5" />
                {cancelAllMutation.isPending ? 'Cancelling…' : 'Cancel all'}
              </Button>
            </RoleGate>
          )}
          <Button
            variant="outline"
            size="sm"
            onClick={() => void sbomsQuery.refetch()}
            className="h-8"
            title="Refresh SBOM status"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${sbomsQuery.isFetching ? 'animate-spin' : ''}`} />
          </Button>
        </div>
      </div>

      {collectNotice && (
        <div className="p-3 bg-sky-950/60 border border-sky-800/80 rounded-xl text-xs text-sky-200">
          {collectNotice}
        </div>
      )}

      {sbomsQuery.isLoading ? (
        <div className="p-6 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-zinc-800 rounded-xl">
          Loading host SBOM status...
        </div>
      ) : sbomsQuery.isError ? (
        <div className="p-6 text-center text-xs text-rose-300 bg-rose-950/20 border border-rose-800/60 rounded-xl">
          Failed to load SBOM status:{' '}
          {sbomsQuery.error instanceof Error ? sbomsQuery.error.message : 'network error'}
        </div>
      ) : hosts.length === 0 ? (
        <div className="p-6 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-dashed border-zinc-800 rounded-xl">
          No agent-managed hosts found.
        </div>
      ) : isMobile ? (
        <div className="space-y-2.5 md:hidden">
          {hosts.map((host) => (
            <div
              key={host.hostId}
              className="p-3.5 rounded-xl border bg-zinc-900/60 border-zinc-800/80 space-y-2 shadow-xs"
              data-testid="sbom-host-card"
            >
              <div className="flex items-center justify-between gap-2">
                <span className="text-xs font-semibold text-zinc-100 truncate">
                  {host.friendlyName || host.hostname}
                </span>
                <SbomStatusBadge host={host} mobile />
              </div>
              {host.lastCollectStatus === 'Failed' && host.lastCollectError && (
                <p
                  className="text-[10px] text-rose-300/90 break-words"
                  data-testid={`sbom-error-${host.hostId}`}
                >
                  {host.lastCollectError}
                </p>
              )}
              <div className="grid grid-cols-2 gap-1 text-[10px] text-zinc-500">
                <span>syft: {host.syftVersion || '—'}</span>
                <span>uploaded: {formatRelativeTime(host.uploadedAt)}</span>
                <span>size: {formatBytes(host.compressedBytes)}</span>
                <span>scanned: {formatRelativeTime(host.lastScannedAt)}</span>
              </div>
              <div className="flex items-center justify-between pt-1">
                <RoleGate requiredRole="Admin" mode="hide">
                  <SbomToggle host={host} />
                </RoleGate>
                <RoleGate requiredRole="Operator" mode="hide">
                  {host.lastCollectStatus === 'Collecting' ? (
                    <Button
                      variant="outline"
                      size="sm"
                      className="min-h-[44px] gap-1.5 border-rose-800/60 text-rose-300 hover:bg-rose-950/40"
                      disabled={cancelMutation.isPending}
                      onClick={() => handleCancel(host)}
                      title={`Cancel the SBOM collection running on ${host.hostname}`}
                      data-testid={`cancel-sbom-${host.hostId}`}
                    >
                      <Square className="h-3 w-3" />
                      Cancel
                    </Button>
                  ) : (
                    <Button
                      variant="outline"
                      size="sm"
                      className="min-h-[44px] gap-1.5"
                      disabled={!host.sbomScanEnabled || collectMutation.isPending}
                      onClick={() => handleCollect(host)}
                      title={collectButtonTitle(host)}
                      data-testid={`collect-sbom-${host.hostId}`}
                    >
                      <Radar className="h-3 w-3" />
                      Collect SBOM
                    </Button>
                  )}
                </RoleGate>
              </div>
            </div>
          ))}
        </div>
      ) : (
        <div className="hidden md:block rounded-xl border border-zinc-800 bg-zinc-900/40 overflow-x-auto">
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>Host</TableHead>
                <TableHead className="w-28">SBOM</TableHead>
                <TableHead className="w-24">Packages</TableHead>
                <TableHead className="w-28">syft</TableHead>
                <TableHead className="w-24">Size</TableHead>
                <TableHead className="w-28">Uploaded</TableHead>
                <TableHead className="w-28">Scanned</TableHead>
                <TableHead className="w-20 text-center" title="Per-host SBOM scanning toggle (Admin)">
                  Enabled
                </TableHead>
                <TableHead className="w-36 text-right">Actions</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {hosts.map((host) => (
                <TableRow key={host.hostId} data-testid="sbom-host-row">
                  <TableCell>
                    <div className="text-xs text-zinc-100 font-medium truncate max-w-[180px]" title={host.hostname}>
                      {host.friendlyName || host.hostname}
                    </div>
                    <div className="text-[10px] text-zinc-500 font-mono truncate max-w-[180px]">{host.hostname}</div>
                    {host.lastCollectStatus === 'Failed' && host.lastCollectError && (
                      <div
                        className="text-[10px] text-rose-300/90 truncate max-w-[180px]"
                        title={host.lastCollectError}
                        data-testid={`sbom-error-${host.hostId}`}
                      >
                        {host.lastCollectError}
                      </div>
                    )}
                    {host.lastCollectStatus === 'Collecting' && (
                      <div className="text-[10px] text-sky-300/80">
                        dispatched {formatRelativeTime(host.lastCollectAttemptAt)}
                      </div>
                    )}
                  </TableCell>
                  <TableCell>
                    <SbomStatusBadge host={host} />
                  </TableCell>
                  <TableCell className="text-xs font-mono text-zinc-300">
                    {host.hasSbom ? host.packageCount : '—'}
                  </TableCell>
                  <TableCell className="text-xs font-mono text-zinc-400">{host.syftVersion || '—'}</TableCell>
                  <TableCell className="text-xs text-zinc-400">{formatBytes(host.compressedBytes)}</TableCell>
                  <TableCell className="text-xs text-zinc-400 whitespace-nowrap">
                    {formatRelativeTime(host.uploadedAt)}
                  </TableCell>
                  <TableCell className="text-xs text-zinc-400 whitespace-nowrap">
                    {formatRelativeTime(host.lastScannedAt)}
                  </TableCell>
                  <TableCell className="text-center">
                    <RoleGate requiredRole="Admin" mode="hide">
                      <div className="flex justify-center">
                        <SbomToggle host={host} />
                      </div>
                    </RoleGate>
                  </TableCell>
                  <TableCell className="text-right">
                    <RoleGate requiredRole="Operator" mode="hide">
                      {host.lastCollectStatus === 'Collecting' ? (
                        <Button
                          variant="outline"
                          size="sm"
                          className="h-8 gap-1.5 border-rose-800/60 text-rose-300 hover:bg-rose-950/40"
                          disabled={cancelMutation.isPending}
                          onClick={() => handleCancel(host)}
                          title={`Cancel the SBOM collection running on ${host.hostname}`}
                          data-testid={`cancel-sbom-${host.hostId}`}
                        >
                          <Square className="h-3 w-3" />
                          Cancel
                        </Button>
                      ) : (
                        <Button
                          variant="outline"
                          size="sm"
                          className="h-8 gap-1.5"
                          disabled={!host.sbomScanEnabled || collectMutation.isPending}
                          onClick={() => handleCollect(host)}
                          title={collectButtonTitle(host)}
                          data-testid={`collect-sbom-${host.hostId}`}
                        >
                          <Radar className="h-3 w-3" />
                          Collect
                        </Button>
                      )}
                    </RoleGate>
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </div>
      )}

      <p className="text-[10px] text-zinc-600">
        SBOM collection runs the scoped <span className="font-mono">syft</span> collector on each host
        (excludes container storage, caches, and virtual filesystems) and uploads a gzipped CycloneDX
        document; the pinned <span className="font-mono">trivy v0.77.0</span> scanner in the API then
        evaluates it centrally — hosts never store a vulnerability database. The pinned{' '}
        <span className="font-mono">syft</span> binary is provisioned automatically: the agent fetches
        the SHA-256-verified companion from the ControlPlane API when missing, and the API caches it
        centrally (no per-host internet egress required).
      </p>
    </div>
  )
}