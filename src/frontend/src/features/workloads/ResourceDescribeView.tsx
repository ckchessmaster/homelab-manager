import { useState, useMemo } from 'react'
import {
  AlertCircle,
  AlertTriangle,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  Clock,
  Copy,
  Check,
  FileCode2,
  Info,
  Layers,
  Loader2,
  Lock,
  RefreshCw,
  Search,
  Tag,
  Terminal,
} from 'lucide-react'
import { Badge } from '../../components/ui/badge'
import { Button } from '../../components/ui/button'
import { Input } from '../../components/ui/input'
import type {
  ContainerState,
  ResourceDescribeResult,
  ResourceInspectTarget,
} from '../../api/workloads'

interface ResourceDescribeViewProps {
  data?: ResourceDescribeResult
  isLoading: boolean
  isError: boolean
  error?: unknown
  onRefresh?: () => void
  onNavigateTarget?: (target: ResourceInspectTarget) => void
  defaultSubTab?: 'overview' | 'events' | 'yaml'
}

function formatAge(timestamp?: string | null): string {
  if (!timestamp) return '-'
  const date = new Date(timestamp)
  if (Number.isNaN(date.getTime())) return '-'
  const diffMs = Math.max(0, Date.now() - date.getTime())
  const mins = Math.floor(diffMs / 60000)
  if (mins < 1) return 'just now'
  if (mins < 60) return `${mins}m`
  const hrs = Math.floor(mins / 60)
  if (hrs < 24) return `${hrs}h`
  const days = Math.floor(hrs / 24)
  return `${days}d`
}

export function getPodStatusBadgeClass(status?: string | null, isReady?: boolean): string {
  const s = (status || '').toLowerCase()
  if (
    s.includes('backoff') ||
    s.includes('err') ||
    s.includes('oomkilled') ||
    s === 'failed' ||
    s === 'unschedulable' ||
    s === 'evicted'
  ) {
    return 'bg-rose-500/15 text-rose-400 border-rose-500/30'
  }
  if (
    s === 'terminating' ||
    s === 'pending' ||
    s.includes('creating') ||
    s.includes('init') ||
    s.includes('waiting')
  ) {
    return 'bg-amber-500/15 text-amber-400 border-amber-500/30'
  }
  if (isReady || s === 'running' || s === 'completed' || s === 'succeeded') {
    return 'bg-emerald-500/15 text-emerald-400 border-emerald-500/30'
  }
  return 'bg-zinc-800 text-zinc-300 border-zinc-700'
}

function getSeverityBadgeClass(severity?: string): string {
  switch (severity) {
    case 'Healthy':
      return 'bg-emerald-500/15 text-emerald-400 border-emerald-500/30'
    case 'Error':
      return 'bg-rose-500/15 text-rose-400 border-rose-500/30'
    default:
      return 'bg-amber-500/15 text-amber-400 border-amber-500/30'
  }
}

function ContainerStateCard({ c }: { c: ContainerState }) {
  const isHealthy = c.state === 'Running' && c.ready
  const isError =
    c.state === 'Waiting' &&
    Boolean(
      c.reason &&
        (c.reason.includes('BackOff') ||
          c.reason.includes('Err') ||
          c.reason.includes('Error'))
    )
  const isTerminatedError = c.state === 'Terminated' && (c.exitCode ?? 0) !== 0

  const stateLabel = c.reason ? `${c.state}: ${c.reason}` : c.state
  const badgeClass =
    isError || isTerminatedError
      ? 'bg-rose-500/15 text-rose-400 border-rose-500/30'
      : isHealthy
        ? 'bg-emerald-500/15 text-emerald-400 border-emerald-500/30'
        : 'bg-amber-500/15 text-amber-400 border-amber-500/30'

  return (
    <div className="rounded-lg border border-zinc-800 bg-zinc-950/60 p-3 space-y-2">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex items-center gap-2 min-w-0">
          <Terminal className="h-3.5 w-3.5 text-sky-400 shrink-0" />
          <span className="text-xs font-semibold text-zinc-100 truncate">{c.name}</span>
          {c.isInitContainer && (
            <Badge className="text-[10px] bg-zinc-800 text-zinc-300 border-zinc-700">Init</Badge>
          )}
        </div>
        <div className="flex items-center gap-1.5">
          {c.restartCount > 0 && (
            <Badge className="text-[10px] bg-amber-500/10 text-amber-400 border-amber-500/30">
              {c.restartCount} restart{c.restartCount === 1 ? '' : 's'}
            </Badge>
          )}
          <Badge className={`text-[10px] ${badgeClass}`}>{stateLabel}</Badge>
        </div>
      </div>

      {c.image && (
        <div className="text-[11px] font-mono text-zinc-400 truncate" title={c.image}>
          {c.image}
        </div>
      )}

      {c.message && (
        <div className="rounded border border-amber-500/25 bg-amber-500/10 px-2.5 py-1.5 text-xs text-amber-200 break-words">
          {c.message}
        </div>
      )}

      {(c.lastStateReason || c.lastExitCode !== null && c.lastExitCode !== undefined) && (
        <div className="rounded border border-rose-500/25 bg-rose-500/10 px-2.5 py-1.5 text-[11px] text-rose-200 space-y-0.5">
          <div className="font-medium">
            Last Terminated: {c.lastStateReason || 'Terminated'}
            {c.lastExitCode !== null && c.lastExitCode !== undefined ? ` (exit code ${c.lastExitCode})` : ''}
            {c.lastFinishedAt ? ` · ${formatAge(c.lastFinishedAt)} ago` : ''}
          </div>
          {c.lastStateMessage && <div className="text-rose-300/90 break-words">{c.lastStateMessage}</div>}
        </div>
      )}
    </div>
  )
}

export function ResourceDescribeView({
  data,
  isLoading,
  isError,
  error,
  onRefresh,
  onNavigateTarget,
  defaultSubTab = 'overview',
}: ResourceDescribeViewProps) {
  const [subTab, setSubTab] = useState<'overview' | 'events' | 'yaml'>(defaultSubTab)
  const [eventFilter, setEventFilter] = useState<'all' | 'Warning' | 'Normal'>('all')
  const [eventSearch, setEventSearch] = useState('')
  const [yamlFilter, setYamlFilter] = useState('')
  const [copiedYaml, setCopiedYaml] = useState(false)
  const [copiedKey, setCopiedKey] = useState<string | null>(null)
  const [showLabels, setShowLabels] = useState(false)
  const [showAnnotations, setShowAnnotations] = useState(false)

  const warningCount = useMemo(
    () => (data?.events || []).filter((e) => e.type === 'Warning').length,
    [data?.events]
  )

  const sortedConditions = useMemo(() => {
    const conds = data?.conditions || []
    return [...conds].sort((a, b) => {
      const aBad = a.status !== 'True' ? 0 : 1
      const bBad = b.status !== 'True' ? 0 : 1
      return aBad - bBad
    })
  }, [data?.conditions])

  const filteredEvents = useMemo(() => {
    const list = data?.events || []
    return list.filter((ev) => {
      if (eventFilter !== 'all' && ev.type !== eventFilter) return false
      if (!eventSearch.trim()) return true
      const q = eventSearch.toLowerCase()
      return (
        ev.reason.toLowerCase().includes(q) ||
        ev.message.toLowerCase().includes(q) ||
        ev.involvedObjectName.toLowerCase().includes(q) ||
        ev.involvedObjectKind.toLowerCase().includes(q)
      )
    })
  }, [data?.events, eventFilter, eventSearch])

  const filteredYaml = useMemo(() => {
    if (!data?.liveYaml) return ''
    if (!yamlFilter.trim()) return data.liveYaml
    const q = yamlFilter.toLowerCase()
    return data.liveYaml
      .split('\n')
      .filter((line) => line.toLowerCase().includes(q))
      .join('\n')
  }, [data?.liveYaml, yamlFilter])

  const handleCopyYaml = async () => {
    if (!data?.liveYaml) return
    await navigator.clipboard.writeText(data.liveYaml)
    setCopiedYaml(true)
    setTimeout(() => setCopiedYaml(false), 1800)
  }

  const handleCopyValue = async (key: string, value: string) => {
    await navigator.clipboard.writeText(value)
    setCopiedKey(key)
    setTimeout(() => setCopiedKey(null), 1500)
  }

  if (isLoading && !data) {
    return (
      <div className="flex flex-col items-center justify-center py-16 text-zinc-400 gap-3">
        <Loader2 className="h-6 w-6 animate-spin text-sky-500" />
        <span className="text-sm">Inspecting live Kubernetes resource...</span>
      </div>
    )
  }

  if (isError && !data) {
    return (
      <div className="rounded-lg border border-rose-500/30 bg-rose-500/10 p-4 text-sm text-rose-200 space-y-2">
        <div className="flex items-center gap-2 font-medium text-rose-300">
          <AlertCircle className="h-4 w-4 shrink-0" />
          Failed to inspect resource
        </div>
        <p className="text-xs text-rose-300/90">
          {error instanceof Error ? error.message : 'Unable to fetch resource details from cluster.'}
        </p>
        {onRefresh && (
          <Button size="sm" variant="outline" onClick={onRefresh} className="mt-1">
            <RefreshCw className="h-3.5 w-3.5 mr-1.5" />
            Retry
          </Button>
        )}
      </div>
    )
  }

  if (!data) {
    return (
      <div className="py-12 text-center text-sm text-zinc-400">
        Select a resource to inspect its live state and events.
      </div>
    )
  }

  const labelEntries = Object.entries(data.labels || {})
  const annotationEntries = Object.entries(data.annotations || {})

  return (
    <div className="flex flex-col h-full min-h-0">
      {/* Sub-navigation */}
      <div className="flex items-center justify-between gap-2 border-b border-zinc-800 pb-3 mb-4 shrink-0 overflow-x-auto">
        <div className="flex items-center gap-1.5">
          <button
            type="button"
            onClick={() => setSubTab('overview')}
            className={`px-3 py-1.5 rounded-md text-xs font-medium transition-colors whitespace-nowrap min-h-[36px] cursor-pointer ${
              subTab === 'overview'
                ? 'bg-sky-500/15 text-sky-400 border border-sky-500/30'
                : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-800/70'
            }`}
          >
            <Info className="h-3.5 w-3.5 inline mr-1.5" />
            Overview
          </button>
          <button
            type="button"
            onClick={() => setSubTab('events')}
            className={`px-3 py-1.5 rounded-md text-xs font-medium transition-colors whitespace-nowrap min-h-[36px] cursor-pointer flex items-center gap-1.5 ${
              subTab === 'events'
                ? 'bg-sky-500/15 text-sky-400 border border-sky-500/30'
                : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-800/70'
            }`}
          >
            <Clock className="h-3.5 w-3.5" />
            Events ({data.events.length})
            {warningCount > 0 && (
              <span className="px-1.5 py-0.5 rounded-full text-[10px] bg-amber-500/20 text-amber-300 border border-amber-500/30">
                {warningCount} warn
              </span>
            )}
          </button>
          <button
            type="button"
            onClick={() => setSubTab('yaml')}
            className={`px-3 py-1.5 rounded-md text-xs font-medium transition-colors whitespace-nowrap min-h-[36px] cursor-pointer ${
              subTab === 'yaml'
                ? 'bg-sky-500/15 text-sky-400 border border-sky-500/30'
                : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-800/70'
            }`}
          >
            <FileCode2 className="h-3.5 w-3.5 inline mr-1.5" />
            Live YAML
          </button>
        </div>

        {onRefresh && (
          <Button
            size="sm"
            variant="ghost"
            onClick={onRefresh}
            className="text-zinc-400 hover:text-zinc-100 shrink-0"
            title="Refresh live state"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${isLoading ? 'animate-spin' : ''}`} />
          </Button>
        )}
      </div>

      {/* Content */}
      <div className="flex-1 overflow-y-auto space-y-4 pr-1">
        {subTab === 'overview' && (
          <>
            {/* Status Banner */}
            <div className="rounded-lg border border-zinc-800 bg-zinc-950/60 p-3.5 space-y-2.5">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <div className="flex items-center gap-2">
                  <Badge className={getSeverityBadgeClass(data.statusSeverity)}>
                    {data.statusSeverity === 'Healthy' ? (
                      <CheckCircle2 className="h-3 w-3 mr-1" />
                    ) : data.statusSeverity === 'Error' ? (
                      <AlertCircle className="h-3 w-3 mr-1" />
                    ) : (
                      <AlertTriangle className="h-3 w-3 mr-1" />
                    )}
                    {data.statusSummary || data.statusSeverity}
                  </Badge>
                  <span className="text-xs font-mono text-zinc-400">{data.apiVersion}</span>
                </div>
                <span className="text-xs text-zinc-400">
                  Age: <span className="text-zinc-200 font-medium">{formatAge(data.creationTimestamp)}</span>
                </span>
              </div>

              <div className="flex flex-wrap gap-x-4 gap-y-1 text-[11px] text-zinc-400">
                {data.uid && (
                  <span>
                    UID: <span className="font-mono text-zinc-300">{data.uid}</span>
                  </span>
                )}
                {data.ownerReferences.length > 0 && (
                  <span className="flex items-center gap-1 flex-wrap">
                    Controlled by:
                    {data.ownerReferences.map((o) =>
                      onNavigateTarget ? (
                        <button
                          key={`${o.kind}-${o.name}`}
                          type="button"
                          onClick={() =>
                            onNavigateTarget({
                              clusterId: data.clusterId,
                              kind: o.kind,
                              name: o.name,
                              namespaceName: data.namespace,
                            })
                          }
                          className="text-sky-400 hover:underline font-mono cursor-pointer"
                        >
                          {o.kind}/{o.name}
                        </button>
                      ) : (
                        <span key={`${o.kind}-${o.name}`} className="font-mono text-zinc-200">
                          {o.kind}/{o.name}
                        </span>
                      )
                    )}
                  </span>
                )}
              </div>
            </div>

            {/* Init Containers & Containers (Pod) */}
            {(data.initContainerStatuses?.length || data.containerStatuses?.length) ? (
              <div className="space-y-2.5">
                <h3 className="text-xs font-semibold uppercase tracking-wider text-zinc-400">
                  Containers
                </h3>
                <div className="space-y-2">
                  {(data.initContainerStatuses || []).map((c) => (
                    <ContainerStateCard key={`init-${c.name}`} c={c} />
                  ))}
                  {(data.containerStatuses || []).map((c) => (
                    <ContainerStateCard key={`app-${c.name}`} c={c} />
                  ))}
                </div>
              </div>
            ) : null}

            {/* Conditions */}
            {sortedConditions.length > 0 && (
              <div className="space-y-2">
                <h3 className="text-xs font-semibold uppercase tracking-wider text-zinc-400">
                  Conditions
                </h3>
                <div className="rounded-lg border border-zinc-800 divide-y divide-zinc-800/80 bg-zinc-950/40">
                  {sortedConditions.map((cond, idx) => {
                    const isTrue = cond.status === 'True'
                    return (
                      <div key={`${cond.type}-${idx}`} className="p-2.5 space-y-1">
                        <div className="flex items-center justify-between gap-2">
                          <span className="text-xs font-medium text-zinc-200">{cond.type}</span>
                          <div className="flex items-center gap-2">
                            {cond.lastTransitionTime && (
                              <span className="text-[10px] text-zinc-500">
                                {formatAge(cond.lastTransitionTime)} ago
                              </span>
                            )}
                            <Badge
                              className={`text-[10px] ${
                                isTrue
                                  ? 'bg-emerald-500/15 text-emerald-400 border-emerald-500/30'
                                  : 'bg-amber-500/15 text-amber-400 border-amber-500/30'
                              }`}
                            >
                              {cond.status}
                            </Badge>
                          </div>
                        </div>
                        {(cond.reason || cond.message) && (
                          <div className="text-xs text-zinc-400 break-words">
                            {cond.reason && (
                              <span className="font-mono text-zinc-300 mr-1.5">[{cond.reason}]</span>
                            )}
                            {cond.message}
                          </div>
                        )}
                      </div>
                    )
                  })}
                </div>
              </div>
            )}

            {/* Structured Sections */}
            {data.sections.map((section) => (
              <div key={section.title} className="space-y-2">
                <h3 className="text-xs font-semibold uppercase tracking-wider text-zinc-400">
                  {section.title}
                </h3>
                <div className="rounded-lg border border-zinc-800 bg-zinc-950/40 divide-y divide-zinc-800/70">
                  {section.items.map((item, idx) => (
                    <div
                      key={`${item.key}-${idx}`}
                      className="px-3 py-2 flex flex-col sm:flex-row sm:items-start justify-between gap-1 sm:gap-4"
                    >
                      <span className="text-xs text-zinc-400 shrink-0 sm:w-44">{item.key}</span>
                      <div className="flex items-start gap-1.5 min-w-0 flex-1 sm:justify-end">
                        <span className="text-xs font-mono text-zinc-200 break-all sm:text-right">
                          {item.value}
                        </span>
                        {item.value.length > 24 && (
                          <button
                            type="button"
                            onClick={() => handleCopyValue(`${section.title}-${item.key}`, item.value)}
                            className="text-zinc-500 hover:text-zinc-200 shrink-0 p-0.5 cursor-pointer"
                            title="Copy value"
                          >
                            {copiedKey === `${section.title}-${item.key}` ? (
                              <Check className="h-3 w-3 text-emerald-400" />
                            ) : (
                              <Copy className="h-3 w-3" />
                            )}
                          </button>
                        )}
                      </div>
                    </div>
                  ))}
                </div>
              </div>
            ))}

            {/* Related Pods */}
            {data.relatedPods && data.relatedPods.length > 0 && (
              <div className="space-y-2">
                <h3 className="text-xs font-semibold uppercase tracking-wider text-zinc-400 flex items-center gap-1.5">
                  <Layers className="h-3.5 w-3.5" />
                  Related Pods ({data.relatedPods.length})
                </h3>
                <div className="rounded-lg border border-zinc-800 bg-zinc-950/40 divide-y divide-zinc-800/70">
                  {data.relatedPods.map((pod) => {
                    const eff = pod.effectiveStatus || pod.phase
                    return (
                      <div
                        key={pod.name}
                        className="px-3 py-2 flex items-center justify-between gap-2"
                      >
                        <div className="min-w-0">
                          {onNavigateTarget ? (
                            <button
                              type="button"
                              onClick={() =>
                                onNavigateTarget({
                                  clusterId: data.clusterId,
                                  kind: 'Pod',
                                  name: pod.name,
                                  namespaceName: pod.namespace,
                                })
                              }
                              className="text-xs font-mono text-sky-400 hover:underline truncate block cursor-pointer"
                            >
                              {pod.name}
                            </button>
                          ) : (
                            <span className="text-xs font-mono text-zinc-200 truncate block">
                              {pod.name}
                            </span>
                          )}
                          {pod.statusMessage && (
                            <span className="text-[11px] text-amber-300/90 truncate block">
                              {pod.statusMessage}
                            </span>
                          )}
                        </div>
                        <Badge className={`text-[10px] shrink-0 ${getPodStatusBadgeClass(eff, pod.isReady)}`}>
                          {eff}
                        </Badge>
                      </div>
                    )
                  })}
                </div>
              </div>
            )}

            {/* Collapsible Labels & Annotations */}
            {labelEntries.length > 0 && (
              <div className="rounded-lg border border-zinc-800 bg-zinc-950/40">
                <button
                  type="button"
                  onClick={() => setShowLabels((v) => !v)}
                  className="w-full px-3 py-2 flex items-center justify-between text-xs font-medium text-zinc-300 hover:bg-zinc-800/50 cursor-pointer"
                >
                  <span className="flex items-center gap-1.5">
                    <Tag className="h-3.5 w-3.5 text-zinc-400" />
                    Labels ({labelEntries.length})
                  </span>
                  {showLabels ? <ChevronDown className="h-4 w-4" /> : <ChevronRight className="h-4 w-4" />}
                </button>
                {showLabels && (
                  <div className="px-3 pb-3 pt-1 flex flex-wrap gap-1.5 border-t border-zinc-800/70">
                    {labelEntries.map(([k, v]) => (
                      <span
                        key={k}
                        className="px-2 py-0.5 rounded bg-zinc-900 border border-zinc-800 text-[11px] font-mono text-zinc-300 break-all"
                      >
                        {k}={v}
                      </span>
                    ))}
                  </div>
                )}
              </div>
            )}

            {annotationEntries.length > 0 && (
              <div className="rounded-lg border border-zinc-800 bg-zinc-950/40">
                <button
                  type="button"
                  onClick={() => setShowAnnotations((v) => !v)}
                  className="w-full px-3 py-2 flex items-center justify-between text-xs font-medium text-zinc-300 hover:bg-zinc-800/50 cursor-pointer"
                >
                  <span className="flex items-center gap-1.5">
                    <Tag className="h-3.5 w-3.5 text-zinc-400" />
                    Annotations ({annotationEntries.length})
                  </span>
                  {showAnnotations ? <ChevronDown className="h-4 w-4" /> : <ChevronRight className="h-4 w-4" />}
                </button>
                {showAnnotations && (
                  <div className="px-3 pb-3 pt-1 space-y-1 border-t border-zinc-800/70">
                    {annotationEntries.map(([k, v]) => (
                      <div key={k} className="text-[11px] font-mono text-zinc-300 break-all">
                        <span className="text-zinc-500">{k}:</span> {v}
                      </div>
                    ))}
                  </div>
                )}
              </div>
            )}
          </>
        )}

        {subTab === 'events' && (
          <div className="space-y-3">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div className="flex items-center gap-1">
                {(['all', 'Warning', 'Normal'] as const).map((f) => (
                  <button
                    key={f}
                    type="button"
                    onClick={() => setEventFilter(f)}
                    className={`px-2.5 py-1 rounded text-xs font-medium cursor-pointer transition-colors ${
                      eventFilter === f
                        ? 'bg-sky-500/15 text-sky-400 border border-sky-500/30'
                        : 'bg-zinc-900 text-zinc-400 border border-zinc-800 hover:text-zinc-200'
                    }`}
                  >
                    {f === 'all' ? 'All' : f}
                  </button>
                ))}
              </div>
              <div className="relative flex-1 min-w-[160px] max-w-xs">
                <Search className="h-3.5 w-3.5 text-zinc-500 absolute left-2.5 top-1/2 -translate-y-1/2" />
                <Input
                  value={eventSearch}
                  onChange={(e) => setEventSearch(e.target.value)}
                  placeholder="Filter events..."
                  className="pl-8 h-8 text-xs bg-zinc-950 border-zinc-800"
                />
              </div>
            </div>

            {filteredEvents.length === 0 ? (
              <div className="rounded-lg border border-zinc-800 bg-zinc-950/40 p-6 text-center text-xs text-zinc-400">
                No matching Kubernetes events found for this resource.
              </div>
            ) : (
              <div className="space-y-2">
                {filteredEvents.map((ev, idx) => (
                  <div
                    key={`${ev.name}-${idx}`}
                    className={`rounded-lg border p-3 space-y-1 ${
                      ev.type === 'Warning'
                        ? 'border-amber-500/30 bg-amber-500/5'
                        : 'border-zinc-800 bg-zinc-950/40'
                    }`}
                  >
                    <div className="flex flex-wrap items-center justify-between gap-2">
                      <div className="flex items-center gap-1.5">
                        <Badge
                          className={`text-[10px] ${
                            ev.type === 'Warning'
                              ? 'bg-amber-500/15 text-amber-400 border-amber-500/30'
                              : 'bg-zinc-800 text-zinc-300 border-zinc-700'
                          }`}
                        >
                          {ev.type}
                        </Badge>
                        <span className="text-xs font-semibold text-zinc-100">{ev.reason}</span>
                        {ev.count && ev.count > 1 && (
                          <span className="text-[10px] font-mono text-zinc-400">×{ev.count}</span>
                        )}
                      </div>
                      <span className="text-[11px] text-zinc-400">{formatAge(ev.lastTimestamp)} ago</span>
                    </div>
                    <p className="text-xs text-zinc-300 break-words">{ev.message}</p>
                    <div className="text-[10px] font-mono text-zinc-500 flex flex-wrap gap-2">
                      <span>
                        {ev.involvedObjectKind}/{ev.involvedObjectName}
                      </span>
                      {ev.sourceComponent && <span>source: {ev.sourceComponent}</span>}
                    </div>
                  </div>
                ))}
              </div>
            )}
          </div>
        )}

        {subTab === 'yaml' && (
          <div className="space-y-2.5">
            {data.secretsMasked && (
              <div className="rounded-lg border border-sky-500/30 bg-sky-500/10 px-3 py-2 flex items-center gap-2 text-xs text-sky-200">
                <Lock className="h-3.5 w-3.5 shrink-0 text-sky-400" />
                Secret data values are masked in this read-only inspector.
              </div>
            )}
            <div className="flex items-center justify-between gap-2">
              <div className="relative flex-1 max-w-xs">
                <Search className="h-3.5 w-3.5 text-zinc-500 absolute left-2.5 top-1/2 -translate-y-1/2" />
                <Input
                  value={yamlFilter}
                  onChange={(e) => setYamlFilter(e.target.value)}
                  placeholder="Filter YAML lines..."
                  className="pl-8 h-8 text-xs bg-zinc-950 border-zinc-800"
                />
              </div>
              <Button size="sm" variant="outline" onClick={handleCopyYaml} className="h-8 text-xs">
                {copiedYaml ? (
                  <>
                    <Check className="h-3.5 w-3.5 mr-1.5 text-emerald-400" />
                    Copied
                  </>
                ) : (
                  <>
                    <Copy className="h-3.5 w-3.5 mr-1.5" />
                    Copy YAML
                  </>
                )}
              </Button>
            </div>
            <pre className="rounded-lg border border-zinc-800 bg-zinc-950 p-3 text-[11px] font-mono text-zinc-200 overflow-x-auto leading-relaxed">
              {filteredYaml || '# Empty YAML'}
            </pre>
          </div>
        )}
      </div>
    </div>
  )
}
