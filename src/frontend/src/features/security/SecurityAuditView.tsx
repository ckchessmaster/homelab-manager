import { useEffect, useMemo, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import {
  ShieldAlert,
  ShieldCheck,
  AlertOctagon,
  Flame,
  TriangleAlert,
  Server,
  Layers,
  Radio,
  Package,
  Radar,
  RefreshCw,
  ChevronLeft,
  ChevronRight,
  SearchX,
  Clock,
  X,
  Globe,
  Wrench,
  Ban,
  FileArchive,
  FingerprintPattern,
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
import { Badge } from '../../components/ui/badge'
import { RoleGate } from '../auth/RoleGate'
import { useIsMobile } from '../../hooks/useMediaQuery'
import { SecuritySeverityBadge } from './SecuritySeverityBadge'
import { VulnerabilityInspectorSheet } from './VulnerabilityInspectorSheet'
import { SuppressionRulesPanel } from './SuppressionRulesPanel'
import { HostSbomStatusPanel } from './HostSbomStatusPanel'
import { AuthentikIdentityPanel } from './AuthentikIdentityPanel'
import { RemediationsPanel } from './RemediationsPanel'
import {
  SECURITY_ASSET_SUMMARIES_QUERY_KEY,
  SECURITY_QUERY_KEY,
  SECURITY_SUMMARY_QUERY_KEY,
  useSecuritySummary,
  useSecurityFindings,
  useSecurityScans,
  useTriggerSecurityScan,
} from './useSecurityAudit'
import {
  SECURITY_SEVERITIES,
  SECURITY_ASSET_TYPES,
  type SecurityAssetType,
  type SecurityFindingDto,
  type SecurityFindingType,
  type SecuritySeverity,
  type FindingStatus,
  type ScanScope,
} from '../../api/security'
import type { NavTab } from '../../components/layout/AppSidebar'

export interface SecurityAuditViewProps {
  /** Switches the top-level nav tab (existing deep-link tab pattern). */
  onNavigateToTab?: (tab: NavTab) => void
  /** Deep-link: initial remediations sub-tab (?securityTab=remediations). */
  initialSecurityTab?: SecurityTab | null
  /** Deep-link: auto-open a remediation run detail sheet (?runId=...). */
  initialRemediationRunId?: string | null
  /** Called once the deep-linked run id has been consumed. */
  onInitialRemediationRunHandled?: () => void
}

const ASSET_TYPE_ICONS: Record<SecurityAssetType, typeof Server> = {
  host: Server,
  workload: Layers,
  helm_release: Package,
  appliance: Radio,
}

const ASSET_TYPE_LABELS: Record<SecurityAssetType, string> = {
  host: 'Host',
  workload: 'Workload',
  helm_release: 'Helm Release',
  appliance: 'Appliance',
}

const STATUS_BADGE_VARIANT: Record<FindingStatus, 'destructive' | 'success' | 'default'> = {
  Open: 'destructive',
  Resolved: 'success',
  Ignored: 'default',
}

export type SecurityTab = 'findings' | 'rules' | 'sboms' | 'remediations' | 'identity'

const SCAN_SCOPES: { value: ScanScope; label: string }[] = [
  { value: 'all', label: 'All' },
  { value: 'hosts', label: 'Hosts' },
  { value: 'kubernetes', label: 'Kubernetes' },
  { value: 'sbom', label: 'SBOMs' },
  { value: 'misconfigs', label: 'Misconfigs' },
  { value: 'appliances', label: 'Appliances' },
]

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

function useDebouncedValue<T>(value: T, delayMs = 350): T {
  const [debounced, setDebounced] = useState(value)
  useEffect(() => {
    const timer = setTimeout(() => setDebounced(value), delayMs)
    return () => clearTimeout(timer)
  }, [value, delayMs])
  return debounced
}

/** Composite risk score pill (0-100) shared by desktop rows and mobile cards. */
function RiskPill({ score }: { score?: number }) {
  if (score === undefined || score === null || score <= 0) return null
  const variant = score >= 70 ? 'destructive' : score >= 40 ? 'warning' : 'info'
  return (
    <Badge variant={variant} className="text-[9px] px-1.5 py-0 font-mono shrink-0" title="Composite exploitability risk score">
      {score}
    </Badge>
  )
}

export function SecurityAuditView({
  onNavigateToTab,
  initialSecurityTab,
  initialRemediationRunId,
  onInitialRemediationRunHandled,
}: SecurityAuditViewProps) {
  // Sub-view tabs (deep-link: ?securityTab=... mounts the tab on first render).
  const [activeTab, setActiveTab] = useState<SecurityTab>(initialSecurityTab ?? 'findings')

  // Consume the deep-linked remediation run id exactly once.
  const [deepLinkRunId, setDeepLinkRunId] = useState<string | null>(initialRemediationRunId ?? null)
  useEffect(() => {
    if (initialRemediationRunId) {
      setDeepLinkRunId(initialRemediationRunId)
      setActiveTab('remediations')
    }
  }, [initialRemediationRunId])

  // Filters
  const [searchTerm, setSearchTerm] = useState('')
  const [assetType, setAssetType] = useState<SecurityAssetType | ''>('')
  const [selectedSeverities, setSelectedSeverities] = useState<SecuritySeverity[]>([])
  const [status, setStatus] = useState<FindingStatus>('Open')
  const [fixAvailable, setFixAvailable] = useState<'' | 'true'>('')
  const [findingType, setFindingType] = useState<SecurityFindingType | ''>('')
  const [kevOnly, setKevOnly] = useState(false)
  const [internetFacingOnly, setInternetFacingOnly] = useState(false)
  const [page, setPage] = useState(1)
  const [pageSize] = useState(25)

  const debouncedSearch = useDebouncedValue(searchTerm)

  // Reset to first page when filters change
  const filterKey = `${debouncedSearch}|${assetType}|${selectedSeverities.join(',')}|${status}|${fixAvailable}|${findingType}|${kevOnly}|${internetFacingOnly}|${pageSize}`
  const [prevFilterKey, setPrevFilterKey] = useState(filterKey)
  if (prevFilterKey !== filterKey) {
    setPrevFilterKey(filterKey)
    if (page !== 1) setPage(1)
  }

  const severityParam = selectedSeverities.length > 0 ? selectedSeverities.join(',') : undefined

  const findingsQuery = useSecurityFindings({
    assetType: assetType || undefined,
    severity: severityParam,
    status,
    search: debouncedSearch || undefined,
    fixAvailable: fixAvailable === 'true' ? true : undefined,
    findingType: findingType || undefined,
    isKev: kevOnly ? true : undefined,
    isInternetFacing: internetFacingOnly ? true : undefined,
    page,
    pageSize,
  })

  const queryClient = useQueryClient()
  const triggerScanMutation = useTriggerSecurityScan()
  const [scanNotice, setScanNotice] = useState<string | null>(null)
  const [scanScope, setScanScope] = useState<ScanScope>('all')

  const summaryQuery = useSecuritySummary({
    refetchInterval: (data) => (data?.lastScan?.status === 'Running' ? 10000 : false),
  })

  const summaryLastScan = summaryQuery.data?.lastScan
  const summaryScanRunning = summaryLastScan?.status === 'Running'

  const scansQuery = useSecurityScans(10, {
    refetchInterval: (data) =>
      summaryScanRunning ||
      triggerScanMutation.isPending ||
      (data ?? []).some((scan) => scan.status === 'Running')
        ? 10000
        : false,
  })

  const scansHasRunning = (scansQuery.data ?? []).some((scan) => scan.status === 'Running')
  const matchingSummaryScan = summaryLastScan
    ? scansQuery.data?.find((scan) => scan.id === summaryLastScan.id)
    : undefined
  const summaryScanKnownFinished =
    summaryScanRunning &&
    matchingSummaryScan !== undefined &&
    matchingSummaryScan.status !== 'Running'

  const wasScanRunningRef = useRef(false)
  useEffect(() => {
    const transitionedToDone = wasScanRunningRef.current && !scansHasRunning
    wasScanRunningRef.current = scansHasRunning

    if (transitionedToDone || summaryScanKnownFinished) {
      void queryClient.invalidateQueries({ queryKey: SECURITY_SUMMARY_QUERY_KEY })
      void queryClient.invalidateQueries({ queryKey: [...SECURITY_QUERY_KEY, 'findings'] })
      void queryClient.invalidateQueries({ queryKey: SECURITY_ASSET_SUMMARIES_QUERY_KEY })
      // Drop per-finding mutation snapshots: a completed scan (new findings, KEV
      // auto-resurface, suppression expiry) supersedes anything cached from an
      // earlier mutation.
      queryClient.removeQueries({ queryKey: [...SECURITY_QUERY_KEY, 'finding'] })
    }
  }, [scansHasRunning, summaryScanKnownFinished, queryClient])

  const isScanRunning =
    (summaryScanRunning && !summaryScanKnownFinished) ||
    triggerScanMutation.isPending ||
    scansHasRunning

  const [inspectedFinding, setInspectedFinding] = useState<SecurityFindingDto | null>(null)
  const isMobile = useIsMobile()

  const summary = summaryQuery.data
  const findings = findingsQuery.data
  const items = findings?.items ?? []
  const totalCount = findings?.totalCount ?? 0
  const totalPages = Math.max(1, Math.ceil(totalCount / pageSize))

  // Keep the open inspector in sync after status/rule mutations. The refreshed
  // findings list is the PRIMARY source (server-fresh — it reflects later scans,
  // rule expiry, KEV auto-resurface, etc.); the per-finding mutation cache is
  // only a fallback for when the finding has dropped out of the current filter.
  // The cache entry is removed when the sheet closes so a stale snapshot can
  // never resurrect on a later reopen.
  useEffect(() => {
    if (!inspectedFinding) return

    const refreshed = items.find((f) => f.id === inspectedFinding.id)
    if (refreshed) {
      if (refreshed !== inspectedFinding) {
        setInspectedFinding(refreshed)
      }
      return
    }

    const cached = queryClient.getQueryData<SecurityFindingDto>([
      ...SECURITY_QUERY_KEY,
      'finding',
      inspectedFinding.id,
    ])
    if (cached && cached !== inspectedFinding) {
      setInspectedFinding(cached)
    }
  }, [items, inspectedFinding, queryClient])

  const closeInspector = () => {
    if (inspectedFinding) {
      // Drop the per-finding mutation cache with the sheet so reopening always
      // reflects fresh list data instead of a stale snapshot.
      queryClient.removeQueries({
        queryKey: [...SECURITY_QUERY_KEY, 'finding', inspectedFinding.id],
      })
    }
    setInspectedFinding(null)
  }

  const handleToggleSeverity = (severity: SecuritySeverity) => {
    setSelectedSeverities((prev) =>
      prev.includes(severity) ? prev.filter((s) => s !== severity) : [...prev, severity]
    )
  }

  const handleScanNow = async () => {
    setScanNotice(null)
    try {
      const result = await triggerScanMutation.mutateAsync(scanScope)
      setScanNotice(result.message || 'Security scan dispatched. Results will appear as the scan completes.')
      setTimeout(() => setScanNotice(null), 8000)
    } catch (err) {
      setScanNotice(
        err instanceof Error ? err.message : 'Failed to start security scan (a scan may already be running).'
      )
      setTimeout(() => setScanNotice(null), 8000)
    }
  }

  const clearFilters = () => {
    setSearchTerm('')
    setAssetType('')
    setSelectedSeverities([])
    setStatus('Open')
    setFixAvailable('')
    setFindingType('')
    setKevOnly(false)
    setInternetFacingOnly(false)
  }

  const hasActiveFilters =
    Boolean(searchTerm) ||
    Boolean(assetType) ||
    selectedSeverities.length > 0 ||
    fixAvailable !== '' ||
    Boolean(findingType) ||
    kevOnly ||
    internetFacingOnly ||
    status !== 'Open'

  const kevCount = summary?.kevCount ?? 0
  const internetFacingCount = summary?.internetFacingCount ?? 0
  const misconfigCount = summary?.misconfigCount ?? 0

  const tabs = useMemo(
    () =>
      [
        { id: 'findings' as const, label: 'Findings', icon: ShieldAlert },
        { id: 'rules' as const, label: 'Suppression Rules', icon: Ban },
        { id: 'sboms' as const, label: 'Host SBOMs', icon: FileArchive },
        { id: 'remediations' as const, label: 'Remediations', icon: Wrench },
        { id: 'identity' as const, label: 'Identity (Authentik)', icon: FingerprintPattern },
      ],
    []
  )

  return (
    <div className="space-y-4 w-full max-w-[1700px] mx-auto" data-testid="security-audit-view">
      {/* Metric Strip */}
      <MetricStrip
        items={[
          {
            id: 'critical',
            label: 'Critical',
            value: summary?.criticalCount ?? 0,
            icon: AlertOctagon,
            iconColor: (summary?.criticalCount ?? 0) > 0 ? 'text-rose-400' : 'text-zinc-500',
            badge: (summary?.criticalCount ?? 0) > 0 ? 'Action Required' : 'Clean',
            badgeVariant: (summary?.criticalCount ?? 0) > 0 ? 'destructive' : 'default',
            badgeDot: (summary?.criticalCount ?? 0) > 0,
            subtext: 'Open critical severity findings',
          },
          {
            id: 'high',
            label: 'High',
            value: summary?.highCount ?? 0,
            icon: Flame,
            iconColor: (summary?.highCount ?? 0) > 0 ? 'text-orange-400' : 'text-zinc-500',
            subtext: 'Open high severity findings',
          },
          {
            id: 'medium',
            label: 'Medium',
            value: summary?.mediumCount ?? 0,
            icon: TriangleAlert,
            iconColor: (summary?.mediumCount ?? 0) > 0 ? 'text-yellow-400' : 'text-zinc-500',
            subtext: 'Open medium severity findings',
          },
          {
            id: 'kev',
            label: 'KEV',
            value: kevCount,
            icon: Flame,
            iconColor: kevCount > 0 ? 'text-rose-400' : 'text-zinc-500',
            badge: kevCount > 0 ? 'Exploited' : undefined,
            badgeVariant: 'destructive',
            badgeDot: kevCount > 0,
            subtext: 'Open findings listed in the CISA KEV catalog',
            onClick: kevCount > 0 ? () => { setKevOnly(true); setActiveTab('findings') } : undefined,
          },
          {
            id: 'internet-facing',
            label: 'Internet-Facing',
            value: internetFacingCount,
            icon: Globe,
            iconColor: internetFacingCount > 0 ? 'text-amber-400' : 'text-zinc-500',
            subtext: 'Open findings on publicly exposed assets',
            onClick: internetFacingCount > 0 ? () => { setInternetFacingOnly(true); setActiveTab('findings') } : undefined,
          },
          {
            id: 'misconfigs',
            label: 'Misconfigs',
            value: misconfigCount,
            icon: Wrench,
            iconColor: misconfigCount > 0 ? 'text-purple-400' : 'text-zinc-500',
            subtext: 'Open Kubernetes misconfiguration findings',
            onClick: misconfigCount > 0 ? () => { setFindingType('misconfiguration'); setActiveTab('findings') } : undefined,
          },
          {
            id: 'affected-assets',
            label: 'Affected Assets',
            value: summary?.affectedAssets ?? 0,
            icon: Server,
            iconColor: 'text-sky-400',
            subtext: 'Assets with open findings',
          },
          {
            id: 'last-scan',
            label: 'Last Scan',
            value: formatRelativeTime(summary?.lastScan?.completedAt || summary?.lastScan?.startedAt),
            icon: Radar,
            iconColor: isScanRunning ? 'text-emerald-400' : 'text-zinc-400',
            badge: isScanRunning ? 'Running' : summary?.lastScan ? summary.lastScan.status : 'Never',
            badgeVariant: isScanRunning ? 'success' : summary?.lastScan?.status === 'Failed' ? 'destructive' : 'default',
            badgeDot: isScanRunning,
            subtext: summary?.lastScan
              ? `Triggered by ${summary.lastScan.triggeredBy} · scope ${summary.lastScan.scope}`
              : 'No scan has run yet',
          },
        ]}
      />

      {/* Sub-view tabs */}
      <div className="flex items-center gap-1 border-b border-zinc-800" role="tablist" aria-label="Security audit sections">
        {tabs.map((tab) => {
          const TabIcon = tab.icon
          const isActive = activeTab === tab.id
          return (
            <button
              key={tab.id}
              type="button"
              role="tab"
              aria-selected={isActive}
              onClick={() => setActiveTab(tab.id)}
              className={`inline-flex items-center gap-1.5 px-3.5 py-2.5 text-xs font-medium border-b-2 -mb-px transition-colors cursor-pointer min-h-[44px] ${
                isActive
                  ? 'border-sky-500 text-sky-300'
                  : 'border-transparent text-zinc-500 hover:text-zinc-300'
              }`}
              data-testid={`security-tab-${tab.id}`}
            >
              <TabIcon className="h-3.5 w-3.5" />
              {tab.label}
            </button>
          )
        })}
      </div>

      {activeTab === 'rules' && <SuppressionRulesPanel />}

      {activeTab === 'sboms' && <HostSbomStatusPanel />}

      {activeTab === 'remediations' && (
        <RemediationsPanel
          initialRunId={deepLinkRunId}
          onInitialRunHandled={() => {
            setDeepLinkRunId(null)
            onInitialRemediationRunHandled?.()
          }}
        />
      )}

      {activeTab === 'identity' && <AuthentikIdentityPanel />}

      {activeTab === 'findings' && (
        <>
          {/* Filter Toolbar */}
          <TableToolbar>
            <TableToolbarGroup className="flex-1">
              <TableToolbarSearch
                placeholder="Search CVE, package, title, asset..."
                value={searchTerm}
                onChange={setSearchTerm}
              />

              <div className="w-36">
                <Select
                  value={assetType}
                  onChange={(e) => setAssetType(e.target.value as SecurityAssetType | '')}
                  aria-label="Filter by asset type"
                  className="bg-zinc-950/80 h-9 text-xs"
                >
                  <option value="">All Asset Types</option>
                  {SECURITY_ASSET_TYPES.map((type) => (
                    <option key={type} value={type}>
                      {ASSET_TYPE_LABELS[type]}
                    </option>
                  ))}
                </Select>
              </div>

              <div className="w-32">
                <Select
                  value={status}
                  onChange={(e) => setStatus(e.target.value as FindingStatus)}
                  aria-label="Filter by finding status"
                  className="bg-zinc-950/80 h-9 text-xs"
                >
                  <option value="Open">Open</option>
                  <option value="Resolved">Resolved</option>
                  <option value="Ignored">Ignored</option>
                </Select>
              </div>

              <div className="w-40">
                <Select
                  value={findingType}
                  onChange={(e) => setFindingType(e.target.value as SecurityFindingType | '')}
                  aria-label="Filter by finding type"
                  data-testid="finding-type-filter"
                  className="bg-zinc-950/80 h-9 text-xs"
                >
                  <option value="">All Types</option>
                  <option value="vulnerability">Vulnerabilities</option>
                  <option value="misconfiguration">Misconfigurations</option>
                </Select>
              </div>

              {/* Severity multi-select chips */}
              <div
                className="flex items-center gap-1 overflow-x-auto scrollbar-none max-w-full"
                role="group"
                aria-label="Filter by severity"
              >
                {SECURITY_SEVERITIES.filter((s) => s !== 'Unknown').map((severity) => {
                  const isSelected = selectedSeverities.includes(severity)
                  return (
                    <button
                      key={severity}
                      type="button"
                      onClick={() => handleToggleSeverity(severity)}
                      aria-pressed={isSelected}
                      className={`px-2.5 py-1.5 rounded-full text-[11px] font-medium border transition-colors cursor-pointer whitespace-nowrap min-h-[32px] ${
                        isSelected
                          ? 'bg-zinc-800 text-zinc-100 border-zinc-600 shadow-xs'
                          : 'bg-zinc-950/60 text-zinc-400 border-zinc-800 hover:text-zinc-200 hover:border-zinc-700'
                      }`}
                    >
                      {severity}
                    </button>
                  )
                })}

                {/* Exploitability/exposure toggle chips */}
                <button
                  type="button"
                  onClick={() => setKevOnly((v) => !v)}
                  aria-pressed={kevOnly}
                  data-testid="kev-filter-chip"
                  className={`px-2.5 py-1.5 rounded-full text-[11px] font-medium border transition-colors cursor-pointer whitespace-nowrap min-h-[32px] inline-flex items-center gap-1 ${
                    kevOnly
                      ? 'bg-rose-950/60 text-rose-200 border-rose-800/80 shadow-xs'
                      : 'bg-zinc-950/60 text-zinc-400 border-zinc-800 hover:text-zinc-200 hover:border-zinc-700'
                  }`}
                >
                  <Flame className="h-3 w-3" />
                  KEV
                </button>

                <button
                  type="button"
                  onClick={() => setInternetFacingOnly((v) => !v)}
                  aria-pressed={internetFacingOnly}
                  data-testid="internet-facing-filter-chip"
                  className={`px-2.5 py-1.5 rounded-full text-[11px] font-medium border transition-colors cursor-pointer whitespace-nowrap min-h-[32px] inline-flex items-center gap-1 ${
                    internetFacingOnly
                      ? 'bg-amber-950/60 text-amber-200 border-amber-800/80 shadow-xs'
                      : 'bg-zinc-950/60 text-zinc-400 border-zinc-800 hover:text-zinc-200 hover:border-zinc-700'
                  }`}
                >
                  <Globe className="h-3 w-3" />
                  Internet-Facing
                </button>
              </div>

              <div className="w-36">
                <Select
                  value={fixAvailable}
                  onChange={(e) => setFixAvailable(e.target.value as '' | 'true')}
                  aria-label="Filter by fix availability"
                  className="bg-zinc-950/80 h-9 text-xs"
                >
                  <option value="">Fix: Any</option>
                  <option value="true">Hide Unfixable</option>
                </Select>
              </div>

              {hasActiveFilters && (
                <Button
                  variant="ghost"
                  size="sm"
                  onClick={clearFilters}
                  className="text-xs text-zinc-400 hover:text-zinc-200 h-8"
                >
                  <X className="h-3.5 w-3.5" />
                  Clear
                </Button>
              )}
            </TableToolbarGroup>

            <TableToolbarActions>
              <div className="w-32">
                <Select
                  value={scanScope}
                  onChange={(e) => setScanScope(e.target.value as ScanScope)}
                  aria-label="Scan scope"
                  data-testid="scan-scope-select"
                  className="bg-zinc-950/80 h-9 text-xs"
                  disabled={isScanRunning}
                >
                  {SCAN_SCOPES.map((scope) => (
                    <option key={scope.value} value={scope.value}>
                      Scope: {scope.label}
                    </option>
                  ))}
                </Select>
              </div>

              <Button
                variant="outline"
                size="sm"
                onClick={() => {
                  void summaryQuery.refetch()
                  void findingsQuery.refetch()
                  void scansQuery.refetch()
                }}
                disabled={summaryQuery.isFetching || findingsQuery.isFetching}
                title="Refresh security audit data"
              >
                <RefreshCw
                  className={`h-3.5 w-3.5 ${summaryQuery.isFetching || findingsQuery.isFetching ? 'animate-spin' : ''}`}
                />
              </Button>

              <RoleGate requiredRole="Operator" mode="disable">
                <Button
                  variant="primary"
                  size="sm"
                  onClick={handleScanNow}
                  isLoading={triggerScanMutation.isPending}
                  disabled={isScanRunning || triggerScanMutation.isPending}
                  className="gap-1.5 min-h-[44px] sm:min-h-0"
                  title={
                    isScanRunning
                      ? 'A security scan is already running'
                      : 'Trigger a security audit scan now'
                  }
                >
                  {isScanRunning ? (
                    <RefreshCw className="h-3.5 w-3.5 animate-spin" />
                  ) : (
                    <ShieldCheck className="h-4 w-4" />
                  )}
                  <span>{isScanRunning ? 'Scanning...' : 'Scan Now'}</span>
                </Button>
              </RoleGate>
            </TableToolbarActions>
          </TableToolbar>

          {/* Scan dispatch feedback */}
          {scanNotice && (
            <div className="p-3 bg-sky-950/60 border border-sky-800/80 rounded-xl text-xs text-sky-200 flex items-center justify-between gap-2 animate-in fade-in">
              <span>{scanNotice}</span>
              <button
                type="button"
                onClick={() => setScanNotice(null)}
                className="text-sky-400 hover:text-sky-200 p-1 rounded hover:bg-sky-900/40 transition-colors min-w-[32px] min-h-[32px] flex items-center justify-center"
                aria-label="Dismiss notice"
              >
                <X className="h-3.5 w-3.5" />
              </button>
            </div>
          )}

          {/* Findings List */}
          {findingsQuery.isLoading ? (
            <div className="p-12 text-center border border-zinc-800 rounded-xl bg-zinc-900/30">
              <RefreshCw className="h-6 w-6 animate-spin mx-auto text-sky-400 mb-2" />
              <p className="text-sm text-zinc-400">Loading security findings...</p>
            </div>
          ) : findingsQuery.isError ? (
            <div className="p-8 text-center border border-rose-800/60 rounded-xl bg-rose-950/20 text-rose-300">
              <ShieldAlert className="h-6 w-6 mx-auto text-rose-400 mb-2" />
              <p className="text-sm font-medium">Failed to load security findings</p>
              <p className="text-xs text-rose-400 mt-1">
                {findingsQuery.error instanceof Error ? findingsQuery.error.message : 'Network error'}
              </p>
              <Button variant="outline" size="sm" onClick={() => void findingsQuery.refetch()} className="mt-4">
                Try Again
              </Button>
            </div>
          ) : items.length === 0 ? (
            <div className="p-12 text-center border border-zinc-800 rounded-xl bg-zinc-900/30">
              {hasActiveFilters ? (
                <SearchX className="h-10 w-10 mx-auto text-zinc-600 mb-3" />
              ) : (
                <ShieldCheck className="h-10 w-10 mx-auto text-emerald-500/70 mb-3" />
              )}
              <h3 className="text-base font-medium text-zinc-200">
                {hasActiveFilters ? 'No findings match your filters' : 'No open security findings'}
              </h3>
              <p className="text-xs text-zinc-400 max-w-sm mx-auto mt-1 mb-4">
                {hasActiveFilters
                  ? 'Try broadening the severity, status, or asset type filters.'
                  : 'The fleet is clean, or no scan has completed yet. Trigger a scan to audit hosts, workloads, and appliances.'}
              </p>
              {hasActiveFilters && (
                <Button variant="outline" size="sm" onClick={clearFilters}>
                  Clear Filters
                </Button>
              )}
            </div>
          ) : isMobile ? (
            /* Mobile compact list cards (<768px) */
            <div className="space-y-2.5 md:hidden" data-testid="security-mobile-cards">
              {items.map((finding) => (
                <button
                  key={finding.id}
                  type="button"
                  onClick={() => setInspectedFinding(finding)}
                  className="w-full text-left p-3.5 rounded-xl border bg-zinc-900/60 border-zinc-800/80 hover:border-zinc-700/80 active:bg-zinc-800/60 transition-all cursor-pointer space-y-2 shadow-xs min-h-[44px]"
                >
                  <div className="flex items-start justify-between gap-2">
                    <div className="flex items-center gap-2 min-w-0 flex-wrap">
                      <SecuritySeverityBadge severity={finding.severity} size="inline" />
                      <RiskPill score={finding.riskScore} />
                      <span className="text-xs font-semibold text-zinc-100 truncate">
                        {finding.cveId || finding.advisoryId || finding.packageName}
                      </span>
                      {finding.isKev && (
                        <Badge variant="destructive" className="text-[9px] px-1.5 py-0 shrink-0">
                          KEV
                        </Badge>
                      )}
                      {finding.isInternetFacing && (
                        <Globe className="h-3 w-3 text-amber-400 shrink-0" aria-label="Internet-facing" />
                      )}
                      {finding.findingType === 'misconfiguration' && (
                        <Badge variant="purple" className="text-[9px] px-1.5 py-0 shrink-0">
                          MISCONFIG
                        </Badge>
                      )}
                      {finding.isNew && (
                        <Badge variant="warning" className="text-[9px] px-1.5 py-0 shrink-0">
                          NEW
                        </Badge>
                      )}
                    </div>
                    <Badge variant={STATUS_BADGE_VARIANT[finding.status]} className="text-[10px] px-1.5 py-0 shrink-0">
                      {finding.status}
                    </Badge>
                  </div>
                  <p className="text-[11px] text-zinc-300 line-clamp-2">{finding.title}</p>
                  <div className="flex items-center justify-between gap-2 text-[10px] text-zinc-500">
                    <span className="inline-flex items-center gap-1 min-w-0">
                      {(() => {
                        const Icon = ASSET_TYPE_ICONS[finding.assetType]
                        return <Icon className="h-3 w-3 shrink-0" />
                      })()}
                      <span className="truncate">{finding.assetName}</span>
                    </span>
                    <span className="shrink-0">{formatRelativeTime(finding.lastSeenAt)}</span>
                  </div>
                </button>
              ))}
            </div>
          ) : (
            /* Desktop DataTable (>=768px) */
            <div className="hidden md:block">
              <Table containerClassName="min-h-[280px]">
                <TableHeader>
                  <TableRow>
                    <TableHead className="w-32">Severity</TableHead>
                    <TableHead>Finding</TableHead>
                    <TableHead>Package</TableHead>
                    <TableHead>Asset</TableHead>
                    <TableHead className="w-28">Status</TableHead>
                    <TableHead className="w-32">Last Seen</TableHead>
                  </TableRow>
                </TableHeader>
                <TableBody>
                  {items.map((finding) => {
                    const AssetIcon = ASSET_TYPE_ICONS[finding.assetType]
                    return (
                      <TableRow
                        key={finding.id}
                        className="cursor-pointer"
                        onClick={() => setInspectedFinding(finding)}
                        data-testid="security-finding-row"
                      >
                        <TableCell>
                          <div className="flex items-center gap-1.5 flex-wrap">
                            <SecuritySeverityBadge severity={finding.severity} size="inline" />
                            <RiskPill score={finding.riskScore} />
                            {finding.isKev && (
                              <Badge
                                variant="destructive"
                                className="text-[9px] px-1.5 py-0"
                                title="CISA Known Exploited Vulnerability"
                              >
                                KEV
                              </Badge>
                            )}
                            {finding.isInternetFacing && (
                              <span title="Exposed via public Cloudflare/Ingress hostname">
                                <Globe className="h-3 w-3 text-amber-400" aria-label="Internet-facing" />
                              </span>
                            )}
                            {finding.findingType === 'misconfiguration' && (
                              <Badge variant="purple" className="text-[9px] px-1.5 py-0">
                                MISCONFIG
                              </Badge>
                            )}
                            {finding.isNew && (
                              <Badge variant="warning" className="text-[9px] px-1.5 py-0">
                                NEW
                              </Badge>
                            )}
                          </div>
                        </TableCell>
                        <TableCell>
                          <div className="min-w-0">
                            <div className="font-mono text-xs text-zinc-300">
                              {finding.cveId || finding.advisoryId || '—'}
                            </div>
                            <div className="text-sm text-zinc-100 truncate max-w-[380px]" title={finding.title}>
                              {finding.title}
                            </div>
                          </div>
                        </TableCell>
                        <TableCell>
                          <div className="min-w-0">
                            <div className="font-mono text-xs text-zinc-200 truncate max-w-[180px]" title={finding.packageName}>
                              {finding.packageName}
                            </div>
                            <div className="text-[11px] text-zinc-500 font-mono">
                              {finding.installedVersion || '?'}
                              {finding.fixedVersion && (
                                <span className="text-emerald-400"> → {finding.fixedVersion}</span>
                              )}
                            </div>
                          </div>
                        </TableCell>
                        <TableCell>
                          <div className="flex items-center gap-1.5 min-w-0">
                            <AssetIcon className="h-3.5 w-3.5 text-zinc-500 shrink-0" />
                            <div className="min-w-0">
                              <div className="text-xs text-zinc-200 truncate max-w-[160px]" title={finding.assetName}>
                                {finding.assetName}
                              </div>
                              <div className="text-[10px] text-zinc-500">{ASSET_TYPE_LABELS[finding.assetType]}</div>
                            </div>
                          </div>
                        </TableCell>
                        <TableCell>
                          <Badge variant={STATUS_BADGE_VARIANT[finding.status]} className="text-[10px] px-1.5 py-0">
                            {finding.status}
                          </Badge>
                        </TableCell>
                        <TableCell className="text-xs text-zinc-400 whitespace-nowrap">
                          {formatRelativeTime(finding.lastSeenAt)}
                        </TableCell>
                      </TableRow>
                    )
                  })}
                </TableBody>
              </Table>
            </div>
          )}

          {/* Pagination Controls */}
          {totalCount > 0 && (
            <div className="flex flex-col sm:flex-row items-center justify-between gap-3 px-4 py-3 bg-zinc-900/60 border border-zinc-800/80 rounded-xl text-xs text-zinc-400 backdrop-blur-sm">
              <span>
                Showing <strong className="text-zinc-200 font-mono">{(page - 1) * pageSize + 1}</strong> to{' '}
                <strong className="text-zinc-200 font-mono">{Math.min(page * pageSize, totalCount)}</strong> of{' '}
                <strong className="text-zinc-200 font-mono">{totalCount}</strong> findings
              </span>
              <div className="flex items-center gap-1.5">
                <Button
                  variant="outline"
                  size="sm"
                  onClick={() => setPage((p) => Math.max(1, p - 1))}
                  disabled={page <= 1}
                  className="h-8 px-2.5 text-xs text-zinc-300 disabled:opacity-40 gap-1"
                >
                  <ChevronLeft className="h-3.5 w-3.5" />
                  Previous
                </Button>
                <span className="px-2 font-mono text-zinc-300">
                  Page {page} of {totalPages}
                </span>
                <Button
                  variant="outline"
                  size="sm"
                  onClick={() => setPage((p) => Math.min(totalPages, p + 1))}
                  disabled={page >= totalPages}
                  className="h-8 px-2.5 text-xs text-zinc-300 disabled:opacity-40 gap-1"
                >
                  Next
                  <ChevronRight className="h-3.5 w-3.5" />
                </Button>
              </div>
            </div>
          )}

          {/* Scan History */}
          <ScanHistorySection
            scans={scansQuery.data}
            isLoading={scansQuery.isLoading}
            isRunning={isScanRunning}
          />
        </>
      )}

      {/* Finding Inspector */}
      <VulnerabilityInspectorSheet
        finding={inspectedFinding}
        open={Boolean(inspectedFinding)}
        onClose={closeInspector}
        onNavigateToTab={onNavigateToTab}
      />
    </div>
  )
}

interface ScanHistorySectionProps {
  scans:
    | {
        id: string
        startedAt: string
        completedAt: string | null
        status: string
        triggeredBy: string
        scope: string
        hostsScanned: number
        workloadsScanned: number
        appliancesScanned: number
        findingsNew: number
        findingsTotal: number
        durationSeconds: number | null
        error: string | null
      }[]
    | undefined
  isLoading: boolean
  isRunning: boolean
}

function ScanHistorySection({ scans, isLoading, isRunning }: ScanHistorySectionProps) {
  const runs = useMemo(() => scans || [], [scans])

  return (
    <div className="space-y-2.5">
      <h3 className="text-xs font-semibold uppercase tracking-wider text-zinc-400 flex items-center gap-1.5">
        <Clock className="h-3.5 w-3.5 text-sky-400" />
        Scan History
      </h3>

      {isLoading ? (
        <div className="p-4 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-zinc-800 rounded-xl">
          Loading scan runs...
        </div>
      ) : runs.length === 0 ? (
        <div className="p-4 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-dashed border-zinc-800 rounded-xl">
          No scan runs recorded yet. Trigger a scan to build audit history.
        </div>
      ) : (
        <div className="rounded-xl border border-zinc-800 bg-zinc-900/40 divide-y divide-zinc-800/60 overflow-x-auto">
          {runs.map((run) => (
            <div
              key={run.id}
              className="flex flex-col sm:flex-row sm:items-center justify-between gap-2 px-4 py-3 text-xs"
            >
              <div className="flex items-center gap-2.5 min-w-0">
                <Badge
                  variant={
                    run.status === 'Completed' ? 'success' : run.status === 'Failed' ? 'destructive' : 'info'
                  }
                  dot={run.status === 'Running'}
                  pulse={run.status === 'Running'}
                  className="text-[10px] px-1.5 py-0 shrink-0"
                >
                  {run.status}
                </Badge>
                <span className="text-zinc-300 font-medium">{run.triggeredBy}</span>
                <span className="text-zinc-500 font-mono">scope: {run.scope}</span>
              </div>
              <div className="flex items-center gap-3 text-[11px] text-zinc-500 flex-wrap">
                <span title="Hosts scanned">{run.hostsScanned} hosts</span>
                <span title="Workloads scanned">{run.workloadsScanned} workloads</span>
                <span title="Appliances scanned">{run.appliancesScanned} appliances</span>
                <span className="text-amber-400" title="New findings">
                  +{run.findingsNew} new
                </span>
                <span className="text-zinc-400" title="Total findings at scan time">
                  {run.findingsTotal} total
                </span>
                {run.durationSeconds !== null && <span>{run.durationSeconds}s</span>}
                <span title={run.startedAt}>{formatRelativeTime(run.startedAt)}</span>
              </div>
              {run.error && (
                <div className="text-[11px] text-rose-400 sm:max-w-[280px] truncate" title={run.error}>
                  {run.error}
                </div>
              )}
            </div>
          ))}
          {isRunning && (
            <div className="px-4 py-2.5 text-[11px] text-emerald-400 flex items-center gap-2">
              <RefreshCw className="h-3 w-3 animate-spin" />
              Scan in progress — results refresh automatically.
            </div>
          )}
        </div>
      )}
    </div>
  )
}