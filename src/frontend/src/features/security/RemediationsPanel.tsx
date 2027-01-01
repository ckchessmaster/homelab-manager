import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  ClipboardList,
  ShieldAlert,
  Play,
  CheckCircle2,
  XCircle,
  Ban,
  RotateCcw,
  Terminal,
  Copy,
  Download,
  Eye,
  AlertTriangle,
  Server,
  Plus,
} from 'lucide-react'
import { MetricStrip } from '../../components/ui/metric-strip'
import {
  TableToolbar,
  TableToolbarSearch,
  TableToolbarGroup,
  TableToolbarActions,
} from '../../components/ui/table-toolbar'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../../components/ui/table'
import { Button } from '../../components/ui/button'
import { Select } from '../../components/ui/select'
import { Input } from '../../components/ui/input'
import { Badge } from '../../components/ui/badge'
import {
  Dialog,
  DialogHeader,
  DialogTitle,
  DialogDescription,
  DialogBody,
  DialogFooter,
} from '../../components/ui/dialog'
import {
  Sheet,
  SheetHeader,
  SheetTitle,
  SheetDescription,
  SheetBody,
  SheetFooter,
} from '../../components/ui/sheet'
import { RoleGate } from '../auth/RoleGate'
import { useAuthUser } from '../auth/useAuthUser'
import { useIsMobile } from '../../hooks/useMediaQuery'
import { ApiError } from '../../api/client'
import {
  fetchScriptRuns,
  fetchScriptRun,
  stageScriptRun,
  approveScriptRun,
  cancelScriptRun,
  retryFailedScriptHosts,
  fetchScriptHostFullLog,
  downloadScriptHostFullLog,
  SCRIPT_RUN_STATUSES,
  type ScriptRunStatus,
  type ScriptOsType,
  type ScriptShell,
  type ScriptRunSummaryDto,
  type ScriptRunHostDto,
  type ScriptRunDetailDto,
  type StageScriptRunRequest,
} from '../../api/remediations'

// ---------------------------------------------------------------------------
// Query keys & hooks
// ---------------------------------------------------------------------------

export const SCRIPT_RUNS_QUERY_KEY = ['security', 'remediations']

export function scriptRunQueryKey(runId: string) {
  return [...SCRIPT_RUNS_QUERY_KEY, 'detail', runId]
}

export function useScriptRuns(
  filters?: { status?: ScriptRunStatus | ''; osType?: ScriptOsType | ''; page?: number },
  options?: { enabled?: boolean }
) {
  return useQuery({
    queryKey: [...SCRIPT_RUNS_QUERY_KEY, 'list', filters ?? {}],
    queryFn: ({ signal }) => fetchScriptRuns(filters, signal),
    retry: false,
    enabled: options?.enabled ?? true,
    placeholderData: (previousData) => previousData,
  })
}

/** Run detail with 3s polling while the run is Approved/Running (AbortSignal-aware). */
export function useScriptRunDetail(runId: string | null, initial?: ScriptRunDetailDto | null) {
  return useQuery({
    queryKey: scriptRunQueryKey(runId ?? 'none'),
    queryFn: ({ signal }) => fetchScriptRun(runId!, signal),
    enabled: Boolean(runId),
    retry: false,
    refetchInterval: (query) => {
      const status = query.state.data?.run.status
      return status === 'Approved' || status === 'Running' ? 3000 : false
    },
    initialData: initial ?? undefined,
  })
}

// ---------------------------------------------------------------------------
// Status presentation
// ---------------------------------------------------------------------------

const RUN_STATUS_BADGE: Record<ScriptRunStatus, { variant: 'default' | 'success' | 'warning' | 'destructive' | 'info'; dot?: boolean; pulse?: boolean }> = {
  PendingApproval: { variant: 'warning', dot: true },
  Approved: { variant: 'info' },
  Running: { variant: 'info', dot: true, pulse: true },
  Completed: { variant: 'success' },
  CompletedWithErrors: { variant: 'warning' },
  Failed: { variant: 'destructive' },
  Cancelled: { variant: 'default' },
}

const HOST_STATUS_BADGE: Record<string, { variant: 'default' | 'success' | 'warning' | 'destructive' | 'info'; dot?: boolean; pulse?: boolean }> = {
  Pending: { variant: 'default' },
  Skipped: { variant: 'default' },
  Offline: { variant: 'warning' },
  AuthFailed: { variant: 'destructive' },
  Running: { variant: 'info', dot: true, pulse: true },
  Succeeded: { variant: 'success' },
  Failed: { variant: 'destructive' },
  TimedOut: { variant: 'warning' },
  Cancelled: { variant: 'default' },
}

function StatusBadge({ status }: { status: string }) {
  const cfg = RUN_STATUS_BADGE[status as ScriptRunStatus] ?? { variant: 'default' as const }
  return (
    <Badge variant={cfg.variant} dot={cfg.dot} pulse={cfg.pulse} className="text-[10px] px-2 py-0 whitespace-nowrap">
      {status}
    </Badge>
  )
}

function HostStatusBadge({ status }: { status: string }) {
  const cfg = HOST_STATUS_BADGE[status] ?? { variant: 'default' as const }
  return (
    <Badge variant={cfg.variant} dot={cfg.dot} pulse={cfg.pulse} className="text-[10px] px-2 py-0 whitespace-nowrap">
      {status}
    </Badge>
  )
}

function formatRelativeTime(iso?: string | null): string {
  if (!iso) return '—'
  try {
    const diffMs = Date.now() - new Date(iso).getTime()
    const minutes = Math.round(diffMs / 60000)
    if (minutes < 1) return 'Just now'
    if (minutes < 60) return `${minutes}m ago`
    const hours = Math.round(minutes / 60)
    if (hours < 24) return `${hours}h ago`
    return `${Math.round(hours / 24)}d ago`
  } catch {
    return 'Unknown'
  }
}

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KiB`
  return `${(bytes / (1024 * 1024)).toFixed(1)} MiB`
}

function errorBannerMessage(error: unknown): string {
  if (error instanceof ApiError) {
    switch (error.status) {
      case 403:
        return `Forbidden (403): ${error.message}`
      case 409:
        return `Conflict (409): ${error.message}`
      case 401:
        return `Unauthorized (401): your session expired — sign in again.`
      case 500:
        return `Server error (500): ${error.message}`
      default:
        return `Request failed (${error.status}): ${error.message}`
    }
  }

  if (error instanceof Error) {
    // Network failures surface as TypeError from fetch without a status.
    return error.message === 'Failed to fetch'
      ? 'Network error: the ControlPlane API is unreachable.'
      : error.message
  }

  return 'An unexpected error occurred.'
}

// ---------------------------------------------------------------------------
// Stage Script dialog
// ---------------------------------------------------------------------------

interface StageScriptDialogProps {
  open: boolean
  onClose: () => void
  onStaged: (runId: string) => void
}

function StageScriptDialog({ open, onClose, onStaged }: StageScriptDialogProps) {
  const queryClient = useQueryClient()
  const [title, setTitle] = useState('')
  const [osType, setOsType] = useState<ScriptOsType>('linux')
  const [shell, setShell] = useState<ScriptShell>('sh')
  const [hostIdsText, setHostIdsText] = useState('')
  const [targetAllMatching, setTargetAllMatching] = useState(true)
  const [scriptBody, setScriptBody] = useState('')
  const [runElevated, setRunElevated] = useState(false)
  const [timeoutSeconds, setTimeoutSeconds] = useState(300)
  const [maxConcurrency, setMaxConcurrency] = useState(1)
  const [canaryFirst, setCanaryFirst] = useState(true)
  const [stopOnFailureThreshold, setStopOnFailureThreshold] = useState(1)
  const [triggerPostScan, setTriggerPostScan] = useState(false)
  const [formError, setFormError] = useState<string | null>(null)

  const shells: ScriptShell[] = osType === 'windows' ? ['powershell', 'pwsh'] : ['bash', 'sh']

  const stageMutation = useMutation({
    mutationFn: (request: StageScriptRunRequest) => stageScriptRun(request),
    onSuccess: (response) => {
      queryClient.invalidateQueries({ queryKey: SCRIPT_RUNS_QUERY_KEY })
      onStaged(response.run.run.id)
      onClose()
    },
    onError: (error) => setFormError(errorBannerMessage(error)),
  })

  useEffect(() => {
    if (open) {
      setFormError(null)
    }
  }, [open])

  const handleSubmit = () => {
    setFormError(null)

    if (!title.trim()) {
      setFormError('Title is required.')
      return
    }

    if (!scriptBody.trim()) {
      setFormError('Script body is required.')
      return
    }

    const hostIds = targetAllMatching
      ? null
      : hostIdsText
          .split(/[\s,]+/)
          .map((entry) => entry.trim())
          .filter(Boolean)

    if (!targetAllMatching && (hostIds?.length ?? 0) === 0) {
      setFormError('Enter at least one target host id, or enable "All matching OS".')
      return
    }

    stageMutation.mutate({
      title: title.trim(),
      osType,
      shell: shells.includes(shell) ? shell : shells[0],
      scriptBody,
      hostIds,
      runElevated,
      timeoutSeconds,
      maxConcurrency,
      canaryFirst,
      stopOnFailureThreshold,
      triggerPostScan,
    })
  }

  return (
    <Dialog open={open} onClose={onClose} maxWidth="2xl">
      <DialogHeader>
        <DialogTitle>Stage Remediation Script</DialogTitle>
        <DialogDescription>
          Staged runs are immutable and NEVER execute until a human approves them with the exact
          SHA-256 digest (Admin required when elevated).
        </DialogDescription>
      </DialogHeader>
      <DialogBody className="space-y-4">
        {formError && (
          <div
            role="alert"
            data-testid="stage-form-error"
            className="flex items-start gap-2 rounded-lg border border-rose-800/60 bg-rose-950/50 px-3 py-2 text-xs text-rose-200"
          >
            <AlertTriangle className="h-4 w-4 shrink-0 mt-0.5" />
            <span>{formError}</span>
          </div>
        )}

        <div className="space-y-1.5">
          <label htmlFor="stage-title" className="text-xs font-medium text-zinc-400">Title</label>
          <Input
            id="stage-title"
            value={title}
            onChange={(e) => setTitle(e.target.value)}
            placeholder="e.g. Patch openssl on Linux fleet"
            data-testid="stage-title-input"
          />
        </div>

        <div className="grid grid-cols-2 gap-3">
          <div className="space-y-1.5">
            <label htmlFor="stage-ostype" className="text-xs font-medium text-zinc-400">OS Type</label>
            <Select
              id="stage-ostype"
              value={osType}
              onChange={(e) => {
                const next = e.target.value as ScriptOsType
                setOsType(next)
                setShell(next === 'windows' ? 'powershell' : 'sh')
              }}
              data-testid="stage-ostype-select"
            >
              <option value="linux">Linux</option>
              <option value="windows">Windows</option>
            </Select>
          </div>
          <div className="space-y-1.5">
            <label htmlFor="stage-shell" className="text-xs font-medium text-zinc-400">Shell</label>
            <Select
              id="stage-shell"
              value={shell}
              onChange={(e) => setShell(e.target.value as ScriptShell)}
              data-testid="stage-shell-select"
            >
              {shells.map((option) => (
                <option key={option} value={option}>{option}</option>
              ))}
            </Select>
          </div>
        </div>

        <div className="space-y-1.5">
          <label className="flex items-center gap-2 text-xs text-zinc-300 cursor-pointer min-h-[44px]">
            <input
              type="checkbox"
              checked={targetAllMatching}
              onChange={(e) => setTargetAllMatching(e.target.checked)}
              data-testid="stage-target-all"
              className="h-4 w-4 rounded border-zinc-700 bg-zinc-900"
            />
            Target all hosts matching the OS type
          </label>
          {!targetAllMatching && (
            <Input
              value={hostIdsText}
              onChange={(e) => setHostIdsText(e.target.value)}
              placeholder="Comma-separated target host GUIDs"
              data-testid="stage-host-ids"
            />
          )}
        </div>

        <div className="space-y-1.5">
          <label htmlFor="stage-body" className="text-xs font-medium text-zinc-400">Script body</label>
          <textarea
            id="stage-body"
            value={scriptBody}
            onChange={(e) => setScriptBody(e.target.value)}
            rows={8}
            spellCheck={false}
            data-testid="stage-script-body"
            className="w-full rounded-lg border border-zinc-800 bg-zinc-950/80 px-3 py-2 text-xs font-mono text-zinc-100 focus:outline-none focus:ring-1 focus:ring-sky-500"
          />
        </div>

        <div className="grid grid-cols-3 gap-3">
          <div className="space-y-1.5">
            <label htmlFor="stage-timeout" className="text-xs font-medium text-zinc-400">Timeout (s)</label>
            <Input
              id="stage-timeout"
              type="number"
              min={10}
              max={3600}
              value={timeoutSeconds}
              onChange={(e) => setTimeoutSeconds(Number(e.target.value))}
            />
          </div>
          <div className="space-y-1.5">
            <label htmlFor="stage-concurrency" className="text-xs font-medium text-zinc-400">Max concurrency</label>
            <Input
              id="stage-concurrency"
              type="number"
              min={1}
              max={10}
              value={maxConcurrency}
              onChange={(e) => setMaxConcurrency(Number(e.target.value))}
            />
          </div>
          <div className="space-y-1.5">
            <label htmlFor="stage-threshold" className="text-xs font-medium text-zinc-400">Stop on failure</label>
            <Input
              id="stage-threshold"
              type="number"
              min={1}
              value={stopOnFailureThreshold}
              onChange={(e) => setStopOnFailureThreshold(Number(e.target.value))}
            />
          </div>
        </div>

        <div className="space-y-2">
          <label className="flex items-center gap-2 text-xs text-zinc-300 cursor-pointer min-h-[44px]">
            <input
              type="checkbox"
              checked={canaryFirst}
              onChange={(e) => setCanaryFirst(e.target.checked)}
              data-testid="stage-canary"
              className="h-4 w-4 rounded border-zinc-700 bg-zinc-900"
            />
            Canary first (require exit 0 before the remaining hosts)
          </label>
          <label className="flex items-center gap-2 text-xs text-zinc-300 cursor-pointer min-h-[44px]">
            <input
              type="checkbox"
              checked={runElevated}
              onChange={(e) => setRunElevated(e.target.checked)}
              data-testid="stage-elevated"
              className="h-4 w-4 rounded border-zinc-700 bg-zinc-900"
            />
            Elevated (requires Admin approval)
          </label>
          <label className="flex items-center gap-2 text-xs text-zinc-300 cursor-pointer min-h-[44px]">
            <input
              type="checkbox"
              checked={triggerPostScan}
              onChange={(e) => setTriggerPostScan(e.target.checked)}
              data-testid="stage-postscan"
              className="h-4 w-4 rounded border-zinc-700 bg-zinc-900"
            />
            Trigger post-run SBOM re-scan on hosts exiting 0
          </label>
        </div>
      </DialogBody>
      <DialogFooter>
        <Button variant="outline" onClick={onClose} className="min-h-[44px]">Cancel</Button>
        <Button
          onClick={handleSubmit}
          isLoading={stageMutation.isPending}
          data-testid="stage-submit"
          className="min-h-[44px]"
        >
          Stage for Approval
        </Button>
      </DialogFooter>
    </Dialog>
  )
}

// ---------------------------------------------------------------------------
// Run detail sheet
// ---------------------------------------------------------------------------

interface RunDetailSheetProps {
  runId: string | null
  onClose: () => void
  onOpenRun: (runId: string) => void
}

function RunDetailSheet({ runId, onClose, onOpenRun }: RunDetailSheetProps) {
  const queryClient = useQueryClient()
  const { hasRole } = useAuthUser()
  const [cancelReason, setCancelReason] = useState('')
  const [dialog, setDialog] = useState<'none' | 'approve' | 'cancel' | 'retry'>('none')
  const [actionError, setActionError] = useState<string | null>(null)
  const [copied, setCopied] = useState(false)

  const { data: detail, isLoading, error } = useScriptRunDetail(runId)

  // Reset transient state strictly on run id change (never on refreshed object
  // references, so polling never wipes the cancel-reason input or banners).
  useEffect(() => {
    setCancelReason('')
    setDialog('none')
    setActionError(null)
    setCopied(false)
  }, [runId])

  const invalidate = useCallback(() => {
    queryClient.invalidateQueries({ queryKey: SCRIPT_RUNS_QUERY_KEY })
  }, [queryClient])

  const approveMutation = useMutation({
    mutationFn: ({ runId: id, sha }: { runId: string; sha: string }) => approveScriptRun(id, sha),
    onSuccess: () => {
      invalidate()
      setDialog('none')
      setActionError(null)
    },
    onError: (err) => setActionError(errorBannerMessage(err)),
  })

  const cancelMutation = useMutation({
    mutationFn: ({ runId: id, reason }: { runId: string; reason?: string }) => cancelScriptRun(id, reason),
    onSuccess: () => {
      invalidate()
      setDialog('none')
      setCancelReason('')
      setActionError(null)
    },
    onError: (err) => setActionError(errorBannerMessage(err)),
  })

  const retryMutation = useMutation({
    mutationFn: (id: string) => retryFailedScriptHosts(id),
    onSuccess: (response) => {
      invalidate()
      setDialog('none')
      setActionError(null)
      onOpenRun(response.run.run.id)
    },
    onError: (err) => setActionError(errorBannerMessage(err)),
  })

  const run = detail?.run
  const runElevated = run?.runElevated ?? false
  const canApprove = run ? (runElevated ? hasRole('Admin') : hasRole('Operator')) : false
  const approveBlockedByRole = Boolean(run?.runElevated) && !hasRole('Admin') && hasRole('Operator')

  const handleCopySha = async () => {
    if (!run) return
    try {
      await navigator.clipboard.writeText(run.scriptSha256)
      setCopied(true)
      setTimeout(() => setCopied(false), 2000)
    } catch {
      // Clipboard unavailable (insecure context): ignore.
    }
  }

  const retryableHosts = detail?.hosts.filter((h) =>
    ['Failed', 'TimedOut', 'Offline', 'AuthFailed'].includes(h.status)
  ) ?? []

  return (
    <>
      <Sheet open={Boolean(runId)} onClose={onClose} width="sm:w-[720px]">
        {detail && run ? (
          <>
            <SheetHeader>
              <SheetTitle className="flex items-center gap-2 flex-wrap">
                <span data-testid="detail-title">{run.title}</span>
                <StatusBadge status={run.status} />
                {runElevated && (
                  <Badge variant="destructive" className="text-[10px] px-2 py-0">ELEVATED</Badge>
                )}
                {run.parentRunId && (
                  <Badge variant="outline" className="text-[10px] px-2 py-0">retry of parent</Badge>
                )}
              </SheetTitle>
              <SheetDescription>
                {run.osType}/{run.shell} · {run.totalHosts} host(s) · staged {formatRelativeTime(run.createdAt)} by {run.createdBy}
              </SheetDescription>
            </SheetHeader>

            <SheetBody className="space-y-5">
              {actionError && (
                <div
                  role="alert"
                  data-testid="detail-action-error"
                  className="flex items-start gap-2 rounded-lg border border-rose-800/60 bg-rose-950/50 px-3 py-2 text-xs text-rose-200"
                >
                  <AlertTriangle className="h-4 w-4 shrink-0 mt-0.5" />
                  <span>{actionError}</span>
                </div>
              )}

              {error && (
                <div
                  role="alert"
                  data-testid="detail-refresh-error"
                  className="rounded-lg border border-rose-800/60 bg-rose-950/50 px-3 py-2 text-xs text-rose-200"
                >
                  {errorBannerMessage(error)}
                </div>
              )}

              {/* Immutable script + digest */}
              <section className="space-y-2">
                <div className="flex items-center justify-between gap-2 flex-wrap">
                  <h3 className="text-xs font-semibold uppercase tracking-wider text-zinc-500 flex items-center gap-1.5">
                    <Terminal className="h-3.5 w-3.5" /> Script (immutable)
                  </h3>
                  <button
                    type="button"
                    onClick={handleCopySha}
                    data-testid="copy-sha-button"
                    className="inline-flex items-center gap-1.5 rounded-lg border border-zinc-800 bg-zinc-900/60 px-2.5 py-1.5 text-[10px] font-mono text-zinc-300 hover:bg-zinc-800/60 transition-colors min-h-[44px] sm:min-h-0 cursor-pointer"
                    title="Copy SHA-256 digest"
                  >
                    {copied ? <CheckCircle2 className="h-3 w-3 text-emerald-400" /> : <Copy className="h-3 w-3" />}
                    <span data-testid="detail-sha">{run.scriptSha256.slice(0, 16)}…</span>
                  </button>
                </div>
                <pre
                  data-testid="detail-script-body"
                  className="max-h-56 overflow-auto rounded-lg border border-zinc-800 bg-zinc-950/80 px-3 py-2 text-[11px] leading-relaxed font-mono text-zinc-200 whitespace-pre-wrap"
                >
                  {detail.scriptBody}
                </pre>
                <p className="text-[10px] text-zinc-500 font-mono break-all" data-testid="detail-sha-full">
                  SHA-256: {run.scriptSha256}
                </p>
                {runElevated && (
                  <p className="text-[11px] text-amber-300/90 flex items-start gap-1.5">
                    <AlertTriangle className="h-3.5 w-3.5 shrink-0 mt-0.5" />
                    Elevated run: executes under the agent service account (LocalSystem / root) and
                    requires Admin approval.
                  </p>
                )}
              </section>

              {/* Rollout policy */}
              <section className="space-y-2">
                <h3 className="text-xs font-semibold uppercase tracking-wider text-zinc-500">Rollout policy</h3>
                <div className="grid grid-cols-2 sm:grid-cols-3 gap-2 text-[11px]">
                  <div className="rounded-lg border border-zinc-800 bg-zinc-900/40 px-2.5 py-1.5">
                    <span className="text-zinc-500">Canary first:</span>{' '}
                    <span className="text-zinc-200">{run.canaryFirst ? 'Yes' : 'No'}</span>
                  </div>
                  <div className="rounded-lg border border-zinc-800 bg-zinc-900/40 px-2.5 py-1.5">
                    <span className="text-zinc-500">Max concurrency:</span>{' '}
                    <span className="text-zinc-200">{run.maxConcurrency}</span>
                  </div>
                  <div className="rounded-lg border border-zinc-800 bg-zinc-900/40 px-2.5 py-1.5">
                    <span className="text-zinc-500">Stop on failure:</span>{' '}
                    <span className="text-zinc-200">{run.stopOnFailureThreshold}</span>
                  </div>
                  <div className="rounded-lg border border-zinc-800 bg-zinc-900/40 px-2.5 py-1.5">
                    <span className="text-zinc-500">Timeout:</span>{' '}
                    <span className="text-zinc-200">{run.timeoutSeconds}s</span>
                  </div>
                  <div className="rounded-lg border border-zinc-800 bg-zinc-900/40 px-2.5 py-1.5">
                    <span className="text-zinc-500">Post-scan:</span>{' '}
                    <span className="text-zinc-200">{run.triggerPostScan ? 'On exit 0' : 'Off'}</span>
                  </div>
                  <div className="rounded-lg border border-zinc-800 bg-zinc-900/40 px-2.5 py-1.5">
                    <span className="text-zinc-500">CVEs:</span>{' '}
                    <span className="text-zinc-200">{run.linkedCveIds.length > 0 ? run.linkedCveIds.join(', ') : '—'}</span>
                  </div>
                </div>
                {run.linkedFindingIds.length > 0 && (
                  <p className="text-[10px] text-zinc-500">
                    Linked findings: {run.linkedFindingIds.length}
                  </p>
                )}
                {run.cancelReason && (
                  <p className="text-[11px] text-zinc-400">
                    Cancel reason: <span className="text-zinc-200">{run.cancelReason}</span>
                    {run.cancelledBy && <span className="text-zinc-500"> (by {run.cancelledBy})</span>}
                  </p>
                )}
              </section>

              {/* Per-host execution rows */}
              <section className="space-y-2">
                <h3 className="text-xs font-semibold uppercase tracking-wider text-zinc-500">
                  Hosts ({detail.hosts.length})
                </h3>
                <div className="space-y-2">
                  {detail.hosts.map((host) => (
                    <HostExecutionCard key={host.id} host={host} runId={run.id} />
                  ))}
                </div>
              </section>
            </SheetBody>

            <SheetFooter className="flex-wrap gap-2">
              {run.status === 'PendingApproval' && (
                <div className="flex items-center gap-2 flex-wrap">
                  <RoleGate requiredRole={runElevated ? 'Admin' : 'Operator'} mode="disable">
                    <Button
                      onClick={() => setDialog('approve')}
                      disabled={!canApprove || approveMutation.isPending}
                      data-testid="approve-run-button"
                      className="min-h-[44px]"
                    >
                      <Play className="h-3.5 w-3.5" /> Approve &amp; Run
                    </Button>
                  </RoleGate>
                  {approveBlockedByRole && (
                    <span className="text-[10px] text-zinc-500" data-testid="approve-role-note">
                      Admin role required for elevated runs
                    </span>
                  )}
                </div>
              )}

              {['PendingApproval', 'Approved', 'Running'].includes(run.status) && (
                <RoleGate requiredRole="Operator" mode="disable">
                  <Button
                    variant="destructive"
                    onClick={() => setDialog('cancel')}
                    disabled={cancelMutation.isPending}
                    data-testid="cancel-run-button"
                    className="min-h-[44px]"
                  >
                    <Ban className="h-3.5 w-3.5" /> Cancel Run
                  </Button>
                </RoleGate>
              )}

              {retryableHosts.length > 0 && ['CompletedWithErrors', 'Failed', 'Cancelled'].includes(run.status) && (
                <RoleGate requiredRole="Operator" mode="disable">
                  <Button
                    variant="outline"
                    onClick={() => setDialog('retry')}
                    disabled={retryMutation.isPending}
                    data-testid="retry-failed-button"
                    className="min-h-[44px]"
                  >
                    <RotateCcw className="h-3.5 w-3.5" /> Retry Failed Hosts ({retryableHosts.length})
                  </Button>
                </RoleGate>
              )}

              <Button variant="ghost" onClick={onClose} className="min-h-[44px] ml-auto">Close</Button>
            </SheetFooter>
          </>
        ) : (
          <SheetBody>
            {error ? (
              /* Load failed (403/500/network): surface the REAL error — never
                 fall through to "Run not found." (the query has no data). */
              <div
                role="alert"
                data-testid="detail-load-error"
                className="flex items-start gap-2 rounded-lg border border-rose-800/60 bg-rose-950/50 px-3 py-2 text-xs text-rose-200"
              >
                <AlertTriangle className="h-4 w-4 shrink-0 mt-0.5" />
                <span>{errorBannerMessage(error)}</span>
              </div>
            ) : isLoading ? (
              <div className="flex items-center justify-center py-20 text-zinc-400 text-xs gap-2">
                <div className="h-4 w-4 border-2 border-sky-500 border-t-transparent rounded-full animate-spin" />
                Loading run detail…
              </div>
            ) : (
              <p className="py-20 text-center text-zinc-500 text-xs">Run not found.</p>
            )}
          </SheetBody>
        )}
      </Sheet>

      {/* Approve confirmation */}
      <Dialog open={dialog === 'approve'} onClose={() => setDialog('none')} maxWidth="lg">
        {run && (
          <>
            <DialogHeader>
              <DialogTitle>Approve remediation run</DialogTitle>
              <DialogDescription>
                Verify the digest matches the script you intend to run before approving.
              </DialogDescription>
            </DialogHeader>
            <DialogBody className="space-y-3 text-xs">
              {actionError && (
                <div role="alert" data-testid="approve-dialog-error" className="rounded-lg border border-rose-800/60 bg-rose-950/50 px-3 py-2 text-rose-200">
                  {actionError}
                </div>
              )}
              <div className="rounded-lg border border-zinc-800 bg-zinc-900/40 px-3 py-2 space-y-1.5">
                <p><span className="text-zinc-500">Targets:</span> <span className="text-zinc-100">{run.totalHosts} host(s)</span> ({run.osType}/{run.shell})</p>
                <p className="break-all"><span className="text-zinc-500">SHA-256:</span> <span className="font-mono text-zinc-100">{run.scriptSha256}</span></p>
                {runElevated && (
                  <p className="text-amber-300 flex items-start gap-1.5">
                    <AlertTriangle className="h-3.5 w-3.5 shrink-0 mt-0.5" />
                    Elevated run — executes as the agent service account (root/LocalSystem).
                  </p>
                )}
              </div>
              <p className="text-zinc-400">
                On approval the dispatcher verifies this digest again (fail-closed) and begins the
                canary-first rollout.
              </p>
            </DialogBody>
            <DialogFooter>
              <Button variant="outline" onClick={() => setDialog('none')} className="min-h-[44px]">Back</Button>
              <Button
                onClick={() => {
                  setActionError(null)
                  approveMutation.mutate({ runId: run.id, sha: run.scriptSha256 })
                }}
                isLoading={approveMutation.isPending}
                data-testid="confirm-approve-button"
                className="min-h-[44px]"
              >
                Confirm Approve
              </Button>
            </DialogFooter>
          </>
        )}
      </Dialog>

      {/* Cancel reason */}
      <Dialog open={dialog === 'cancel'} onClose={() => setDialog('none')} maxWidth="md">
        {run && (
          <>
            <DialogHeader>
              <DialogTitle>Cancel remediation run</DialogTitle>
              <DialogDescription>
                Pending hosts are marked Cancelled; running hosts receive a process-tree kill
                (CANCEL_COMMAND) on their node.
              </DialogDescription>
            </DialogHeader>
            <DialogBody className="space-y-3">
              {actionError && (
                <div role="alert" data-testid="cancel-dialog-error" className="rounded-lg border border-rose-800/60 bg-rose-950/50 px-3 py-2 text-xs text-rose-200">
                  {actionError}
                </div>
              )}
              <div className="space-y-1.5">
                <label htmlFor="cancel-reason" className="text-xs font-medium text-zinc-400">
                  Cancel reason (optional)
                </label>
                <Input
                  id="cancel-reason"
                  value={cancelReason}
                  onChange={(e) => setCancelReason(e.target.value)}
                  placeholder="e.g. maintenance window closed"
                  data-testid="cancel-reason-input"
                />
              </div>
            </DialogBody>
            <DialogFooter>
              <Button variant="outline" onClick={() => setDialog('none')} className="min-h-[44px]">Back</Button>
              <Button
                variant="destructive"
                onClick={() => {
                  setActionError(null)
                  cancelMutation.mutate({ runId: run.id, reason: cancelReason.trim() || undefined })
                }}
                isLoading={cancelMutation.isPending}
                data-testid="confirm-cancel-button"
                className="min-h-[44px]"
              >
                Confirm Cancel
              </Button>
            </DialogFooter>
          </>
        )}
      </Dialog>

      {/* Retry confirmation */}
      <Dialog open={dialog === 'retry'} onClose={() => setDialog('none')} maxWidth="md">
        <DialogHeader>
          <DialogTitle>Stage retry run</DialogTitle>
          <DialogDescription>
            A new PendingApproval child run targeting only the failed / timed-out / offline /
            auth-failed hosts. It requires fresh human approval.
          </DialogDescription>
        </DialogHeader>
        <DialogBody className="space-y-2 text-xs">
          {actionError && (
            <div role="alert" data-testid="retry-dialog-error" className="rounded-lg border border-rose-800/60 bg-rose-950/50 px-3 py-2 text-rose-200">
              {actionError}
            </div>
          )}
          <ul className="space-y-1">
            {retryableHosts.map((host) => (
              <li key={host.id} className="flex items-center gap-2 text-zinc-300">
                <Server className="h-3.5 w-3.5 text-zinc-500" />
                {host.hostnameSnapshot}
                <HostStatusBadge status={host.status} />
              </li>
            ))}
          </ul>
        </DialogBody>
        <DialogFooter>
          <Button variant="outline" onClick={() => setDialog('none')} className="min-h-[44px]">Back</Button>
          <Button
            onClick={() => {
              setActionError(null)
              retryMutation.mutate(runId!)
            }}
            isLoading={retryMutation.isPending}
            data-testid="confirm-retry-button"
            className="min-h-[44px]"
          >
            Stage Retry Run
          </Button>
        </DialogFooter>
      </Dialog>
    </>
  )
}

// ---------------------------------------------------------------------------
// Per-host execution card (preview tabs + archive download)
// ---------------------------------------------------------------------------

function HostExecutionCard({ host, runId }: { host: ScriptRunHostDto; runId: string }) {
  const [expanded, setExpanded] = useState(false)
  const [tab, setTab] = useState<'stdout' | 'stderr'>('stdout')
  const [fullLogOpen, setFullLogOpen] = useState(false)
  const [fullLog, setFullLog] = useState<{
    status: 'loading' | 'ready' | 'error'
    text?: string
    error?: string
  } | null>(null)
  const [downloading, setDownloading] = useState(false)
  const [downloadError, setDownloadError] = useState<string | null>(null)

  const preview = tab === 'stdout' ? host.stdout : host.stderr
  const truncated = tab === 'stdout' ? host.stdoutTruncated : host.stderrTruncated
  const totalBytes = tab === 'stdout' ? host.stdoutTotalBytes : host.stderrTotalBytes

  // Per-stream archive availability: the CURRENT tab's archive key is the
  // source of truth. A sibling stream's archive failure (LogArchiveStatus
  // 'Failed') must never hide a validly archived stream — the backend serves
  // per-stream by key regardless of the aggregate status.
  const streamArchiveKey = tab === 'stdout' ? host.stdoutArchiveKey : host.stderrArchiveKey
  const archiveAvailable = Boolean(streamArchiveKey)

  // Stream/tab switched while the full-log viewer is open: drop the stale view.
  useEffect(() => {
    setFullLogOpen(false)
    setFullLog(null)
  }, [tab])

  // Full logs are fetched through the authenticated API client — a plain
  // <a href> navigation carries no auth headers and 401s when auth is enabled.
  const handleViewFullLog = async () => {
    setFullLogOpen(true)
    setFullLog({ status: 'loading' })
    try {
      const text = await fetchScriptHostFullLog(runId, host.hostId, tab)
      setFullLog({ status: 'ready', text })
    } catch (err) {
      setFullLog({ status: 'error', error: errorBannerMessage(err) })
    }
  }

  const handleDownloadFullLog = async () => {
    setDownloading(true)
    setDownloadError(null)
    try {
      await downloadScriptHostFullLog(
        runId,
        host.hostId,
        tab,
        `${host.hostnameSnapshot}-${tab}.log.gz`
      )
    } catch (err) {
      setDownloadError(errorBannerMessage(err))
    } finally {
      setDownloading(false)
    }
  }

  return (
    <div
        className="rounded-lg border border-zinc-800 bg-zinc-900/40"
        data-testid={`host-card-${host.hostId}`}
      >
      <button
        type="button"
        onClick={() => setExpanded((v) => !v)}
        aria-expanded={expanded}
        data-testid={`host-row-${host.hostId}`}
        className="w-full flex items-center justify-between gap-2 px-3 py-2.5 text-left cursor-pointer min-h-[44px] hover:bg-zinc-800/30 transition-colors rounded-lg"
      >
        <div className="flex items-center gap-2 flex-wrap min-w-0">
          <span className="text-xs font-medium text-zinc-100 truncate">{host.hostnameSnapshot}</span>
          {host.isCanary && (
            <Badge variant="purple" className="text-[9px] px-1.5 py-0">CANARY</Badge>
          )}
          <HostStatusBadge status={host.status} />
          {host.exitCode !== null && (
            <span className="text-[10px] font-mono text-zinc-500">exit {host.exitCode}</span>
          )}
          {host.durationMs !== null && (
            <span className="text-[10px] font-mono text-zinc-500">{(host.durationMs / 1000).toFixed(1)}s</span>
          )}
          {host.postScanTriggered && (
            <Badge variant="info" className="text-[9px] px-1.5 py-0">post-scan</Badge>
          )}
        </div>
        <Eye className={`h-3.5 w-3.5 text-zinc-500 transition-transform ${expanded ? 'rotate-180' : ''}`} />
      </button>

      {expanded && (
        <div className="px-3 pb-3 space-y-2 border-t border-zinc-800/60 pt-2">
          {host.errorMessage && (
            <p className="text-[11px] text-rose-300/90 flex items-start gap-1.5">
              <XCircle className="h-3.5 w-3.5 shrink-0 mt-0.5" />
              {host.errorMessage}
            </p>
          )}

          {host.status === 'AuthFailed' && (
            <p className="text-[10px] text-amber-300/80">
              Inspect host auth health (get_host_auth_health) and rotate the per-host token if
              revoked or mismatched.
            </p>
          )}

          {host.logArchiveError && !streamArchiveKey && (
            <p className="text-[10px] text-rose-300/80" data-testid="archive-error">
              Log archive issue for this stream: {host.logArchiveError}
            </p>
          )}

          {/* Preview tabs */}
          <div className="flex items-center gap-1" role="tablist" aria-label="Output stream">
            {(['stdout', 'stderr'] as const).map((streamTab) => (
              <button
                key={streamTab}
                type="button"
                role="tab"
                aria-selected={tab === streamTab}
                onClick={() => setTab(streamTab)}
                className={`px-2.5 py-1 text-[10px] font-mono rounded-md border transition-colors min-h-[32px] cursor-pointer ${
                  tab === streamTab
                    ? 'border-sky-700/60 bg-sky-950/40 text-sky-300'
                    : 'border-zinc-800 text-zinc-500 hover:text-zinc-300'
                }`}
              >
                {streamTab}
              </button>
            ))}
            <span className="ml-auto text-[10px] font-mono text-zinc-500" data-testid="total-bytes-badge">
              {formatBytes(totalBytes)}
            </span>
          </div>

          {truncated && (
            <p className="text-[10px] text-amber-300/80" data-testid="truncation-banner">
              Preview truncated ({formatBytes(totalBytes)} total) — download the full log archive
              for complete output.
            </p>
          )}

          <pre
            className="max-h-48 overflow-auto rounded-md border border-zinc-800 bg-zinc-950/80 px-2.5 py-2 text-[10px] leading-relaxed font-mono text-zinc-300 whitespace-pre-wrap"
            data-testid={`host-preview-${host.hostId}-${tab}`}
          >
            {preview ?? '(no output captured)'}
          </pre>

          {archiveAvailable && (
            <div className="space-y-2">
              <div className="flex items-center gap-2 flex-wrap">
                <button
                  type="button"
                  onClick={handleViewFullLog}
                  className="inline-flex items-center gap-1.5 rounded-lg border border-zinc-800 bg-zinc-900/60 px-2.5 py-1.5 text-[10px] text-zinc-300 hover:bg-zinc-800/60 transition-colors min-h-[44px] sm:min-h-0 cursor-pointer"
                  data-testid={`view-full-log-${host.hostId}`}
                >
                  <Eye className="h-3 w-3" /> View Full Log
                </button>
                <button
                  type="button"
                  onClick={handleDownloadFullLog}
                  disabled={downloading}
                  className="inline-flex items-center gap-1.5 rounded-lg border border-zinc-800 bg-zinc-900/60 px-2.5 py-1.5 text-[10px] text-zinc-300 hover:bg-zinc-800/60 transition-colors min-h-[44px] sm:min-h-0 cursor-pointer disabled:opacity-50"
                  data-testid={`download-log-${host.hostId}`}
                >
                  <Download className="h-3 w-3" /> {downloading ? 'Downloading…' : 'Download .log.gz'}
                </button>
              </div>
              {downloadError && (
                <p
                  role="alert"
                  data-testid={`download-error-${host.hostId}`}
                  className="text-[10px] text-rose-300/90"
                >
                  {downloadError}
                </p>
              )}
            </div>
          )}
        </div>
      )}

      {/* Full-log viewer (authenticated fetch, not a raw navigation) */}
      <Dialog open={fullLogOpen} onClose={() => setFullLogOpen(false)} maxWidth="2xl">
        <DialogHeader>
          <DialogTitle className="flex items-center gap-2">
            Full log — {host.hostnameSnapshot} ({tab})
          </DialogTitle>
          <DialogDescription>
            Decompressed archive streamed through the authenticated API ({formatBytes(totalBytes)} total).
          </DialogDescription>
        </DialogHeader>
        <DialogBody>
          {fullLog?.status === 'loading' && (
            <div className="flex items-center justify-center py-16 text-zinc-400 text-xs gap-2" data-testid="full-log-loading">
              <div className="h-4 w-4 border-2 border-sky-500 border-t-transparent rounded-full animate-spin" />
              Loading full log…
            </div>
          )}
          {fullLog?.status === 'error' && (
            <div
              role="alert"
              data-testid="full-log-error"
              className="flex items-start gap-2 rounded-lg border border-rose-800/60 bg-rose-950/50 px-3 py-2 text-xs text-rose-200"
            >
              <AlertTriangle className="h-4 w-4 shrink-0 mt-0.5" />
              <span>{fullLog.error}</span>
            </div>
          )}
          {fullLog?.status === 'ready' && (
            <pre
              className="max-h-[60vh] overflow-auto rounded-lg border border-zinc-800 bg-zinc-950/80 px-3 py-2 text-[11px] leading-relaxed font-mono text-zinc-200 whitespace-pre-wrap"
              data-testid="full-log-content"
            >
              {fullLog.text}
            </pre>
          )}
        </DialogBody>
        <DialogFooter>
          <Button variant="outline" onClick={() => setFullLogOpen(false)} className="min-h-[44px]">
            Close
          </Button>
        </DialogFooter>
      </Dialog>
    </div>
  )
}

// ---------------------------------------------------------------------------
// Main panel
// ---------------------------------------------------------------------------

export interface RemediationsPanelProps {
  /** Deep-link: auto-open the detail sheet for this run id. */
  initialRunId?: string | null
  onInitialRunHandled?: () => void
}

export function RemediationsPanel({ initialRunId, onInitialRunHandled }: RemediationsPanelProps) {
  const isMobile = useIsMobile()
  const [statusFilter, setStatusFilter] = useState<ScriptRunStatus | ''>('')
  const [osFilter, setOsFilter] = useState<ScriptOsType | ''>('')
  const [search, setSearch] = useState('')
  const [selectedRunId, setSelectedRunId] = useState<string | null>(initialRunId ?? null)
  const [stageOpen, setStageOpen] = useState(false)
  const handledInitialRun = useRef<string | null>(null)

  // Deep-link auto-open (keyed on the id, handled once).
  useEffect(() => {
    if (initialRunId && handledInitialRun.current !== initialRunId) {
      handledInitialRun.current = initialRunId
      setSelectedRunId(initialRunId)
      onInitialRunHandled?.()
    }
  }, [initialRunId, onInitialRunHandled])

  const { data, isLoading, error, refetch, isFetching } = useScriptRuns({
    status: statusFilter || undefined,
    osType: osFilter || undefined,
  })

  const filteredItems = useMemo(() => {
    const items = data?.items ?? []
    const term = search.trim().toLowerCase()
    if (!term) return items
    return items.filter(
      (item) =>
        item.title.toLowerCase().includes(term) ||
        item.scriptSha256.toLowerCase().includes(term) ||
        item.createdBy.toLowerCase().includes(term) ||
        item.linkedCveIds.some((cve) => cve.toLowerCase().includes(term))
    )
  }, [data?.items, search])

  const metrics = useMemo(() => {
    const items = data?.items ?? []
    const dayAgo = Date.now() - 24 * 3600 * 1000
    return {
      pending: data?.pendingApprovalCount ?? 0,
      running: items.filter((i) => i.status === 'Running' || i.status === 'Approved').length,
      completedWithErrors: items.filter((i) => i.status === 'CompletedWithErrors').length,
      failed24h: items.filter(
        (i) => i.status === 'Failed' && i.completedAt && new Date(i.completedAt).getTime() >= dayAgo
      ).length,
    }
  }, [data])

  return (
    <div className="space-y-4" data-testid="remediations-panel">
      <MetricStrip
        items={[
          {
            id: 'pending-approvals',
            label: 'Pending Approval',
            value: metrics.pending,
            icon: ClipboardList,
            iconColor: metrics.pending > 0 ? 'text-amber-400' : 'text-zinc-400',
            badge: metrics.pending > 0 ? 'Needs review' : undefined,
            badgeVariant: 'warning',
            badgeDot: metrics.pending > 0,
            subtext: 'Staged runs awaiting human approval',
          },
          {
            id: 'running',
            label: 'Running',
            value: metrics.running,
            icon: Play,
            iconColor: 'text-sky-400',
            subtext: 'Approved or actively executing',
          },
          {
            id: 'completed-with-errors',
            label: 'Completed w/ Errors',
            value: metrics.completedWithErrors,
            icon: ShieldAlert,
            iconColor: 'text-amber-400',
            subtext: 'Mixed host outcomes in recent runs',
          },
          {
            id: 'failed-24h',
            label: 'Failed (24h)',
            value: metrics.failed24h,
            icon: XCircle,
            iconColor: 'text-rose-400',
            subtext: 'Runs that failed in the last 24 hours',
          },
        ]}
      />

      <TableToolbar>
        <TableToolbarGroup className="flex-1 flex-wrap">
          <TableToolbarSearch
            placeholder="Search title, SHA-256, CVE, creator..."
            value={search}
            onChange={setSearch}
          />
          <div className="w-44">
            <Select
              value={statusFilter}
              onChange={(e) => setStatusFilter(e.target.value as ScriptRunStatus | '')}
              aria-label="Filter by run status"
              data-testid="remediation-status-filter"
              className="bg-zinc-950/80 h-9 text-xs"
            >
              <option value="">All Statuses</option>
              {SCRIPT_RUN_STATUSES.map((status) => (
                <option key={status} value={status}>{status}</option>
              ))}
            </Select>
          </div>
          <div className="w-32">
            <Select
              value={osFilter}
              onChange={(e) => setOsFilter(e.target.value as ScriptOsType | '')}
              aria-label="Filter by OS type"
              className="bg-zinc-950/80 h-9 text-xs"
            >
              <option value="">All OS</option>
              <option value="linux">Linux</option>
              <option value="windows">Windows</option>
            </Select>
          </div>
        </TableToolbarGroup>
        <TableToolbarActions>
          <Button
            variant="outline"
            size="sm"
            onClick={() => refetch()}
            className="min-h-[44px]"
            data-testid="remediation-refresh"
          >
            {isFetching ? 'Refreshing…' : 'Refresh'}
          </Button>
          <RoleGate requiredRole="Operator">
            <Button size="sm" onClick={() => setStageOpen(true)} data-testid="stage-script-button" className="min-h-[44px]">
              <Plus className="h-3.5 w-3.5" /> Stage Script
            </Button>
          </RoleGate>
        </TableToolbarActions>
      </TableToolbar>

      {error && (
        <div
          role="alert"
          data-testid="remediations-list-error"
          className="flex items-start gap-2 rounded-lg border border-rose-800/60 bg-rose-950/50 px-3 py-2 text-xs text-rose-200"
        >
          <AlertTriangle className="h-4 w-4 shrink-0 mt-0.5" />
          <span>{errorBannerMessage(error)}</span>
        </div>
      )}

      {isLoading && !data ? (
        <div className="flex items-center justify-center py-16 text-zinc-400 text-xs gap-2">
          <div className="h-4 w-4 border-2 border-sky-500 border-t-transparent rounded-full animate-spin" />
          Loading remediation runs…
        </div>
      ) : filteredItems.length === 0 ? (
        <div className="rounded-xl border border-zinc-800/80 bg-zinc-900/40 px-4 py-12 text-center">
          <ClipboardList className="h-8 w-8 text-zinc-600 mx-auto mb-3" />
          <p className="text-sm text-zinc-400">No remediation runs yet</p>
          <p className="text-xs text-zinc-500 mt-1">
            Stage a script run (or have an AI agent stage one via MCP) and it will appear here
            awaiting approval.
          </p>
        </div>
      ) : isMobile ? (
        /* Mobile card list (<768px) */
        <div className="space-y-2" data-testid="remediations-cards">
          {filteredItems.map((item) => (
            <RunCard key={item.id} item={item} onOpen={() => setSelectedRunId(item.id)} />
          ))}
        </div>
      ) : (
        /* Desktop table (>=768px) */
        <div className="rounded-xl border border-zinc-800/80 overflow-hidden">
          <Table data-testid="remediations-table">
            <TableHeader>
              <TableRow>
                <TableHead>Title</TableHead>
                <TableHead>Status</TableHead>
                <TableHead>OS / Shell</TableHead>
                <TableHead className="text-right">Hosts</TableHead>
                <TableHead>SHA-256</TableHead>
                <TableHead>Creator</TableHead>
                <TableHead>Created</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {filteredItems.map((item) => (
                <TableRow
                  key={item.id}
                  data-testid={`remediation-row-${item.id}`}
                  className="cursor-pointer"
                  onClick={() => setSelectedRunId(item.id)}
                >
                  <TableCell className="font-medium text-zinc-100">
                    <span className="flex items-center gap-1.5 flex-wrap">
                      {item.title}
                      {item.runElevated && (
                        <Badge variant="destructive" className="text-[9px] px-1.5 py-0">ELEVATED</Badge>
                      )}
                      {item.createdBy === 'AI Agent via MCP' && (
                        <Badge variant="purple" className="text-[9px] px-1.5 py-0">MCP</Badge>
                      )}
                    </span>
                  </TableCell>
                  <TableCell><StatusBadge status={item.status} /></TableCell>
                  <TableCell className="text-xs font-mono text-zinc-400">{item.osType}/{item.shell}</TableCell>
                  <TableCell className="text-right text-xs font-mono text-zinc-300">
                    <span data-testid={`host-counts-${item.id}`}>
                      {item.succeededHosts}/{item.totalHosts} ok
                      {item.failedHosts > 0 && <span className="text-rose-400"> · {item.failedHosts} failed</span>}
                      {item.offlineHosts > 0 && <span className="text-amber-400"> · {item.offlineHosts} offline</span>}
                      {item.authFailedHosts > 0 && <span className="text-rose-400"> · {item.authFailedHosts} auth</span>}
                    </span>
                  </TableCell>
                  <TableCell className="text-[10px] font-mono text-zinc-500">{item.scriptSha256.slice(0, 12)}…</TableCell>
                  <TableCell className="text-xs text-zinc-400">{item.createdBy}</TableCell>
                  <TableCell className="text-xs text-zinc-500 whitespace-nowrap">{formatRelativeTime(item.createdAt)}</TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </div>
      )}

      <RunDetailSheet
        runId={selectedRunId}
        onClose={() => setSelectedRunId(null)}
        onOpenRun={(id) => setSelectedRunId(id)}
      />

      <StageScriptDialog
        open={stageOpen}
        onClose={() => setStageOpen(false)}
        onStaged={(runId) => setSelectedRunId(runId)}
      />
    </div>
  )
}

function RunCard({ item, onOpen }: { item: ScriptRunSummaryDto; onOpen: () => void }) {
  return (
    <button
      type="button"
      onClick={onOpen}
      data-testid={`remediation-card-${item.id}`}
      className="w-full text-left rounded-xl border border-zinc-800/80 bg-zinc-900/40 px-3.5 py-3 space-y-2 cursor-pointer hover:bg-zinc-800/40 transition-colors min-h-[44px]"
    >
      <div className="flex items-center justify-between gap-2">
        <span className="text-xs font-medium text-zinc-100 truncate">{item.title}</span>
        <StatusBadge status={item.status} />
      </div>
      <div className="flex items-center gap-2 flex-wrap text-[10px] font-mono text-zinc-500">
        <span>{item.osType}/{item.shell}</span>
        <span data-testid={`card-host-counts-${item.id}`}>
          {item.succeededHosts}/{item.totalHosts} ok
        </span>
        <span>{item.scriptSha256.slice(0, 10)}…</span>
        {item.runElevated && <Badge variant="destructive" className="text-[9px] px-1.5 py-0">ELEVATED</Badge>}
        {item.createdBy === 'AI Agent via MCP' && (
          <Badge variant="purple" className="text-[9px] px-1.5 py-0">MCP</Badge>
        )}
      </div>
      <div className="text-[10px] text-zinc-500">
        {formatRelativeTime(item.createdAt)} · {item.createdBy}
      </div>
    </button>
  )
}