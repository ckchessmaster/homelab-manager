import { useState } from 'react'
import {
  Sheet,
  SheetHeader,
  SheetTitle,
  SheetDescription,
  SheetBody,
  SheetFooter,
} from '../../components/ui/sheet'
import { Badge } from '../../components/ui/badge'
import { Button } from '../../components/ui/button'
import { RoleGate } from '../auth/RoleGate'
import { useIsMobile } from '../../hooks/useMediaQuery'
import { useCollectHostSbomChunk, useHostSbomChunks } from './useSecurityAudit'
import { formatBytes, formatDuration, formatRelativeTime } from './sbomFormat'
import type {
  DefenderTempExclusionStatus,
  HostSbomChunkDto,
  HostSbomStatusDto,
  SbomChunkStatus,
} from '../../api/security'
import { ChevronDown, ChevronRight, Boxes, RefreshCw, RotateCcw, X } from 'lucide-react'

export interface HostSbomChunksSheetProps {
  host: HostSbomStatusDto
  onClose: () => void
}

const CHUNK_STATUS_VARIANT: Record<
  SbomChunkStatus,
  'default' | 'success' | 'warning' | 'destructive' | 'info'
> = {
  Pending: 'default',
  Running: 'info',
  Completed: 'success',
  Partial: 'warning',
  TimedOut: 'warning',
  Failed: 'destructive',
  Skipped: 'default',
}

const DEFENDER_BADGE: Record<
  DefenderTempExclusionStatus,
  { label: string; variant: 'success' | 'warning' | 'default'; title: string }
> = {
  Present: {
    label: 'Defender exclusion present',
    variant: 'success',
    title: 'The syft temp directory exclusion is present in Windows Defender.',
  },
  Absent: {
    label: 'Defender exclusion absent',
    variant: 'warning',
    title:
      'The syft temp directory is NOT excluded in Windows Defender — scans of the temp dir may be slowed or blocked.',
  },
  Unknown: {
    label: 'Defender exclusion unknown',
    variant: 'default',
    title: 'Defender exclusion state could not be determined on the last run.',
  },
  NotApplicable: {
    label: 'Defender N/A (non-Windows)',
    variant: 'default',
    title: 'Windows Defender temporary-directory exclusions only apply to Windows hosts.',
  },
}

function ChunkStatusBadge({ chunk }: { chunk: HostSbomChunkDto }) {
  const running = chunk.status === 'Running'
  return (
    <Badge
      variant={CHUNK_STATUS_VARIANT[chunk.status]}
      dot={running}
      pulse={running}
      className="text-[10px] px-1.5 py-0 shrink-0"
      title={chunk.errorSummary ?? undefined}
      data-testid={`sbom-chunk-status-${chunk.chunkId}`}
    >
      {chunk.status}
    </Badge>
  )
}

/** Expandable warnings + error summary shared by the desktop rows and mobile cards. */
function ChunkWarnings({
  chunk,
  expanded,
  onToggle,
}: {
  chunk: HostSbomChunkDto
  expanded: boolean
  onToggle: () => void
}) {
  if (chunk.warningCount === 0 && !chunk.errorSummary) {
    return <span className="text-xs text-zinc-600">—</span>
  }

  return (
    <div className="space-y-1">
      <button
        type="button"
        onClick={onToggle}
        aria-expanded={expanded}
        data-testid={`sbom-chunk-warnings-toggle-${chunk.chunkId}`}
        className="inline-flex items-center gap-1 text-[11px] font-medium text-amber-300 hover:text-amber-200 min-h-[32px] cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sky-500 rounded-md"
      >
        {expanded ? <ChevronDown className="h-3 w-3" /> : <ChevronRight className="h-3 w-3" />}
        {chunk.warningCount} warning{chunk.warningCount === 1 ? '' : 's'}
      </button>
      {expanded && (
        <div
          className="p-2 rounded-lg bg-zinc-950/70 border border-zinc-800 space-y-1.5"
          data-testid={`sbom-chunk-warnings-${chunk.chunkId}`}
        >
          {/* sampleWarnings is NULL when the chunk has no warnings — guard every access. */}
          {(chunk.sampleWarnings ?? []).map((warning, index) => (
            <p
              key={`${chunk.chunkId}-warning-${index}`}
              className="text-[11px] text-amber-200/90 font-mono break-words"
            >
              {warning}
            </p>
          ))}
          {(chunk.sampleWarnings ?? []).length === 0 && !chunk.errorSummary && (
            <p className="text-[11px] text-zinc-500" data-testid={`sbom-chunk-no-warnings-${chunk.chunkId}`}>
              No warnings recorded.
            </p>
          )}
          {chunk.errorSummary && (
            <p
              className="text-[11px] text-rose-300 break-words"
              data-testid={`sbom-chunk-error-${chunk.chunkId}`}
            >
              {chunk.errorSummary}
            </p>
          )}
        </div>
      )}
    </div>
  )
}

function ChunkStats({ chunk }: { chunk: HostSbomChunkDto }) {
  return (
    <div className="grid grid-cols-2 gap-x-3 gap-y-0.5 text-[11px] text-zinc-400">
      <span title="Wall-clock duration of this chunk">
        duration: {formatDuration(chunk.durationMs)}
      </span>
      <span title="Gzipped CycloneDX upload size">compressed: {formatBytes(chunk.compressedBytes)}</span>
      <span title="Discovered components/packages">components: {chunk.componentCount}</span>
      <span title="Scan roots skipped (permission/empty)">skipped: {chunk.skippedPathsCount}</span>
      <span className="col-span-2 text-zinc-500 truncate" title={chunk.syftVersion ?? undefined}>
        syft: {chunk.syftVersion || '—'} · started {formatRelativeTime(chunk.startedAt)}
      </span>
    </div>
  )
}

function ChunkRetryButton({
  host,
  chunk,
  onNotice,
}: {
  host: HostSbomStatusDto
  chunk: HostSbomChunkDto
  onNotice: (message: string, isError?: boolean) => void
}) {
  const retryMutation = useCollectHostSbomChunk()

  const handleRetry = () => {
    retryMutation.mutate(
      { hostId: host.hostId, chunkId: chunk.chunkId, rootPath: chunk.rootPath },
      {
        onSuccess: (result) => {
          onNotice(
            result.message ||
              `Chunk retry dispatched for ${chunk.chunkId} (${chunk.rootPath}).`
          )
        },
        onError: (err) => {
          onNotice(
            err instanceof Error ? err.message : 'Failed to dispatch chunk retry.',
            true
          )
        },
      }
    )
  }

  return (
    <RoleGate requiredRole="Operator" mode="hide">
      <Button
        variant="outline"
        size="sm"
        className="h-8 min-h-[44px] md:min-h-0 gap-1.5"
        disabled={chunk.status === 'Running' || retryMutation.isPending}
        onClick={handleRetry}
        title={`Retry chunk ${chunk.chunkId} (root ${chunk.rootPath})`}
        data-testid={`retry-chunk-${chunk.chunkId}`}
      >
        <RotateCcw className="h-3 w-3" />
        Retry
      </Button>
    </RoleGate>
  )
}

/**
 * Right-hand inspector sheet showing the chunk-level rollup and per-chunk
 * detail for one host's most recent SBOM collection run (GET
 * /api/v1/security/sboms/{hostId}/chunks). Dense table on >=768px, compact
 * touch-friendly cards below; each chunk exposes expandable sample warnings +
 * error summary and an Operator-gated per-chunk retry (POST collect with
 * `{ chunkIds, roots }`).
 */
export function HostSbomChunksSheet({ host, onClose }: HostSbomChunksSheetProps) {
  const chunksQuery = useHostSbomChunks(host.hostId)
  const isMobile = useIsMobile()
  const [expandedChunkId, setExpandedChunkId] = useState<string | null>(null)
  const [notice, setNotice] = useState<{ message: string; isError: boolean } | null>(null)

  const data = chunksQuery.data
  const chunks = data?.chunks ?? []
  const defender = data?.defenderTempExclusionStatus ?? null

  const toggleWarnings = (chunkId: string) => {
    setExpandedChunkId((prev) => (prev === chunkId ? null : chunkId))
  }

  const showNotice = (message: string, isError = false) => {
    setNotice({ message, isError })
  }

  return (
    <Sheet open onClose={onClose} width="sm:w-[640px] lg:w-[860px]">
      <SheetHeader onClose={onClose}>
        <div className="flex items-center gap-2 min-w-0">
          <Boxes className="h-4 w-4 text-sky-400 shrink-0" />
          <SheetTitle className="truncate">SBOM Collection Chunks</SheetTitle>
          {data?.overallStatus && (
            <Badge
              variant={
                data.overallStatus === 'Completed'
                  ? 'success'
                  : data.overallStatus === 'Failed'
                  ? 'destructive'
                  : data.overallStatus === 'Cancelled'
                  ? 'default'
                  : 'warning'
              }
              className="text-[10px] px-1.5 py-0 shrink-0"
              data-testid="sbom-chunks-overall-status"
            >
              {data.overallStatus}
            </Badge>
          )}
        </div>
        <SheetDescription>
          {host.friendlyName || host.hostname} · run {data?.runId ?? 'latest'} ·{' '}
          {data
            ? `${data.chunksCompleted}/${data.chunksTotal} chunks completed` +
              (data.chunksFailed > 0 ? `, ${data.chunksFailed} failed` : '')
            : 'loading…'}
        </SheetDescription>
      </SheetHeader>

      <SheetBody className="space-y-4">
        {notice && (
          <div
            className={`p-3 rounded-xl text-xs flex items-start justify-between gap-2 ${
              notice.isError
                ? 'bg-rose-950/40 border border-rose-800/60 text-rose-300'
                : 'bg-sky-950/60 border border-sky-800/80 text-sky-200'
            }`}
            data-testid="sbom-chunks-notice"
          >
            <span>{notice.message}</span>
            <button
              type="button"
              onClick={() => setNotice(null)}
              className="shrink-0 p-1 rounded hover:bg-zinc-800/60 min-w-[32px] min-h-[32px] flex items-center justify-center"
              aria-label="Dismiss notice"
            >
              <X className="h-3.5 w-3.5" />
            </button>
          </div>
        )}

        {/* Rollup + Defender read-only badge */}
        <div className="p-3.5 bg-zinc-950/60 border border-zinc-800 rounded-xl space-y-2.5">
          <div className="flex items-center gap-2 flex-wrap">
            <Badge variant="default" className="text-[10px] px-1.5 py-0 font-mono" data-testid="sbom-chunks-rollup">
              {data ? `${data.chunksCompleted} completed · ${data.chunksFailed} failed · ${data.chunksTotal} total` : '—'}
            </Badge>
            {defender && (
              <Badge
                variant={DEFENDER_BADGE[defender].variant}
                className="text-[10px] px-1.5 py-0"
                title={DEFENDER_BADGE[defender].title}
                data-testid="sbom-chunks-defender-badge"
              >
                {DEFENDER_BADGE[defender].label}
              </Badge>
            )}
          </div>
          <p className="text-[11px] text-zinc-500">
            Chunked syft collection splits each host into scan-root chunks; the rollup above is the
            latest run. Defender temp-dir exclusions are read-only diagnostics — manage them on the
            host itself.
          </p>
        </div>

        {chunksQuery.isLoading ? (
          <div className="p-6 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-zinc-800 rounded-xl">
            Loading chunk status...
          </div>
        ) : chunksQuery.isError ? (
          <div className="p-6 text-center text-xs text-rose-300 bg-rose-950/20 border border-rose-800/60 rounded-xl">
            Failed to load chunk status:{' '}
            {chunksQuery.error instanceof Error ? chunksQuery.error.message : 'network error'}
          </div>
        ) : chunks.length === 0 ? (
          <div className="p-6 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-dashed border-zinc-800 rounded-xl">
            No chunked collection run recorded for this host yet.
          </div>
        ) : isMobile ? (
          /* Mobile compact cards (<768px) */
          <div className="space-y-2.5 md:hidden" data-testid="sbom-chunks-mobile-cards">
            {chunks.map((chunk) => (
              <div
                key={chunk.chunkId}
                className="p-3.5 rounded-xl border bg-zinc-900/60 border-zinc-800/80 space-y-2 shadow-xs"
                data-testid="sbom-chunk-card"
              >
                <div className="flex items-center justify-between gap-2">
                  <span className="text-xs font-semibold text-zinc-100 font-mono truncate">
                    {chunk.chunkId}
                  </span>
                  <ChunkStatusBadge chunk={chunk} />
                </div>
                <p className="text-[11px] text-zinc-400 font-mono break-all" title={chunk.rootPath}>
                  {chunk.rootPath}
                </p>
                <ChunkStats chunk={chunk} />
                <ChunkWarnings
                  chunk={chunk}
                  expanded={expandedChunkId === chunk.chunkId}
                  onToggle={() => toggleWarnings(chunk.chunkId)}
                />
                <div className="flex justify-end pt-1">
                  <ChunkRetryButton host={host} chunk={chunk} onNotice={showNotice} />
                </div>
              </div>
            ))}
          </div>
        ) : (
          /* Desktop dense table (>=768px) */
          <div className="hidden md:block rounded-xl border border-zinc-800 bg-zinc-900/40 overflow-x-auto">
            <table className="w-full caption-bottom text-sm text-left border-collapse">
              <thead className="border-b border-zinc-800 bg-zinc-950/60 text-xs font-semibold text-zinc-400 uppercase tracking-wider">
                <tr>
                  <th className="px-3 py-2">Chunk</th>
                  <th className="px-3 py-2">Root Path</th>
                  <th className="px-3 py-2 w-28">Status</th>
                  <th className="px-3 py-2 w-20">Duration</th>
                  <th className="px-3 py-2 w-24">Compressed</th>
                  <th className="px-3 py-2 w-24 text-right">Components</th>
                  <th className="px-3 py-2 w-20 text-right">Skipped</th>
                  <th className="px-3 py-2 w-40">Warnings</th>
                  <th className="px-3 py-2 w-24 text-right">Actions</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-zinc-800/60 text-zinc-200">
                {chunks.map((chunk) => (
                  <tr key={chunk.chunkId} data-testid="sbom-chunk-row">
                    <td className="px-3 py-2.5 text-xs font-mono text-zinc-100">{chunk.chunkId}</td>
                    <td
                      className="px-3 py-2.5 text-xs font-mono text-zinc-400 truncate max-w-[200px]"
                      title={chunk.rootPath}
                    >
                      {chunk.rootPath}
                    </td>
                    <td className="px-3 py-2.5">
                      <ChunkStatusBadge chunk={chunk} />
                    </td>
                    <td className="px-3 py-2.5 text-xs text-zinc-400 whitespace-nowrap">
                      {formatDuration(chunk.durationMs)}
                    </td>
                    <td className="px-3 py-2.5 text-xs text-zinc-400 whitespace-nowrap">
                      {formatBytes(chunk.compressedBytes)}
                    </td>
                    <td className="px-3 py-2.5 text-xs font-mono text-zinc-300 text-right">
                      {chunk.componentCount}
                    </td>
                    <td className="px-3 py-2.5 text-xs font-mono text-zinc-300 text-right">
                      {chunk.skippedPathsCount}
                    </td>
                    <td className="px-3 py-2.5 align-top">
                      <ChunkWarnings
                        chunk={chunk}
                        expanded={expandedChunkId === chunk.chunkId}
                        onToggle={() => toggleWarnings(chunk.chunkId)}
                      />
                    </td>
                    <td className="px-3 py-2.5 text-right">
                      <ChunkRetryButton host={host} chunk={chunk} onNotice={showNotice} />
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </SheetBody>

      <SheetFooter>
        <Button
          variant="outline"
          size="sm"
          className="h-8 min-h-[44px] md:min-h-0 gap-1.5"
          onClick={() => void chunksQuery.refetch()}
          title="Refresh chunk status"
          data-testid="sbom-chunks-refresh"
        >
          <RefreshCw className={`h-3 w-3 ${chunksQuery.isFetching ? 'animate-spin' : ''}`} />
          Refresh
        </Button>
        <Button variant="ghost" size="sm" className="min-h-[44px] md:min-h-0" onClick={onClose}>
          Close
        </Button>
      </SheetFooter>
    </Sheet>
  )
}