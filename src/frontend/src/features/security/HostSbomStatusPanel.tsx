import { useEffect, useRef, useState } from 'react'
import { Badge } from '../../components/ui/badge'
import { Button } from '../../components/ui/button'
import {
  Dialog,
  DialogBody,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '../../components/ui/dialog'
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
  useCollectHostOsInventory,
  useCollectHostSbom,
  useHostSboms,
  useSbomDefaultExcludes,
  useSecurityAuditSettings,
  useUpdateHostSbomSettings,
} from './useSecurityAudit'
import { parseExcludeLines, validateExcludePatternsClient } from '../../api/security'
import type { HostSbomStatusDto } from '../../api/security'
import { formatBytes, formatRelativeTime } from './sbomFormat'
import { HostSbomChunksSheet } from './HostSbomChunksSheet'
import { HostOsInventoryDrawer } from './HostOsInventoryDrawer'
import { HostAuthRotationDialog } from './HostAuthRotationDialog'
import {
  Boxes,
  ChevronDown,
  ChevronRight,
  Database,
  FileArchive,
  KeyRound,
  ListFilter,
  Play,
  RefreshCw,
  Radar,
  Square,
  XCircle,
} from 'lucide-react'

export interface HostSbomStatusPanelProps {
  /** Called after a successful collect dispatch so the parent can surface a toast. */
  onCollectDispatched?: (hostname: string) => void
}

/**
 * Tier 1 inventory is considered stale when no upload has been received in
 * the last 7 days (the API's /inventory endpoint computes the authoritative
 * isStale; this client-side proxy keeps the panel summary consistent without
 * an extra per-host request).
 */
const TIER1_STALE_MS = 7 * 24 * 60 * 60 * 1000

function isTier1Stale(host: HostSbomStatusDto): boolean {
  if (!host.lastOsInventoryAt) return true
  const age = Date.now() - new Date(host.lastOsInventoryAt).getTime()
  return !Number.isFinite(age) || age > TIER1_STALE_MS
}

/**
 * Collection status badge: surfaces the in-flight 'Collecting' state and
 * persistent 'Failed' diagnostics (with the truncated API error as tooltip)
 * instead of the previous binary None/Collected pill.
 */
function SbomStatusBadge({ host, mobile = false }: { host: HostSbomStatusDto; mobile?: boolean }) {
  if (host.lastCollectStatus === 'Collecting' || host.overallStatus === 'Collecting') {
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

/**
 * Amber 'Partial' badge for chunked collections where some chunks completed
 * and others failed/timed out (overallStatus === 'Partial'). Rendered NEXT TO
 * the primary collection-status badge, with the chunk rollup as tooltip.
 */
function SbomPartialBadge({ host }: { host: HostSbomStatusDto }) {
  if (host.overallStatus !== 'Partial') return null

  const rollup =
    host.chunksTotal !== undefined && host.chunksTotal > 0
      ? `${host.chunksCompleted ?? 0}/${host.chunksTotal} chunks completed` +
        (host.chunksFailed ? `, ${host.chunksFailed} failed` : '')
      : 'Some chunks completed, others did not'

  return (
    <Badge
      variant="warning"
      className="text-[10px] px-1.5 py-0 shrink-0"
      title={`Partial SBOM collection: ${rollup}`}
      data-testid={`sbom-status-partial-${host.hostId}`}
    >
      Partial
    </Badge>
  )
}

/**
 * Amber 'Auth Mismatch (401)' badge shown when the agent's WebSocket and HTTP
 * channels disagree on identity (uploads rejected with 401). Paired with an
 * Admin-only "Rotate Token" action in the row/card actions.
 */
function AuthMismatchBadge({ host }: { host: HostSbomStatusDto }) {
  if (!host.authMismatchDetected) return null

  return (
    <Badge
      variant="warning"
      className="text-[10px] px-1.5 py-0 shrink-0"
      title={
        `Auth mismatch: WS=${host.wsAuthMode ?? 'unknown'} vs HTTP=${host.httpAuthMode ?? 'unknown'}` +
        (host.lastHttpUploadStatus !== null && host.lastHttpUploadStatus !== undefined
          ? ` (last upload HTTP ${host.lastHttpUploadStatus})`
          : '') +
        ' — rotate the agent token or re-adopt the host.'
      }
      data-testid={`sbom-auth-mismatch-${host.hostId}`}
    >
      Auth Mismatch (401)
    </Badge>
  )
}

/**
 * Tier 1 OS inventory summary rendered SEPARATELY from the Tier 2 SBOM
 * status: last inventory upload time, package count, and a stale indicator
 * (no upload in 7+ days). Actions (View Inventory / Refresh Inventory) live
 * in the row/card action clusters.
 */
function Tier1InventorySummary({ host }: { host: HostSbomStatusDto }) {
  const stale = isTier1Stale(host)
  const packageCount = host.osInventoryPackageCount ?? 0

  return (
    <div className="flex flex-col items-start gap-1" data-testid={`tier1-inventory-${host.hostId}`}>
      <span className="text-xs font-mono text-zinc-300" title={`${packageCount} packages from the last Tier 1 OS inventory`}>
        {packageCount} pkgs
      </span>
      <span
        className={`text-[10px] whitespace-nowrap ${stale ? 'text-amber-300/90' : 'text-zinc-500'}`}
        title={
          stale
            ? 'Stale: no OS inventory upload received in the last 7 days — refresh the inventory.'
            : 'Last Tier 1 OS inventory upload'
        }
      >
        {stale ? 'Stale · ' : ''}
        {formatRelativeTime(host.lastOsInventoryAt)}
      </span>
    </div>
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

/**
 * Subtle pill badge shown when a host has custom per-host SBOM exclude
 * patterns configured (desktop rows + mobile cards).
 */
function SbomExcludesBadge({ host }: { host: HostSbomStatusDto }) {
  const count = host.sbomExcludePatterns?.length ?? 0
  if (count === 0) return null

  return (
    <Badge
      variant="default"
      className="text-[10px] px-1.5 py-0 shrink-0"
      title="Custom per-host SBOM exclude patterns configured (merged with the built-in and global excludes at collection time)"
      data-testid={`sbom-excludes-badge-${host.hostId}`}
    >
      {count} exclude{count === 1 ? '' : 's'}
    </Badge>
  )
}

const STALE_TOKEN_HINT =
  'Stale node token (HTTP 401) — re-adopt this host or re-run the agent installer with the current API key.'

function hasHostAuthError(host: HostSbomStatusDto): boolean {
  return (
    host.hasAuthError === true ||
    (host.lastCollectStatus === 'Failed' &&
      (host.lastCollectError?.includes('HTTP 401') ?? false))
  )
}

/**
 * Admin-only per-host SBOM exclude editor: one glob per line, validated
 * client-side (the API re-validates and returns 400 with the offending list).
 * Saving sends ONLY sbomExcludePatterns, so the scan toggle is never touched.
 * Includes a read-only collapsible preview of built-in OS defaults, dynamic
 * /proc/mounts excludes from the last upload, and global extra excludes.
 */
function HostSbomExcludesDialog({
  host,
  onClose,
  onNotice,
}: {
  host: HostSbomStatusDto
  onClose: () => void
  onNotice: (message: string) => void
}) {
  const updateMutation = useUpdateHostSbomSettings()
  const { data: defaultExcludes } = useSbomDefaultExcludes()
  const { data: auditSettings } = useSecurityAuditSettings()
  const [text, setText] = useState(() => (host.sbomExcludePatterns ?? []).join('\n'))
  const [error, setError] = useState<string | null>(null)
  const [showInherited, setShowInherited] = useState(false)

  const isWindows = host.osFamily?.toLowerCase().includes('windows') ?? false
  const osDefaults =
    host.defaultExcludePatterns ??
    (isWindows ? defaultExcludes?.windows : defaultExcludes?.linux) ??
    []
  const dynamicExcludes = host.dynamicExcludePatterns ?? []
  const globalExcludes = auditSettings?.sbomExtraExcludes ?? []

  const handleSave = () => {
    const patterns = parseExcludeLines(text)
    const invalid = validateExcludePatternsClient(patterns)
    if (invalid.length > 0) {
      // Stay open with an inline error: the persisted patterns are untouched.
      setError(
        `Invalid exclude pattern(s): ${invalid.join(', ')}. ` +
          "Patterns must start with './', '*/', or '**/' (forward slashes; no drive letters)."
      )
      return
    }

    setError(null)
    updateMutation.mutate(
      { hostId: host.hostId, sbomExcludePatterns: patterns },
      {
        onSuccess: () => {
          onNotice(
            patterns.length > 0
              ? `Saved ${patterns.length} custom exclude pattern(s) for ${host.hostname}.`
              : `Cleared custom SBOM exclude patterns for ${host.hostname}.`
          )
          onClose()
        },
        onError: (err) => {
          // API 400s (server-side validation) surface verbatim; dialog stays open.
          setError(err instanceof Error ? err.message : 'Failed to save SBOM exclude patterns.')
        },
      }
    )
  }

  return (
    <Dialog open onClose={onClose} maxWidth="lg">
      <DialogHeader onClose={onClose}>
        <div>
          <DialogTitle>SBOM Exclude Patterns</DialogTitle>
          <DialogDescription>
            Custom syft excludes for {host.friendlyName || host.hostname} — one glob per line. They
            merge with the built-in OS/mount excludes and the global extra excludes from Security
            Audit settings.
          </DialogDescription>
        </div>
      </DialogHeader>
      <DialogBody className="space-y-3">
        {error && (
          <div
            className="p-3 bg-rose-950/40 border border-rose-800/60 rounded-lg text-xs text-rose-300"
            data-testid="host-sbom-excludes-error"
          >
            {error}
          </div>
        )}
        <textarea
          value={text}
          onChange={(e) => setText(e.target.value)}
          rows={8}
          spellCheck={false}
          placeholder={'./data/custom/**\n**/sessions/**'}
          className="w-full min-h-[160px] rounded-lg bg-zinc-950/80 border border-zinc-800 px-3 py-2 font-mono text-xs text-zinc-100 placeholder:text-zinc-600 focus:outline-none focus:ring-1 focus:ring-sky-500 resize-y"
          aria-label={`SBOM exclude patterns for ${host.hostname}`}
          data-testid="host-sbom-excludes-textarea"
        />
        <p className="text-[11px] text-zinc-500">
          Root-relative syft globs using forward slashes (must start with ./, *&#47;, or
          **&#47;). Clear all lines and save to remove the custom excludes.
        </p>

        <div className="pt-1 border-t border-zinc-800/80">
          <button
            type="button"
            onClick={() => setShowInherited((prev) => !prev)}
            aria-expanded={showInherited}
            data-testid="toggle-host-inherited-excludes"
            className="flex items-center gap-1.5 text-xs font-medium text-sky-400 hover:text-sky-300 min-h-[44px] sm:min-h-[32px] cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sky-500 rounded-md"
          >
            {showInherited ? (
              <ChevronDown className="h-3.5 w-3.5" />
            ) : (
              <ChevronRight className="h-3.5 w-3.5" />
            )}
            Effective defaults &amp; inherited excludes
          </button>
          {showInherited && (
            <div
              className="mt-2 p-3 rounded-lg bg-zinc-950/70 border border-zinc-800 space-y-3"
              data-testid="host-inherited-excludes-panel"
            >
              <div className="space-y-1">
                <div className="flex items-center gap-2">
                  <span className="text-[11px] font-semibold text-zinc-200">
                    Built-in OS defaults ({isWindows ? 'Windows' : 'Linux'})
                  </span>
                  <Badge variant="default" className="text-[10px] px-1.5 py-0">
                    {osDefaults.length}
                  </Badge>
                </div>
                {osDefaults.length > 0 ? (
                  <pre className="max-h-32 overflow-y-auto rounded bg-zinc-900/80 border border-zinc-800/80 p-2 font-mono text-[11px] text-zinc-300 whitespace-pre-wrap break-all">
                    {osDefaults.join('\n')}
                  </pre>
                ) : (
                  <p className="text-[11px] text-zinc-500">Loading built-in defaults…</p>
                )}
              </div>

              <div className="space-y-1">
                <div className="flex items-center gap-2">
                  <span className="text-[11px] font-semibold text-zinc-200">
                    Dynamic mount excludes (last run)
                  </span>
                  <Badge variant="default" className="text-[10px] px-1.5 py-0">
                    {dynamicExcludes.length}
                  </Badge>
                </div>
                {dynamicExcludes.length > 0 ? (
                  <pre className="max-h-28 overflow-y-auto rounded bg-zinc-900/80 border border-zinc-800/80 p-2 font-mono text-[11px] text-zinc-300 whitespace-pre-wrap break-all">
                    {dynamicExcludes.join('\n')}
                  </pre>
                ) : (
                  <p className="text-[11px] text-zinc-500">
                    {isWindows
                      ? 'Not applicable on Windows.'
                      : 'None reported yet (populated on the next successful SBOM upload).'}
                  </p>
                )}
              </div>

              <div className="space-y-1">
                <div className="flex items-center gap-2">
                  <span className="text-[11px] font-semibold text-zinc-200">
                    Global extra excludes
                  </span>
                  <Badge variant="default" className="text-[10px] px-1.5 py-0">
                    {globalExcludes.length}
                  </Badge>
                </div>
                {globalExcludes.length > 0 ? (
                  <pre className="max-h-24 overflow-y-auto rounded bg-zinc-900/80 border border-zinc-800/80 p-2 font-mono text-[11px] text-zinc-300 whitespace-pre-wrap break-all">
                    {globalExcludes.join('\n')}
                  </pre>
                ) : (
                  <p className="text-[11px] text-zinc-500">None configured in Settings.</p>
                )}
              </div>
            </div>
          )}
        </div>
      </DialogBody>
      <DialogFooter>
        <Button
          variant="outline"
          size="sm"
          onClick={onClose}
          className="min-h-[44px] sm:min-h-0"
          data-testid="cancel-host-sbom-excludes"
        >
          Cancel
        </Button>
        <Button
          variant="primary"
          size="sm"
          onClick={handleSave}
          isLoading={updateMutation.isPending}
          className="min-h-[44px] sm:min-h-0"
          data-testid="save-host-sbom-excludes"
        >
          Save Excludes
        </Button>
      </DialogFooter>
    </Dialog>
  )
}

export function HostSbomStatusPanel({ onCollectDispatched }: HostSbomStatusPanelProps) {
  const sbomsQuery = useHostSboms()
  const collectMutation = useCollectHostSbom()
  const collectAllMutation = useCollectAllHostSboms()
  const cancelMutation = useCancelHostSbom()
  const cancelAllMutation = useCancelAllHostSboms()
  const refreshInventoryMutation = useCollectHostOsInventory()
  const isMobile = useIsMobile()
  const [collectNotice, setCollectNotice] = useState<string | null>(null)
  const noticeTimeoutRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  // Host whose per-host SBOM exclude editor dialog is open (Admin only).
  const [excludeDialogHost, setExcludeDialogHost] = useState<HostSbomStatusDto | null>(null)
  // Hosts whose chunk sheet / inventory drawer / auth rotation dialog is open.
  const [chunksHost, setChunksHost] = useState<HostSbomStatusDto | null>(null)
  const [inventoryHost, setInventoryHost] = useState<HostSbomStatusDto | null>(null)
  const [authDialogHost, setAuthDialogHost] = useState<HostSbomStatusDto | null>(null)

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

  const handleRefreshInventory = (host: HostSbomStatusDto) => {
    setCollectNotice(null)
    refreshInventoryMutation.mutate(host.hostId, {
      onSuccess: (result) => {
        showNotice(
          result.message || `OS inventory refresh dispatched to ${host.hostname}.`,
          6000
        )
      },
      onError: (err) => {
        setCollectNotice(
          err instanceof Error ? err.message : 'Failed to dispatch OS inventory refresh.'
        )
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
                <div className="flex items-center gap-1.5 shrink-0 flex-wrap justify-end">
                  <SbomExcludesBadge host={host} />
                  <SbomStatusBadge host={host} mobile />
                  <SbomPartialBadge host={host} />
                  <AuthMismatchBadge host={host} />
                </div>
              </div>
              {host.lastCollectStatus === 'Failed' && host.lastCollectError && (
                <p
                  className="text-[10px] text-rose-300/90 break-words"
                  data-testid={`sbom-error-${host.hostId}`}
                >
                  {host.lastCollectError}
                </p>
              )}
              {hasHostAuthError(host) && (
                <p
                  className="text-[10px] text-amber-300 break-words"
                  data-testid={`sbom-auth-hint-${host.hostId}`}
                >
                  {STALE_TOKEN_HINT}
                </p>
              )}
              <div className="grid grid-cols-2 gap-1 text-[10px] text-zinc-500">
                <span>syft: {host.syftVersion || '—'}</span>
                <span>uploaded: {formatRelativeTime(host.uploadedAt)}</span>
                <span>size: {formatBytes(host.compressedBytes)}</span>
                <span>scanned: {formatRelativeTime(host.lastScannedAt)}</span>
              </div>
              {/* Tier 1 OS inventory summary (separate from Tier 2 SBOM status) */}
              <div className="flex items-center justify-between gap-2 p-2 rounded-lg bg-zinc-950/50 border border-zinc-800/60">
                <Tier1InventorySummary host={host} />
                <div className="flex items-center gap-2 shrink-0">
                  <Button
                    variant="outline"
                    size="sm"
                    className="min-h-[44px] gap-1.5"
                    onClick={() => setInventoryHost(host)}
                    title={`View Tier 1 OS inventory for ${host.hostname}`}
                    data-testid={`view-inventory-${host.hostId}`}
                  >
                    <Database className="h-3 w-3" />
                    Inventory
                  </Button>
                  <RoleGate requiredRole="Operator" mode="hide">
                    <Button
                      variant="outline"
                      size="sm"
                      className="min-h-[44px] gap-1.5"
                      disabled={refreshInventoryMutation.isPending}
                      onClick={() => handleRefreshInventory(host)}
                      title={`Dispatch a Tier 1 OS inventory collection on ${host.hostname}`}
                      data-testid={`refresh-inventory-${host.hostId}`}
                    >
                      <RefreshCw
                        className={`h-3 w-3 ${refreshInventoryMutation.isPending ? 'animate-spin' : ''}`}
                      />
                      Refresh
                    </Button>
                  </RoleGate>
                </div>
              </div>
              <div className="flex flex-wrap items-center justify-end gap-2 pt-1">
                <RoleGate requiredRole="Admin" mode="hide">
                  <div className="flex items-center gap-2">
                    <SbomToggle host={host} />
                    <Button
                      variant="outline"
                      size="sm"
                      className="min-h-[44px] gap-1.5"
                      onClick={() => setExcludeDialogHost(host)}
                      title={`Edit custom SBOM exclude patterns for ${host.hostname}`}
                      data-testid={`edit-sbom-excludes-${host.hostId}`}
                    >
                      <ListFilter className="h-3 w-3" />
                      Excludes
                    </Button>
                  </div>
                </RoleGate>
                {/* Admin-only auth/token action: ALWAYS reachable (proactive
                    rotate/revoke/re-adopt), not gated behind an existing auth
                    mismatch. Amber styling + title only when a mismatch IS
                    detected (review fix: healthy hosts were unreachable). */}
                <RoleGate requiredRole="Admin" mode="hide">
                  <Button
                    variant="outline"
                    size="sm"
                    className={`min-h-[44px] gap-1.5 ${host.authMismatchDetected ? 'border-amber-700/60 text-amber-300 hover:bg-amber-950/40' : ''}`}
                    onClick={() => setAuthDialogHost(host)}
                    title={host.authMismatchDetected
                      ? `Rotate the agent token for ${host.hostname} (auth mismatch detected)`
                      : `Manage the agent auth token for ${host.hostname} (rotate, revoke, or re-adopt)`}
                    data-testid={`rotate-token-${host.hostId}`}
                  >
                    <KeyRound className="h-3 w-3" />
                    {host.authMismatchDetected ? 'Rotate Token' : 'Auth'}
                  </Button>
                </RoleGate>
                <Button
                  variant="outline"
                  size="sm"
                  className="min-h-[44px] gap-1.5"
                  onClick={() => setChunksHost(host)}
                  title={`View SBOM collection chunks for ${host.hostname}`}
                  data-testid={`sbom-chunks-${host.hostId}`}
                >
                  <Boxes className="h-3 w-3" />
                  Chunks
                </Button>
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
                <TableHead className="w-32" title="Tier 1 OS package inventory (last upload, count, staleness)">
                  Inventory
                </TableHead>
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
                    {hasHostAuthError(host) && (
                      <div
                        className="text-[10px] text-amber-300 max-w-[220px]"
                        title={STALE_TOKEN_HINT}
                        data-testid={`sbom-auth-hint-${host.hostId}`}
                      >
                        {STALE_TOKEN_HINT}
                      </div>
                    )}
                    {host.lastCollectStatus === 'Collecting' && (
                      <div className="text-[10px] text-sky-300/80">
                        dispatched {formatRelativeTime(host.lastCollectAttemptAt)}
                      </div>
                    )}
                  </TableCell>
                  <TableCell>
                    <div className="flex flex-col items-start gap-1">
                      <SbomStatusBadge host={host} />
                      <SbomPartialBadge host={host} />
                      <AuthMismatchBadge host={host} />
                      <SbomExcludesBadge host={host} />
                    </div>
                  </TableCell>
                  <TableCell>
                    <Tier1InventorySummary host={host} />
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
                    <div className="flex items-center justify-end gap-2">
                      <Button
                        variant="outline"
                        size="icon"
                        className="h-8 w-8"
                        onClick={() => setChunksHost(host)}
                        title={`View SBOM collection chunks for ${host.hostname}`}
                        aria-label={`View SBOM collection chunks for ${host.hostname}`}
                        data-testid={`sbom-chunks-${host.hostId}`}
                      >
                        <Boxes className="h-3.5 w-3.5" />
                      </Button>
                      <RoleGate requiredRole="Operator" mode="hide">
                        <Button
                          variant="outline"
                          size="icon"
                          className="h-8 w-8"
                          disabled={refreshInventoryMutation.isPending}
                          onClick={() => handleRefreshInventory(host)}
                          title={`Dispatch a Tier 1 OS inventory collection on ${host.hostname}`}
                          aria-label={`Refresh OS inventory for ${host.hostname}`}
                          data-testid={`refresh-inventory-${host.hostId}`}
                        >
                          <RefreshCw
                            className={`h-3.5 w-3.5 ${refreshInventoryMutation.isPending ? 'animate-spin' : ''}`}
                          />
                        </Button>
                      </RoleGate>
                      <Button
                        variant="outline"
                        size="icon"
                        className="h-8 w-8"
                        onClick={() => setInventoryHost(host)}
                        title={`View Tier 1 OS inventory for ${host.hostname}`}
                        aria-label={`View Tier 1 OS inventory for ${host.hostname}`}
                        data-testid={`view-inventory-${host.hostId}`}
                      >
                        <Database className="h-3.5 w-3.5" />
                      </Button>
                      {/* Admin-only auth/token action: ALWAYS reachable
                          (proactive rotate/revoke/re-adopt), not gated behind
                          an existing auth mismatch (review fix). */}
                      <RoleGate requiredRole="Admin" mode="hide">
                        <Button
                          variant="outline"
                          size="icon"
                          className={`h-8 w-8 ${host.authMismatchDetected ? 'border-amber-700/60 text-amber-300 hover:bg-amber-950/40' : ''}`}
                          onClick={() => setAuthDialogHost(host)}
                          title={host.authMismatchDetected
                            ? `Rotate the agent token for ${host.hostname} (auth mismatch detected)`
                            : `Manage the agent auth token for ${host.hostname} (rotate, revoke, or re-adopt)`}
                          aria-label={host.authMismatchDetected
                            ? `Rotate agent token for ${host.hostname} (auth mismatch)`
                            : `Manage agent auth token for ${host.hostname}`}
                          data-testid={`rotate-token-${host.hostId}`}
                        >
                          <KeyRound className="h-3.5 w-3.5" />
                        </Button>
                      </RoleGate>
                      <RoleGate requiredRole="Admin" mode="hide">
                        <Button
                          variant="outline"
                          size="sm"
                          className="h-8 gap-1.5"
                          onClick={() => setExcludeDialogHost(host)}
                          title={`Edit custom SBOM exclude patterns for ${host.hostname}`}
                          data-testid={`edit-sbom-excludes-${host.hostId}`}
                        >
                          <ListFilter className="h-3 w-3" />
                          Excludes
                        </Button>
                      </RoleGate>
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
                    </div>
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

      {excludeDialogHost && (
        <HostSbomExcludesDialog
          host={excludeDialogHost}
          onClose={() => setExcludeDialogHost(null)}
          onNotice={(message) => showNotice(message, 6000)}
        />
      )}

      {chunksHost && (
        <HostSbomChunksSheet host={chunksHost} onClose={() => setChunksHost(null)} />
      )}

      {inventoryHost && (
        <HostOsInventoryDrawer host={inventoryHost} onClose={() => setInventoryHost(null)} />
      )}

      {authDialogHost && (
        <HostAuthRotationDialog host={authDialogHost} onClose={() => setAuthDialogHost(null)} />
      )}
    </div>
  )
}