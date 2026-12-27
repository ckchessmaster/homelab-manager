import { useEffect, useRef, useState } from 'react'
import { History, GitCompare, RotateCcw, CheckCircle2, AlertTriangle, RefreshCw } from 'lucide-react'
import { Sheet, SheetHeader, SheetTitle, SheetDescription, SheetBody } from '../../components/ui/sheet'
import { Button } from '../../components/ui/button'
import { Badge } from '../../components/ui/badge'
import { Select } from '../../components/ui/select'
import {
  useCloudflareSnapshots,
  useDiffCloudflareSnapshots,
  usePreviewCloudflareRestore,
  useRestoreCloudflareSnapshot,
} from './useCloudflare'
import { useAuthUser } from '../auth/useAuthUser'
import type { CloudflareRestorePreviewDto, CloudflareSnapshotDiffDto } from '../../api/cloudflare'

interface CloudflareSnapshotsDrawerProps {
  open: boolean
  onClose: () => void
  zoneId: string
  zoneName: string
  onRestored?: (msg: string, variant?: 'success' | 'error') => void
}

export function CloudflareSnapshotsDrawer({
  open,
  onClose,
  zoneId,
  zoneName,
  onRestored,
}: CloudflareSnapshotsDrawerProps) {
  const auth = useAuthUser()
  const { data: snapshots = [], isLoading, refetch } = useCloudflareSnapshots(open ? zoneId : null)
  const diffMutation = useDiffCloudflareSnapshots()
  const previewMutation = usePreviewCloudflareRestore()
  const restoreMutation = useRestoreCloudflareSnapshot()

  const [fromId, setFromId] = useState('')
  const [toId, setToId] = useState('')
  const [diffResult, setDiffResult] = useState<CloudflareSnapshotDiffDto | null>(null)
  const [restorePreview, setRestorePreview] = useState<CloudflareRestorePreviewDto | null>(null)
  const [selectedKeys, setSelectedKeys] = useState<Set<string>>(new Set())
  const [deleteAdditions, setDeleteAdditions] = useState(true)
  const [statusMessage, setStatusMessage] = useState<string | null>(null)
  const [errorMsg, setErrorMsg] = useState<string | null>(null)
  const activeZoneRef = useRef(zoneId)
  activeZoneRef.current = zoneId

  useEffect(() => {
    setFromId('')
    setToId('')
    setDiffResult(null)
    setRestorePreview(null)
    setSelectedKeys(new Set())
    setDeleteAdditions(true)
    setStatusMessage(null)
    setErrorMsg(null)
  }, [open, zoneId])

  const handleDiff = async (targetToLive = false) => {
    const sourceId = fromId || snapshots[0]?.id
    if (!sourceId) return
    const reqZoneId = zoneId
    setErrorMsg(null)
    setRestorePreview(null)
    try {
      const res = await diffMutation.mutateAsync({
        zoneId: reqZoneId,
        fromId: sourceId,
        toId: targetToLive ? undefined : toId || undefined,
      })
      if (activeZoneRef.current !== reqZoneId) return
      setDiffResult(res)
    } catch (err) {
      if (activeZoneRef.current !== reqZoneId) return
      setErrorMsg(err instanceof Error ? err.message : 'Failed to diff snapshots.')
    }
  }

  const handlePreviewRestore = async (snapshotId: string) => {
    const reqZoneId = zoneId
    setErrorMsg(null)
    setStatusMessage(null)
    setDiffResult(null)
    try {
      const preview = await previewMutation.mutateAsync({ zoneId: reqZoneId, snapshotId })
      if (activeZoneRef.current !== reqZoneId) return
      setRestorePreview(preview)
      const allKeys = new Set<string>([
        ...preview.diff.added.map((i) => i.recordKey),
        ...preview.diff.modified.map((i) => i.recordKey),
        ...preview.diff.removed.map((i) => i.recordKey),
      ])
      setSelectedKeys(allKeys)
      setDeleteAdditions(true)
    } catch (err) {
      if (activeZoneRef.current !== reqZoneId) return
      setErrorMsg(err instanceof Error ? err.message : 'Failed to load restore preview.')
    }
  }

  const toggleKey = (key: string) => {
    setSelectedKeys((prev) => {
      const next = new Set(prev)
      if (next.has(key)) next.delete(key)
      else next.add(key)
      return next
    })
  }

  const handleApplyRestore = async () => {
    if (!restorePreview) return
    const reqZoneId = zoneId
    setErrorMsg(null)
    setStatusMessage(null)
    try {
      const res = await restoreMutation.mutateAsync({
        zoneId: reqZoneId,
        snapshotId: restorePreview.snapshotId,
        request: {
          includeRecordKeys: Array.from(selectedKeys),
          deleteAdditions,
        },
      })
      if (activeZoneRef.current !== reqZoneId) return
      const summary = `Restored DNS records: +${res.createdCount} created, ~${res.updatedCount} updated, -${res.deletedCount} deleted.`
      setRestorePreview(null)
      if (res.errors && res.errors.length > 0) {
        const errorSummary = `${summary} ${res.errors.length} error(s): ${res.errors.join('; ')}`
        setErrorMsg(errorSummary)
        onRestored?.(errorSummary, 'error')
      } else {
        setStatusMessage(summary)
        onRestored?.(summary, 'success')
      }
      refetch()
    } catch (err) {
      if (activeZoneRef.current !== reqZoneId) return
      setErrorMsg(err instanceof Error ? err.message : 'Failed to apply restore.')
    }
  }

  return (
    <Sheet open={open} onClose={onClose} width="w-full sm:w-[640px]">
      <SheetHeader onClose={onClose}>
        <div className="flex items-center gap-2">
          <History className="h-4 w-4 text-sky-400" />
          <SheetTitle>Snapshots &amp; Rollback — {zoneName}</SheetTitle>
        </div>
        <SheetDescription>
          Last 30 retained snapshots. Restores are DNS-only (SSL/TLS mode is shown as read-only context).
        </SheetDescription>
      </SheetHeader>

      <SheetBody className="p-4 space-y-5">
        {statusMessage && (
          <div role="status" className="p-3 rounded-lg bg-emerald-950/30 border border-emerald-800/50 text-xs text-emerald-300 flex items-center gap-2">
            <CheckCircle2 className="h-4 w-4 shrink-0" />
            <span>{statusMessage}</span>
          </div>
        )}
        {errorMsg && (
          <div role="alert" className="p-3 rounded-lg bg-rose-950/30 border border-rose-800/50 text-xs text-rose-300 flex items-start gap-2">
            <AlertTriangle className="h-4 w-4 shrink-0 mt-0.5" />
            <span className="break-words">{errorMsg}</span>
          </div>
        )}

        {/* Compare Controls */}
        {snapshots.length > 0 && (
          <div className="p-3 rounded-xl bg-zinc-900/70 border border-zinc-800 space-y-3">
            <div className="text-xs font-medium text-zinc-200 flex items-center gap-1.5">
              <GitCompare className="h-3.5 w-3.5 text-sky-400" />
              Compare Snapshots
            </div>
            <div className="grid grid-cols-1 sm:grid-cols-2 gap-2">
              <Select value={fromId || snapshots[0]?.id || ''} onChange={(e) => setFromId(e.target.value)} className="h-9 text-xs">
                {snapshots.map((s) => (
                  <option key={s.id} value={s.id}>
                    From: {s.trigger} · {new Date(s.capturedAt).toLocaleString()}
                  </option>
                ))}
              </Select>
              <Select value={toId} onChange={(e) => setToId(e.target.value)} className="h-9 text-xs">
                <option value="">To: Live DNS</option>
                {snapshots.map((s) => (
                  <option key={s.id} value={s.id}>
                    To: {s.trigger} · {new Date(s.capturedAt).toLocaleString()}
                  </option>
                ))}
              </Select>
            </div>
            <div className="flex flex-wrap gap-2">
              <Button
                type="button"
                variant="outline"
                size="sm"
                className="min-h-[44px] md:min-h-0"
                onClick={() => handleDiff(false)}
                disabled={diffMutation.isPending}
              >
                {diffMutation.isPending ? 'Diffing...' : 'Compare'}
              </Button>
              <Button
                type="button"
                variant="outline"
                size="sm"
                className="min-h-[44px] md:min-h-0"
                onClick={() => handleDiff(true)}
                disabled={diffMutation.isPending}
              >
                Compare with Live
              </Button>
            </div>
          </div>
        )}

        {/* Diff View */}
        {diffResult && <SnapshotDiffPanel diff={diffResult} />}

        {/* Restore Preview */}
        {restorePreview && (
          <div className="p-4 rounded-xl bg-zinc-900 border border-sky-700/50 space-y-3">
            <div className="flex items-center justify-between">
              <h4 className="text-xs font-semibold text-zinc-100">
                Restore Preview ({new Date(restorePreview.snapshotCapturedAt).toLocaleString()})
              </h4>
              <Badge variant="default">{restorePreview.totalOperations} change(s)</Badge>
            </div>

            {restorePreview.diff.zoneStateDiff && (
              <div className="text-[11px] text-zinc-400 p-2 rounded bg-zinc-950/60 border border-zinc-800">
                SSL/TLS Mode (read-only context):{' '}
                <span className="font-mono text-zinc-200">{restorePreview.diff.zoneStateDiff.sslModeBefore || 'n/a'}</span>
                {' → '}
                <span className="font-mono text-zinc-200">{restorePreview.diff.zoneStateDiff.sslModeAfter || 'n/a'}</span>
              </div>
            )}

            <label className="flex items-center gap-2 text-xs text-zinc-300 cursor-pointer">
              <input
                type="checkbox"
                checked={deleteAdditions}
                onChange={(e) => setDeleteAdditions(e.target.checked)}
                className="h-4 w-4 accent-sky-500"
              />
              Delete records added after this snapshot (full reconciliation)
            </label>

            {restorePreview.totalOperations === 0 ? (
              <div className="text-xs text-emerald-300 p-2">Live DNS already matches this snapshot.</div>
            ) : (
              <div className="space-y-1.5 max-h-60 overflow-y-auto">
                {restorePreview.diff.added.map((item) => (
                  <label key={item.recordKey} className="flex items-start gap-2 p-2 rounded bg-emerald-950/20 border border-emerald-900/50 text-xs cursor-pointer">
                    <input
                      type="checkbox"
                      checked={selectedKeys.has(item.recordKey)}
                      onChange={() => toggleKey(item.recordKey)}
                      className="h-4 w-4 mt-0.5 accent-emerald-500"
                    />
                    <div className="min-w-0">
                      <span className="text-emerald-400 font-semibold">+ Create</span>{' '}
                      <span className="font-mono text-zinc-100">{item.type} {item.name}</span>
                      <div className="font-mono text-[11px] text-zinc-400 break-all">{item.after?.content}</div>
                    </div>
                  </label>
                ))}
                {restorePreview.diff.modified.map((item) => (
                  <label key={item.recordKey} className="flex items-start gap-2 p-2 rounded bg-amber-950/20 border border-amber-900/50 text-xs cursor-pointer">
                    <input
                      type="checkbox"
                      checked={selectedKeys.has(item.recordKey)}
                      onChange={() => toggleKey(item.recordKey)}
                      className="h-4 w-4 mt-0.5 accent-amber-500"
                    />
                    <div className="min-w-0">
                      <span className="text-amber-400 font-semibold">~ Update</span>{' '}
                      <span className="font-mono text-zinc-100">{item.type} {item.name}</span>
                      <div className="text-[11px] text-zinc-400">
                        {item.changes.map((c) => `${c.field}: ${c.before ?? '—'} → ${c.after ?? '—'}`).join(' · ')}
                      </div>
                    </div>
                  </label>
                ))}
                {deleteAdditions &&
                  restorePreview.diff.removed.map((item) => (
                    <label key={item.recordKey} className="flex items-start gap-2 p-2 rounded bg-rose-950/20 border border-rose-900/50 text-xs cursor-pointer">
                      <input
                        type="checkbox"
                        checked={selectedKeys.has(item.recordKey)}
                        onChange={() => toggleKey(item.recordKey)}
                        className="h-4 w-4 mt-0.5 accent-rose-500"
                      />
                      <div className="min-w-0">
                        <span className="text-rose-400 font-semibold">- Delete</span>{' '}
                        <span className="font-mono text-zinc-100">{item.type} {item.name}</span>
                        <div className="font-mono text-[11px] text-zinc-400 break-all">{item.before?.content}</div>
                      </div>
                    </label>
                  ))}
              </div>
            )}

            <div className="flex justify-end gap-2 pt-2 border-t border-zinc-800">
              <Button type="button" variant="outline" size="sm" className="min-h-[44px] md:min-h-0" onClick={() => setRestorePreview(null)}>
                Cancel
              </Button>
              {auth.isAdmin && restorePreview.totalOperations > 0 && (
                <Button
                  type="button"
                  variant="primary"
                  size="sm"
                  className="min-h-[44px] md:min-h-0 gap-1.5"
                  onClick={handleApplyRestore}
                  disabled={restoreMutation.isPending || selectedKeys.size === 0}
                >
                  <RotateCcw className="h-3.5 w-3.5" />
                  {restoreMutation.isPending ? 'Applying...' : 'Apply Restore'}
                </Button>
              )}
            </div>
          </div>
        )}

        {/* Snapshot History List */}
        <div className="space-y-2">
          <div className="flex items-center justify-between">
            <h4 className="text-xs font-semibold uppercase tracking-wider text-zinc-500">
              History ({snapshots.length}/30)
            </h4>
            <Button type="button" variant="outline" size="sm" className="min-h-[44px] md:min-h-0" onClick={() => refetch()}>
              <RefreshCw className="h-3.5 w-3.5" />
            </Button>
          </div>

          {isLoading ? (
            <div className="p-6 text-center text-xs text-zinc-500">Loading snapshots...</div>
          ) : snapshots.length === 0 ? (
            <div className="p-6 text-center text-xs text-zinc-500 border border-dashed border-zinc-800 rounded-xl">
              No snapshots yet. Run Sync Now to capture your first snapshot.
            </div>
          ) : (
            <div className="space-y-2">
              {snapshots.map((snap) => (
                <div
                  key={snap.id}
                  className="p-3 rounded-xl bg-zinc-900/60 border border-zinc-800 flex flex-col sm:flex-row sm:items-center justify-between gap-2"
                >
                  <div className="space-y-1">
                    <div className="flex items-center gap-2 flex-wrap">
                      <Badge variant={snap.trigger === 'pre_change' ? 'warning' : snap.trigger === 'manual' ? 'info' : 'default'}>
                        {snap.trigger}
                      </Badge>
                      <span className="text-xs font-medium text-zinc-100">
                        {new Date(snap.capturedAt).toLocaleString()}
                      </span>
                    </div>
                    <div className="text-[11px] text-zinc-400 font-mono">
                      {snap.recordCount} records · SSL: {snap.sslMode || 'n/a'} · {snap.contentHash.slice(0, 8)}
                      {snap.initiatedBy ? ` · ${snap.initiatedBy}` : ''}
                    </div>
                  </div>
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    className="min-h-[44px] md:min-h-0 gap-1.5 shrink-0"
                    onClick={() => handlePreviewRestore(snap.id)}
                    disabled={previewMutation.isPending}
                  >
                    <RotateCcw className="h-3.5 w-3.5" />
                    Preview Restore
                  </Button>
                </div>
              ))}
            </div>
          )}
        </div>
      </SheetBody>
    </Sheet>
  )
}

function SnapshotDiffPanel({ diff }: { diff: CloudflareSnapshotDiffDto }) {
  const total = diff.added.length + diff.removed.length + diff.modified.length
  return (
    <div className="p-3 rounded-xl bg-zinc-950/60 border border-zinc-800 space-y-2 text-xs">
      <div className="flex items-center justify-between">
        <span className="font-medium text-zinc-200">
          {diff.fromLabel} → {diff.toLabel}
        </span>
        <Badge variant="default">{total} diff(s)</Badge>
      </div>
      {diff.zoneStateDiff && (
        <div className="text-[11px] text-zinc-400">
          SSL/TLS (read-only): {diff.zoneStateDiff.sslModeBefore || 'n/a'} → {diff.zoneStateDiff.sslModeAfter || 'n/a'}
        </div>
      )}
      {total === 0 ? (
        <div className="text-emerald-300">No DNS record differences found.</div>
      ) : (
        <div className="space-y-1 max-h-48 overflow-y-auto">
          {diff.added.map((i) => (
            <div key={i.recordKey} className="text-emerald-300 font-mono text-[11px]">
              + {i.type} {i.name} → {i.after?.content}
            </div>
          ))}
          {diff.modified.map((i) => (
            <div key={i.recordKey} className="text-amber-300 font-mono text-[11px]">
              ~ {i.type} {i.name}: {i.changes.map((c) => `${c.field} ${c.before ?? '—'}→${c.after ?? '—'}`).join(', ')}
            </div>
          ))}
          {diff.removed.map((i) => (
            <div key={i.recordKey} className="text-rose-300 font-mono text-[11px]">
              - {i.type} {i.name} ({i.before?.content})
            </div>
          ))}
        </div>
      )}
    </div>
  )
}
