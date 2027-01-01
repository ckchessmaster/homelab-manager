import { lazy, Suspense, useState, useMemo } from 'react'
import { useDebouncedValue } from '../../hooks/useDebouncedValue'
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
import {
  TableToolbar,
  TableToolbarSearch,
  TableToolbarGroup,
  TableToolbarActions,
} from '../../components/ui/table-toolbar'
import {
  OsBadge,
  TargetTypeBadge,
  AgentStatusBadge,
  RebootBadge,
  UpdatesBadge,
  HardwareHealthBadge,
  WindowsLicenseBadge,
  ProxmoxPowerStateBadge,
} from './HostStatusBadge'
import { HostVitalsBadge } from './HostVitalsBadge'
import { HostDetailsModal } from './HostDetailsModal'
import { ConfirmProxmoxPowerModal } from './ConfirmProxmoxPowerModal'
import { ProxmoxTaskBanner } from './ProxmoxTaskBanner'
import { useProxmoxTaskTracker } from './useProxmoxTaskTracker'
import { EditHostModal } from './EditHostModal'
import { RearmLicenseModal } from './RearmLicenseModal'
const HostTerminalDrawer = lazy(() =>
  import('./HostTerminalDrawer').then((m) => ({ default: m.HostTerminalDrawer }))
)
const WorkflowCanvasModal = lazy(() =>
  import('../orchestration/canvas/WorkflowCanvasModal').then((m) => ({ default: m.WorkflowCanvasModal }))
)
import { HostMobileCardList } from './HostMobileCardList'
import { useIsMobile } from '../../hooks/useMediaQuery'
import { AdoptNodeModal } from './AdoptNodeModal'
import { MassAgentUpdateModal } from './MassAgentUpdateModal'
import { MassAdoptHostsModal } from './MassAdoptHostsModal'
import { HostFilterPills, type PlatformFilter, type HealthFilter, type ViewMode } from './HostFilterPills'
import { GroupedHostView } from './GroupedHostView'
import { useDeleteHost, useHosts, useSyncHostCorrelations } from './useHosts'
import { useSecurityAssetSummaries } from '../security/useSecurityAudit'
import { AssetSecurityBadges } from '../security/SecuritySeverityBadge'
import { buildSecurityAssetIndex } from '../../api/security'
import { useAgentVersionInfo } from './useAgentUpdates'
import { useAuthUser } from '../auth/useAuthUser'
import { RoleGate } from '../auth/RoleGate'
import { useActiveJobsByHost } from '../orchestration/useJobs'
import { isJobAwaitingApproval } from '../orchestration/usePendingApprovals'
import type { JobSummary } from '../../api/jobs'
import {
  Plus,
  RefreshCw,
  Trash2,
  Eye,
  Pencil,
  Copy,
  Check,
  Server,
  AlertTriangle,
  ArrowUpCircle,
  HardDrive,
  Terminal,
  Shield,
  ShieldAlert,
  Sparkles,
  MoreVertical,
  RotateCcw,
  ChevronLeft,
  ChevronRight,
  Camera,
  GitFork,
  CheckCircle2,
  X,
  Power,
  PowerOff,
  Square,
} from 'lucide-react'
import {
  DropdownMenu,
  DropdownMenuTrigger,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuLabel,
} from '../../components/ui/dropdown-menu'
import { RebootHostModal } from './RebootHostModal'
import { LaunchWorkflowModal } from '../orchestration/LaunchWorkflowModal'
import { SnapshotManagementModal } from '../snapshots/SnapshotManagementModal'
import type { Host, HostFilterParams } from '../../api/hosts'
import { isBaremetalHost, isProxmoxHost, isKubernetesHost, isProxmoxGuest, isProxmoxLxc, type ProxmoxPowerAction } from '../../api/hosts'

interface HostTableProps {
  onOpenAddModal: () => void
}

export function HostTable({ onOpenAddModal }: HostTableProps) {
  const [searchTerm, setSearchTerm] = useState('')
  const [selectedOs, setSelectedOs] = useState('')
  const [onlyReboot, setOnlyReboot] = useState(false)
  const [onlyUpdates, setOnlyUpdates] = useState(false)
  const [onlyHealthy, setOnlyHealthy] = useState(false)

  // Store only the inspected host's id and derive the live Host object from the
  // hosts query result (see `inspectHost` below). Keeping a static Host snapshot
  // here froze the details drawer on pre-action data: after a Proxmox power task
  // invalidates ['hosts'], host.proxmox.status would stay stale until the drawer
  // was closed and reopened.
  const [inspectHostId, setInspectHostId] = useState<string | null>(null)
  const [hostToEdit, setHostToEdit] = useState<Host | null>(null)
  const [hostToDelete, setHostToDelete] = useState<Host | null>(null)
  const [terminalHost, setTerminalHost] = useState<Host | null>(null)
  const [adoptHost, setAdoptHost] = useState<Host | null>(null)
  const [isAdoptModalOpen, setIsAdoptModalOpen] = useState(false)
  const [isMassAdoptModalOpen, setIsMassAdoptModalOpen] = useState(false)
  const [copiedIp, setCopiedIp] = useState<string | null>(null)
  const [terminalJobId, setTerminalJobId] = useState<string | null>(null)
  const [autoTriggerUpdate, setAutoTriggerUpdate] = useState(false)
  const [isMassUpdateModalOpen, setIsMassUpdateModalOpen] = useState(false)

  const { data: agentVersionInfo } = useAgentVersionInfo()
  const { isAdmin, isOperator } = useAuthUser()
  const activeJobsByHost = useActiveJobsByHost()
  const isMobile = useIsMobile()

  // Shared security asset summaries cache (single fetch, 60s staleTime) used
  // for inline Critical/High finding badges on host rows.
  const { data: securitySummaries } = useSecurityAssetSummaries()
  const securityByAsset = useMemo(() => buildSecurityAssetIndex(securitySummaries?.assets), [securitySummaries])

  // Selection & Reboot state
  const [selectedHostIds, setSelectedHostIds] = useState<Set<string>>(new Set())
  const [rebootModalHost, setRebootModalHost] = useState<Host | null>(null)
  const [rebootBulkHosts, setRebootBulkHosts] = useState<Host[] | null>(null)
  const [rearmModalHost, setRearmModalHost] = useState<Host | null>(null)
  const [workflowModalHost, setWorkflowModalHost] = useState<Host | null>(null)
  const [snapshotModalHost, setSnapshotModalHost] = useState<Host | null>(null)
  const [isSnapshotModalOpen, setIsSnapshotModalOpen] = useState(false)
  const [canvasJob, setCanvasJob] = useState<JobSummary | null>(null)
  const [isCanvasModalOpen, setIsCanvasModalOpen] = useState(false)

  // Proxmox guest power actions: one shared confirmation modal + a page-level
  // task banner (bounded UPID polling) covering the flat, grouped, and mobile views.
  const [proxmoxPowerRequest, setProxmoxPowerRequest] = useState<{
    host: Host
    action: ProxmoxPowerAction
  } | null>(null)
  const proxmoxTracker = useProxmoxTaskTracker()
  const handleProxmoxPower = (host: Host, action: ProxmoxPowerAction) => {
    setProxmoxPowerRequest({ host, action })
  }

  // View mode and platform filters
  const [platformFilter, setPlatformFilter] = useState<PlatformFilter>('all')
  const [viewMode, setViewMode] = useState<ViewMode>(() => {
    try {
      const saved = localStorage.getItem('cp_inventory_view_mode')
      return saved === 'flat' || saved === 'grouped' ? saved : 'flat'
    } catch {
      return 'flat'
    }
  })

  const currentHealthFilter: HealthFilter = onlyReboot
    ? 'reboot'
    : onlyUpdates
    ? 'updates'
    : onlyHealthy
    ? 'healthy'
    : 'all'

  const handleHealthFilterChange = (h: HealthFilter) => {
    setOnlyReboot(h === 'reboot')
    setOnlyUpdates(h === 'updates')
    setOnlyHealthy(h === 'healthy')
  }

  // Pagination state
  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(10)
  const [prevFilterKey, setPrevFilterKey] = useState('')

  const currentFilterKey = `${searchTerm}|${selectedOs}|${onlyReboot}|${onlyUpdates}|${platformFilter}|${pageSize}`
  if (prevFilterKey !== currentFilterKey) {
    setPrevFilterKey(currentFilterKey)
    setPage(1)
  }

  const handleTriggerUpdate = (host: Host) => {
    setWorkflowModalHost(host)
  }

  const handleWorkflowLaunched = (jobId: string, host: Host) => {
    setTerminalJobId(jobId)
    setAutoTriggerUpdate(false)
    setTerminalHost(host)
  }

  const debouncedSearchTerm = useDebouncedValue(searchTerm, 250)

  const filters: HostFilterParams | undefined = useMemo(() => {
    const hasFilter = Boolean(debouncedSearchTerm || selectedOs || onlyReboot || onlyUpdates)
    if (!hasFilter) return undefined
    return {
      search: debouncedSearchTerm || undefined,
      osFamily: selectedOs || undefined,
      pendingReboot: onlyReboot ? true : undefined,
      hasUpdates: onlyUpdates ? true : undefined,
    }
  }, [debouncedSearchTerm, selectedOs, onlyReboot, onlyUpdates])

  const { data: hosts, isLoading, isError, error, refetch, isFetching } = useHosts(filters)

  // Live snapshot of the inspected host, re-derived on every hosts-query update
  // (10s refetches, power-task invalidations) so the details drawer never renders
  // a stale pre-action power state.
  const inspectHost = useMemo(
    () => (inspectHostId ? hosts?.find((h) => h.id === inspectHostId) ?? null : null),
    [inspectHostId, hosts]
  )

  const deleteMutation = useDeleteHost()
  const syncMutation = useSyncHostCorrelations()
  const [syncNotice, setSyncNotice] = useState<string | null>(null)

  const handleSyncCorrelations = async () => {
    try {
      const res = await syncMutation.mutateAsync()
      setSyncNotice(
        `Correlations synchronized: ${res.correlatedKubernetesNodes} Kubernetes node(s) and ${res.correlatedProxmoxHosts} Proxmox host(s) updated in database.`
      )
      setTimeout(() => setSyncNotice(null), 6000)
    } catch {
      setSyncNotice('Failed to synchronize correlations across adapters.')
      setTimeout(() => setSyncNotice(null), 6000)
    }
  }

  const displayHosts = useMemo(() => {
    if (!hosts) return []
    let result = hosts
    if (platformFilter === 'proxmox') {
      result = result.filter(isProxmoxHost)
    } else if (platformFilter === 'kubernetes') {
      result = result.filter(isKubernetesHost)
    } else if (platformFilter === 'baremetal') {
      result = result.filter(isBaremetalHost)
    }

    if (currentHealthFilter === 'healthy') {
      result = result.filter(
        (h) =>
          h.agent?.installed &&
          !h.agent.pendingReboot &&
          (h.agent.upgradablePackagesCount || 0) === 0
      )
    }
    return result
  }, [hosts, platformFilter, currentHealthFilter])

  const selectedHosts = useMemo(() => {
    if (!hosts) return []
    return hosts.filter((h) => selectedHostIds.has(h.id))
  }, [hosts, selectedHostIds])

  const totalHosts = displayHosts.length
  const totalPages = Math.max(1, Math.ceil(totalHosts / pageSize))
  const startIndex = (page - 1) * pageSize
  const endIndex = Math.min(startIndex + pageSize, totalHosts)

  const paginatedHosts = useMemo(() => {
    return displayHosts.slice(startIndex, endIndex)
  }, [displayHosts, startIndex, endIndex])

  const toggleSelectAll = () => {
    if (!paginatedHosts || paginatedHosts.length === 0) return
    const allPageSelected = paginatedHosts.every((h) => selectedHostIds.has(h.id))
    setSelectedHostIds((prev) => {
      const next = new Set(prev)
      if (allPageSelected) {
        paginatedHosts.forEach((h) => next.delete(h.id))
      } else {
        paginatedHosts.forEach((h) => next.add(h.id))
      }
      return next
    })
  }

  const toggleSelectHost = (id: string) => {
    setSelectedHostIds((prev) => {
      const next = new Set(prev)
      if (next.has(id)) {
        next.delete(id)
      } else {
        next.add(id)
      }
      return next
    })
  }

  const handleBulkReboot = () => {
    if (!hosts) return
    const bulk = hosts.filter((h) => selectedHostIds.has(h.id))
    if (bulk.length === 0) return
    setRebootBulkHosts(bulk)
  }

  const handleBulkUpdate = () => {
    if (!hosts) return
    const firstSelected = hosts.find((h) => selectedHostIds.has(h.id))
    if (firstSelected) {
      setWorkflowModalHost(firstSelected)
    }
  }

  const handleDeleteClick = (host: Host) => {
    setHostToDelete(host)
  }

  const handleDeleteConfirm = async () => {
    if (!hostToDelete) return
    try {
      await deleteMutation.mutateAsync(hostToDelete.id)
      setHostToDelete(null)
      setSelectedHostIds((prev) => {
        const next = new Set(prev)
        next.delete(hostToDelete.id)
        return next
      })
    } catch {
      // Handled by mutation error state
    }
  }

  const handleCopyIp = (ip: string, e: React.MouseEvent) => {
    e.stopPropagation()
    navigator.clipboard.writeText(ip)
    setCopiedIp(ip)
    setTimeout(() => setCopiedIp(null), 2000)
  }

  const handleAdoptClick = () => {
    if (selectedHostIds.size > 0) {
      setIsMassAdoptModalOpen(true)
    } else {
      setAdoptHost(null)
      setIsAdoptModalOpen(true)
    }
  }

  return (
    <div className="space-y-4">
      {/* Platform & Health Facet Filter Pills */}
      <HostFilterPills
        hosts={hosts || []}
        selectedPlatform={platformFilter}
        onSelectPlatform={setPlatformFilter}
        selectedHealth={currentHealthFilter}
        onSelectHealth={handleHealthFilterChange}
        viewMode={viewMode}
        onToggleViewMode={(m) => {
          setViewMode(m)
          try {
            localStorage.setItem('cp_inventory_view_mode', m)
          } catch {
            // Ignore storage errors
          }
        }}
      />

      {/* Controls / Filter & Action Bar */}
      <TableToolbar>
        <TableToolbarGroup className="flex-1">
          <TableToolbarSearch
            placeholder="Search hostname, IP, friendly name..."
            value={searchTerm}
            onChange={setSearchTerm}
          />

          {/* OS Filter */}
          <div className="w-40">
            <Select
              value={selectedOs}
              onChange={(e) => setSelectedOs(e.target.value)}
              className="bg-zinc-950/80 h-9 text-xs"
            >
              <option value="">All OS Families</option>
              <option value="linux_debian">Debian</option>
              <option value="linux_ubuntu">Ubuntu</option>
              <option value="linux_rhel">RHEL / Rocky</option>
              <option value="windows">Windows</option>
            </Select>
          </div>
        </TableToolbarGroup>

        {/* Action Buttons: Seamlessly transforms between Fleet Tools and Selected Hosts Actions */}
        {selectedHostIds.size > 0 ? (
          <TableToolbarActions className="animate-in fade-in">
            <span className="inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg bg-sky-950/70 border border-sky-800/80 text-xs font-semibold text-sky-300">
              <span className="w-2 h-2 rounded-full bg-sky-400" />
              {selectedHostIds.size} Selected
            </span>

            <RoleGate requiredRole="Admin" mode="disable">
              <Button
                variant="primary"
                size="sm"
                onClick={() => setIsMassAdoptModalOpen(true)}
                className="gap-1.5 bg-sky-600 hover:bg-sky-500 text-white text-xs h-8 font-medium shadow-xs shadow-sky-950"
                title="Mass adopt selected hosts and install controlplane-agent via SSH"
              >
                <Shield className="h-3.5 w-3.5" />
                <span>Adopt / Install Agent</span>
              </Button>
            </RoleGate>

            <RoleGate requiredRole="Operator" mode="disable">
              <Button
                variant="outline"
                size="sm"
                onClick={handleBulkUpdate}
                disabled={selectedHosts.filter((h) => h.agent.installed).length === 0}
                className="gap-1.5 border-emerald-700/60 bg-emerald-950/40 text-emerald-300 hover:bg-emerald-900/60 text-xs h-8 disabled:opacity-40"
                title="Update packages on selected online nodes"
              >
                <Sparkles className="h-3.5 w-3.5" />
                <span>Update Packages</span>
              </Button>
            </RoleGate>

            <RoleGate requiredRole="Operator" mode="disable">
              <Button
                variant="outline"
                size="sm"
                onClick={handleBulkReboot}
                disabled={selectedHosts.filter((h) => h.agent.installed).length === 0}
                className="gap-1.5 border-amber-700/60 bg-amber-950/40 text-amber-300 hover:bg-amber-900/60 text-xs h-8 disabled:opacity-40"
                title="Reboot selected online nodes"
              >
                <RotateCcw className="h-3.5 w-3.5" />
                <span>Reboot</span>
              </Button>
            </RoleGate>

            <Button
              variant="ghost"
              size="sm"
              onClick={() => setSelectedHostIds(new Set())}
              className="text-xs text-zinc-400 hover:text-zinc-200 h-8"
            >
              Deselect
            </Button>
          </TableToolbarActions>
        ) : (
          <TableToolbarActions>
            <Button
              variant="outline"
              size="sm"
              onClick={() => refetch()}
              disabled={isFetching}
              title="Refresh hosts list"
            >
              <RefreshCw className={`h-3.5 w-3.5 ${isFetching ? 'animate-spin' : ''}`} />
            </Button>

            {(agentVersionInfo?.onlineOutdatedCount ?? 0) === 0 && (
              <Button
                variant="outline"
                size="sm"
                onClick={() => setIsMassUpdateModalOpen(true)}
                className="gap-1.5 border-zinc-800 bg-zinc-950/40 text-zinc-300 hover:bg-zinc-900/60"
                title="Manage ControlPlane agent daemon versions"
              >
                <ArrowUpCircle className="h-4 w-4 text-zinc-400" />
                <span>Agent Updates</span>
                {(agentVersionInfo?.outdatedAgentsCount ?? 0) > 0 && (
                  <span className="ml-0.5 px-1.5 py-0.2 rounded-full text-[10px] font-bold bg-zinc-800 text-zinc-300 border border-zinc-700">
                    {agentVersionInfo?.outdatedAgentsCount}
                  </span>
                )}
              </Button>
            )}

            <Button
              variant="outline"
              size="sm"
              onClick={() => {
                setSnapshotModalHost(null)
                setIsSnapshotModalOpen(true)
              }}
              className="gap-1.5 border-purple-800/80 bg-purple-950/40 text-purple-300 hover:bg-purple-900/60"
              title="Manage Proxmox hypervisor snapshots & retention"
            >
              <Camera className="h-4 w-4" />
              <span>Snapshots</span>
            </Button>

            <RoleGate requiredRole="Operator" mode="disable">
              <Button
                variant="outline"
                size="sm"
                onClick={handleSyncCorrelations}
                disabled={syncMutation.isPending}
                className="gap-1.5 border-sky-800/80 bg-sky-950/40 text-sky-300 hover:bg-sky-900/60"
                title="Synchronize Proxmox hypervisor & Kubernetes cluster correlations to database"
              >
                <GitFork className={`h-3.5 w-3.5 ${syncMutation.isPending ? 'animate-spin' : ''}`} />
                <span>{syncMutation.isPending ? 'Syncing...' : 'Sync Correlations'}</span>
              </Button>
            </RoleGate>

            <RoleGate requiredRole="Admin" mode="disable">
              <Button
                variant="outline"
                size="sm"
                onClick={handleAdoptClick}
                className="gap-1.5 border-sky-800/80 bg-sky-950/40 text-sky-300 hover:bg-sky-900/60"
                title="Adopt server via SSH bootstrap"
              >
                <Shield className="h-4 w-4" />
                <span>Adopt Server</span>
              </Button>
            </RoleGate>

            <RoleGate requiredRole="Admin" mode="disable">
              <Button
                variant="primary"
                size="sm"
                onClick={onOpenAddModal}
                className="gap-1.5"
              >
                <Plus className="h-4 w-4" />
                Add Host
              </Button>
            </RoleGate>
          </TableToolbarActions>
        )}
      </TableToolbar>

      {/* Sync Correlation Feedback Notice */}
      {syncNotice && (
        <div className="p-3.5 bg-sky-950/60 border border-sky-800/80 rounded-xl text-xs text-sky-200 flex items-center justify-between gap-2 shadow-lg shadow-sky-950/20 animate-in fade-in">
          <div className="flex items-center gap-2.5">
            <CheckCircle2 className="h-4 w-4 text-sky-400 shrink-0" />
            <span>{syncNotice}</span>
          </div>
          <button
            onClick={() => setSyncNotice(null)}
            className="text-sky-400 hover:text-sky-200 p-1 rounded hover:bg-sky-900/40 transition-colors"
          >
            <X className="h-3.5 w-3.5" />
          </button>
        </div>
      )}

      {/* Proxmox Power Task Banner (polling / completion / error) */}
      {proxmoxTracker.taskState && (
        <ProxmoxTaskBanner
          state={proxmoxTracker.taskState}
          onDismiss={proxmoxTracker.clearTask}
        />
      )}

      {/* Outdated Agents Banner */}
      {Boolean(agentVersionInfo?.serverVersion) && agentVersionInfo?.binariesAvailable !== false && (agentVersionInfo?.onlineOutdatedCount ?? 0) > 0 && (
        <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-3 p-3.5 bg-gradient-to-r from-amber-950/50 via-zinc-900/70 to-zinc-900/50 border border-amber-800/50 rounded-xl backdrop-blur-md shadow-lg shadow-amber-950/10 animate-in fade-in">
          <div className="flex items-center gap-3">
            <div className="p-2 rounded-lg bg-amber-500/10 border border-amber-500/20 text-amber-400 shrink-0">
              <ArrowUpCircle className="w-5 h-5" />
            </div>
            <div>
              <div className="flex items-center gap-2">
                <span className="text-xs font-semibold text-zinc-200">
                  {agentVersionInfo?.onlineOutdatedCount} Agent Daemon{agentVersionInfo?.onlineOutdatedCount === 1 ? '' : 's'} Ready for In-Band Upgrade
                </span>
                <span className="text-[10px] font-mono px-1.5 py-0.5 rounded bg-amber-500/10 text-amber-300 border border-amber-500/20">
                  Target v{agentVersionInfo?.serverVersion}
                </span>
              </div>
              <p className="text-[11px] text-zinc-400 mt-0.5">
                Dispatch atomic self-update commands over active WebSocket connections with zero service downtime.
              </p>
            </div>
          </div>
          <Button
            size="sm"
            variant="primary"
            onClick={() => setIsMassUpdateModalOpen(true)}
            className="gap-1.5 bg-amber-600 hover:bg-amber-500 text-white border-amber-500 text-xs shrink-0 self-start sm:self-auto"
          >
            <Sparkles className="w-3.5 h-3.5" />
            Update All ({agentVersionInfo?.onlineOutdatedCount})
          </Button>
        </div>
      )}

      {/* Main Table */}
      {isLoading ? (
        <div className="p-12 text-center border border-zinc-800 rounded-xl bg-zinc-900/30">
          <RefreshCw className="h-6 w-6 animate-spin mx-auto text-emerald-400 mb-2" />
          <p className="text-sm text-zinc-400">Loading host inventory...</p>
        </div>
      ) : isError ? (
        <div className="p-8 text-center border border-rose-800/60 rounded-xl bg-rose-950/20 text-rose-300">
          <AlertTriangle className="h-6 w-6 mx-auto text-rose-400 mb-2" />
          <p className="text-sm font-medium">Failed to load hosts</p>
          <p className="text-xs text-rose-400 mt-1">
            {error instanceof Error ? error.message : 'Network error'}
          </p>
          <Button variant="outline" size="sm" onClick={() => refetch()} className="mt-4">
            Try Again
          </Button>
        </div>
      ) : !displayHosts || displayHosts.length === 0 ? (
        <div className="p-12 text-center border border-zinc-800 rounded-xl bg-zinc-900/30">
          <Server className="h-10 w-10 mx-auto text-zinc-600 mb-3" />
          <h3 className="text-base font-medium text-zinc-200">No hosts found</h3>
          <p className="text-xs text-zinc-400 max-w-sm mx-auto mt-1 mb-4">
            {searchTerm || selectedOs || onlyReboot || onlyUpdates || platformFilter !== 'all' || currentHealthFilter !== 'all'
              ? 'No managed hosts match your current filter query. Try clearing the filters.'
              : 'Your homelab inventory is empty. Register your first managed node to get started.'}
          </p>
          <Button variant="primary" size="sm" onClick={onOpenAddModal}>
            Register a Host
          </Button>
        </div>
      ) : viewMode === 'grouped' ? (
        <GroupedHostView
          hosts={displayHosts}
          platformFilter={platformFilter}
          onInspect={(h) => setInspectHostId(h.id)}
          onOpenTerminal={(h) => setTerminalHost(h)}
          onTriggerUpdate={(h) => handleTriggerUpdate(h)}
          onReboot={(h) => setRebootModalHost(h)}
          onEdit={(h) => setHostToEdit(h)}
          onDelete={(h) => setHostToDelete(h)}
          onOpenSnapshots={(h) => {
            setSnapshotModalHost(h)
            setIsSnapshotModalOpen(true)
          }}
          isAdmin={isAdmin}
          isOperator={isOperator}
          activeJobsByHost={activeJobsByHost}
          onViewDag={(job) => {
            setCanvasJob(job)
            setIsCanvasModalOpen(true)
          }}
          onProxmoxPower={handleProxmoxPower}
        />
      ) : (
        <div className="space-y-3">
          {isMobile ? (
            /* Mobile Card List (<md) */
            <HostMobileCardList
              hosts={paginatedHosts}
              selectedHostIds={selectedHostIds}
              onToggleSelect={toggleSelectHost}
              onInspect={(h) => setInspectHostId(h.id)}
              onEdit={(h) => setHostToEdit(h)}
              onDelete={(h) => handleDeleteClick(h)}
              onReboot={(h) => setRebootModalHost(h)}
              onOpenTerminal={(h) => setTerminalHost(h)}
              onTriggerUpdate={(h) => handleTriggerUpdate(h)}
              onOpenSnapshots={(h) => {
                setSnapshotModalHost(h)
                setIsSnapshotModalOpen(true)
              }}
              onViewDag={(job) => {
                setCanvasJob(job)
                setIsCanvasModalOpen(true)
              }}
              activeJobsByHost={activeJobsByHost}
              copiedIp={copiedIp}
              onCopyIp={(ip, e) => handleCopyIp(ip, e)}
              isAdmin={isAdmin}
              isOperator={isOperator}
              securityByHost={securityByAsset}
              onProxmoxPower={handleProxmoxPower}
            />
          ) : (
            /* Desktop DataTable (>=md) */
            <div className="hidden md:block">
              <Table containerClassName="min-h-[340px]">
            <TableHeader>
            <TableRow>
              <TableHead className="w-10 text-center">
                <input
                  type="checkbox"
                  aria-label="Select all hosts"
                  checked={paginatedHosts.length > 0 && paginatedHosts.every((h) => selectedHostIds.has(h.id))}
                  onChange={toggleSelectAll}
                  className="rounded border-zinc-700 bg-zinc-900 text-emerald-500 focus:ring-emerald-500/20 cursor-pointer h-4 w-4"
                />
              </TableHead>
              <TableHead>Host & Platform</TableHead>
              <TableHead>IP & Network</TableHead>
              <TableHead>OS Family</TableHead>
              <TableHead>Agent Status</TableHead>
              <TableHead>Vitals & Flags</TableHead>
              <TableHead className="text-right">Actions</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {paginatedHosts.map((host) => {
              const activeJob = activeJobsByHost.get(host.id)
              // Proxmox guests with a known non-running power state get a compact
              // badge (stopped/paused) and a quick power-on action in the row.
              const proxmoxPowerStatus = isProxmoxGuest(host) ? host.proxmox?.status ?? null : null
              const hasProxmoxPowerBadge =
                Boolean(proxmoxPowerStatus) &&
                !['running', 'on'].includes(proxmoxPowerStatus!.toLowerCase())
              return (
              <TableRow
                key={host.id}
                className="cursor-pointer"
                onClick={() => setInspectHostId(host.id)}
              >
                {/* Select Checkbox */}
                <TableCell className="w-10 text-center" onClick={(e) => e.stopPropagation()}>
                  <input
                    type="checkbox"
                    aria-label={`Select ${host.hostname}`}
                    checked={selectedHostIds.has(host.id)}
                    onChange={() => toggleSelectHost(host.id)}
                    className="rounded border-zinc-700 bg-zinc-900 text-emerald-500 focus:ring-emerald-500/20 cursor-pointer h-4 w-4"
                  />
                </TableCell>

                {/* Host Column */}
                <TableCell>
                  <div className="flex items-center gap-3">
                    <div className="p-2 rounded-lg bg-zinc-800/60 border border-zinc-700/50 text-zinc-300">
                      <HardDrive className="h-4 w-4" />
                    </div>
                    <div>
                      <div className="flex items-center gap-2 flex-wrap">
                        <span className="font-semibold text-zinc-100">{host.hostname}</span>
                        <TargetTypeBadge type={host.targetType} />
                        <AssetSecurityBadges summary={securityByAsset.get(host.id)} />
                        {activeJob && (
                          isJobAwaitingApproval(activeJob) ? (
                            <span
                              onClick={(e) => {
                                e.stopPropagation()
                                setCanvasJob(activeJob)
                                setIsCanvasModalOpen(true)
                              }}
                              className="inline-flex items-center gap-1 px-2 py-0.5 rounded-full text-[10px] font-semibold bg-amber-500/20 text-amber-300 border border-amber-500/40 hover:bg-amber-500/30 transition-colors animate-pulse cursor-pointer shadow-xs shadow-amber-950/30"
                              title={`Approval Required: ${activeJob.activeStep || activeJob.status}. Click to review.`}
                            >
                              <ShieldAlert className="w-2.5 h-2.5 text-amber-400" />
                              Awaiting Approval
                            </span>
                          ) : (
                            <span
                              onClick={(e) => {
                                e.stopPropagation()
                                setCanvasJob(activeJob)
                                setIsCanvasModalOpen(true)
                              }}
                              className="inline-flex items-center gap-1 px-2 py-0.5 rounded-full text-[10px] font-semibold bg-sky-500/15 text-sky-400 border border-sky-500/30 hover:bg-sky-500/25 transition-colors animate-pulse cursor-pointer"
                              title={`Active DAG: ${activeJob.activeStep || activeJob.status}. Click to view DAG Canvas.`}
                            >
                              <GitFork className="w-2.5 h-2.5" />
                              DAG Active
                            </span>
                          )
                        )}
                      </div>
                      {host.friendlyName && (
                        <div className="text-xs text-zinc-400 mt-0.5">{host.friendlyName}</div>
                      )}
                    </div>
                  </div>
                </TableCell>

                {/* IP & Network */}
                <TableCell>
                  <div className="space-y-1">
                    <div className="flex items-center gap-1.5">
                      <span className="font-mono text-xs text-zinc-200">{host.ipAddress}</span>
                      <button
                        type="button"
                        onClick={(e) => handleCopyIp(host.ipAddress, e)}
                        className="p-1 rounded text-zinc-500 hover:text-zinc-200 hover:bg-zinc-800 transition-colors"
                        title="Copy IP"
                      >
                        {copiedIp === host.ipAddress ? (
                          <Check className="h-3 w-3 text-emerald-400" />
                        ) : (
                          <Copy className="h-3 w-3" />
                        )}
                      </button>
                    </div>
                    {host.networkPort && (
                      <div className="text-[11px] text-zinc-500">
                        UniFi Port #{host.networkPort.portNumber}
                      </div>
                    )}
                  </div>
                </TableCell>

                {/* OS */}
                <TableCell>
                  <OsBadge osFamily={host.osFamily} />
                </TableCell>

                {/* Agent Status */}
                <TableCell>
                  <AgentStatusBadge agent={host.agent} targetVersion={agentVersionInfo?.binariesAvailable === false ? null : agentVersionInfo?.serverVersion} />
                </TableCell>

                {/* Vitals */}
                <TableCell>
                  <div className="flex flex-wrap items-center gap-2">
                    <HostVitalsBadge vitals={host.vitals} />
                    <ProxmoxPowerStateBadge status={proxmoxPowerStatus} hideRunning />

                    {activeJob ? (
                      <span
                        onClick={(e) => {
                          e.stopPropagation()
                          setCanvasJob(activeJob)
                          setIsCanvasModalOpen(true)
                        }}
                        className="inline-flex items-center gap-1.5 px-2.5 py-0.5 rounded-full text-xs font-medium bg-sky-500/15 text-sky-400 border border-sky-500/30 hover:bg-sky-500/25 transition-colors cursor-pointer"
                        title={`Update in progress: ${activeJob.activeStep || activeJob.status}. Click to view live DAG canvas.`}
                      >
                        <span className="w-1.5 h-1.5 rounded-full bg-sky-400" />
                        DAG Active
                      </span>
                    ) : (
                      <>
                        <span
                          onClick={(e) => {
                            if (host.agent.pendingReboot) {
                              e.stopPropagation()
                              setRebootModalHost(host)
                            }
                          }}
                          className={host.agent.pendingReboot ? 'cursor-pointer hover:opacity-80 transition-opacity' : ''}
                          title={host.agent.pendingReboot ? 'Click to Reboot Node' : undefined}
                        >
                          <RebootBadge pending={host.agent.pendingReboot} />
                        </span>
                        <span
                          onClick={(e) => {
                            if (host.agent.installed && host.agent.upgradablePackagesCount > 0) {
                              e.stopPropagation()
                              handleTriggerUpdate(host)
                            }
                          }}
                          className={host.agent.installed && host.agent.upgradablePackagesCount > 0 ? 'cursor-pointer hover:opacity-80 transition-opacity' : ''}
                          title={host.agent.installed ? 'Click to run DAG Update' : undefined}
                        >
                          <UpdatesBadge count={host.agent.upgradablePackagesCount} />
                        </span>
                        <HardwareHealthBadge
                          status={host.hardwareHealth || host.vitals?.hardwareHealth}
                          alerts={host.hardwareAlerts || host.vitals?.hardwareAlerts}
                        />
                        <WindowsLicenseBadge
                          license={host.windowsLicense}
                          onClick={() => setRearmModalHost(host)}
                        />
                        {!host.agent.pendingReboot && host.agent.upgradablePackagesCount === 0 && !host.vitals && !host.hardwareHealth && !host.windowsLicense && !hasProxmoxPowerBadge && (
                          <span className="text-xs text-zinc-500">Clean</span>
                        )}
                      </>
                    )}
                  </div>
                </TableCell>

                {/* Consolidated Actions */}
                <TableCell className="text-right" onClick={(e) => e.stopPropagation()}>
                  <div className="flex items-center justify-end gap-1">
                    {/* Proxmox Guest Quick Power-On (stopped/paused guests) */}
                    {hasProxmoxPowerBadge && (
                      <RoleGate requiredRole="Operator" mode="disable">
                        <Button
                          variant="ghost"
                          size="icon"
                          className="h-8 w-8 text-emerald-400 hover:text-emerald-300 hover:bg-emerald-950/50"
                          onClick={() => handleProxmoxPower(host, 'start')}
                          title={`Start ${host.hostname} (Proxmox guest VM ${host.proxmox?.vmid})`}
                          data-testid={`start-proxmox-${host.id}`}
                        >
                          <Power className="h-4 w-4" />
                        </Button>
                      </RoleGate>
                    )}

                    {/* Contextual Quick Action */}
                    {!host.agent.installed ? (
                      <RoleGate requiredRole="Admin" mode="disable">
                        <Button
                          variant="ghost"
                          size="icon"
                          className="h-8 w-8 text-sky-400 hover:text-sky-300 hover:bg-sky-950/50"
                          onClick={() => {
                            setAdoptHost(host)
                            setIsAdoptModalOpen(true)
                          }}
                          title="Adopt Server via SSH"
                        >
                          <Shield className="h-4 w-4" />
                        </Button>
                      </RoleGate>
                    ) : (
                      <>
                        {activeJob ? (
                          <RoleGate requiredRole="Operator" mode="disable">
                            <Button
                              variant="ghost"
                              size="icon"
                              className="h-8 w-8 text-sky-400 hover:text-sky-300 hover:bg-sky-950/50"
                              onClick={() => {
                                setCanvasJob(activeJob)
                                setIsCanvasModalOpen(true)
                              }}
                              title={`DAG Update already running (${activeJob.activeStep || activeJob.status}). Click to view live DAG canvas.`}
                            >
                              <GitFork className="h-4 w-4 animate-pulse" />
                            </Button>
                          </RoleGate>
                        ) : host.agent.upgradablePackagesCount > 0 ? (
                          <RoleGate requiredRole="Operator" mode="disable">
                            <Button
                              variant="ghost"
                              size="icon"
                              className="h-8 w-8 text-emerald-400 hover:text-emerald-300 hover:bg-emerald-950/50"
                              onClick={() => handleTriggerUpdate(host)}
                              title={`Run DAG Update Pipeline (${host.agent.upgradablePackagesCount} updates)`}
                            >
                              <Sparkles className="h-4 w-4" />
                            </Button>
                          </RoleGate>
                        ) : null}
                        <RoleGate requiredRole="Operator" mode="disable">
                          <Button
                            variant="ghost"
                            size="icon"
                            disabled={Boolean(activeJob)}
                            className={`h-8 w-8 transition-colors ${
                              host.agent.pendingReboot
                                ? 'text-amber-400 hover:text-amber-300 hover:bg-amber-950/50'
                                : 'text-zinc-400 hover:text-amber-300 hover:bg-zinc-800/60'
                            }`}
                            onClick={() => setRebootModalHost(host)}
                            title={activeJob ? 'Cannot reboot while DAG is in progress' : host.agent.pendingReboot ? 'Reboot Node (Kernel Reboot Pending)' : 'Reboot Node'}
                          >
                            <RotateCcw className="h-4 w-4" />
                          </Button>
                        </RoleGate>
                      </>
                    )}

                    {/* Console button */}
                    <Button
                      variant="ghost"
                      size="icon"
                      className="h-8 w-8 text-zinc-400 hover:text-sky-400 hover:bg-zinc-800/60"
                      onClick={() => {
                        setTerminalJobId(null)
                        setAutoTriggerUpdate(false)
                        setTerminalHost(host)
                      }}
                      title="Open Terminal Console"
                    >
                      <Terminal className="h-4 w-4" />
                    </Button>

                    {/* Dropdown Menu */}
                    <DropdownMenu>
                      <DropdownMenuTrigger asChild>
                        <Button
                          variant="ghost"
                          size="icon"
                          className="h-8 w-8 text-zinc-400 hover:text-zinc-100 hover:bg-zinc-800/60"
                          title="More Actions"
                        >
                          <MoreVertical className="h-4 w-4" />
                        </Button>
                      </DropdownMenuTrigger>
                      <DropdownMenuContent align="right" className="w-52">
                        <DropdownMenuLabel>Operations</DropdownMenuLabel>
                        {activeJob ? (
                          <DropdownMenuItem
                            onClick={() => {
                              setCanvasJob(activeJob)
                              setIsCanvasModalOpen(true)
                            }}
                            className="text-sky-400 hover:text-sky-300"
                          >
                            <GitFork className="h-3.5 w-3.5" />
                            <span>View Active DAG</span>
                            <span className="ml-auto text-[10px] font-mono bg-sky-950 text-sky-300 px-1.5 py-0.5 rounded animate-pulse">
                              Active
                            </span>
                          </DropdownMenuItem>
                        ) : (
                          <DropdownMenuItem
                            disabled={!isOperator || !host.agent.installed}
                            onClick={() => handleTriggerUpdate(host)}
                            className="text-emerald-400 hover:text-emerald-300"
                          >
                            <Sparkles className="h-3.5 w-3.5" />
                            <span>Run DAG Update</span>
                            {host.agent.upgradablePackagesCount > 0 && (
                              <span className="ml-auto text-[10px] font-mono bg-emerald-950 text-emerald-300 px-1.5 py-0.5 rounded">
                                {host.agent.upgradablePackagesCount}
                              </span>
                            )}
                          </DropdownMenuItem>
                        )}
                        <DropdownMenuItem
                          disabled={!isOperator || !host.agent.installed || Boolean(activeJob)}
                          onClick={() => setRebootModalHost(host)}
                          className="text-amber-400 hover:text-amber-300"
                        >
                          <RotateCcw className="h-3.5 w-3.5" />
                          <span>Reboot Node</span>
                          {activeJob ? (
                            <span className="ml-auto text-[10px] font-mono bg-zinc-800 text-zinc-400 px-1.5 py-0.5 rounded">
                              DAG Active
                            </span>
                          ) : host.agent.pendingReboot ? (
                            <span className="ml-auto text-[10px] font-mono bg-amber-950 text-amber-300 px-1.5 py-0.5 rounded">
                              Pending
                            </span>
                          ) : null}
                        </DropdownMenuItem>
                        <DropdownMenuItem
                          onClick={() => {
                            setTerminalJobId(null)
                            setAutoTriggerUpdate(false)
                            setTerminalHost(host)
                          }}
                        >
                          <Terminal className="h-3.5 w-3.5" />
                          <span>Terminal Console</span>
                        </DropdownMenuItem>

                        {isProxmoxGuest(host) && (
                          <>
                            <DropdownMenuSeparator />
                            <DropdownMenuLabel>Proxmox Power</DropdownMenuLabel>
                            <DropdownMenuItem
                              disabled={!isOperator}
                              onClick={() => handleProxmoxPower(host, 'start')}
                              className="text-emerald-400 hover:text-emerald-300"
                            >
                              <Power className="h-3.5 w-3.5" />
                              <span>Start Guest</span>
                            </DropdownMenuItem>
                            <DropdownMenuItem
                              disabled={!isOperator}
                              onClick={() => handleProxmoxPower(host, 'shutdown')}
                              className="text-amber-400 hover:text-amber-300"
                            >
                              <PowerOff className="h-3.5 w-3.5" />
                              <span>Graceful Shutdown</span>
                            </DropdownMenuItem>
                            <DropdownMenuItem
                              disabled={!isOperator}
                              onClick={() => handleProxmoxPower(host, 'reboot')}
                              className="text-sky-400 hover:text-sky-300"
                            >
                              <RotateCcw className="h-3.5 w-3.5" />
                              <span>Graceful Reboot</span>
                            </DropdownMenuItem>
                            <DropdownMenuItem
                              disabled={!isOperator}
                              onClick={() => handleProxmoxPower(host, 'stop')}
                              className="text-rose-400 hover:text-rose-300"
                            >
                              <Square className="h-3.5 w-3.5" />
                              <span>Force Stop</span>
                            </DropdownMenuItem>
                            {!isProxmoxLxc(host) && (
                              <DropdownMenuItem
                                disabled={!isOperator}
                                onClick={() => handleProxmoxPower(host, 'reset')}
                                className="text-rose-400 hover:text-rose-300"
                              >
                                <RefreshCw className="h-3.5 w-3.5" />
                                <span>Hard Reset (QEMU)</span>
                              </DropdownMenuItem>
                            )}
                          </>
                        )}

                        <DropdownMenuSeparator />

                        <DropdownMenuLabel>Configuration</DropdownMenuLabel>
                        <DropdownMenuItem onClick={() => setInspectHostId(host.id)}>
                          <Eye className="h-3.5 w-3.5" />
                          <span>View Details</span>
                        </DropdownMenuItem>
                        <DropdownMenuItem
                          disabled={!isAdmin}
                          onClick={() => setHostToEdit(host)}
                        >
                          <Pencil className="h-3.5 w-3.5" />
                          <span>Edit Host</span>
                        </DropdownMenuItem>
                        <DropdownMenuItem
                          disabled={!isAdmin}
                          onClick={() => {
                            setAdoptHost(host)
                            setIsAdoptModalOpen(true)
                          }}
                        >
                          <Shield className="h-3.5 w-3.5" />
                          <span>Adopt via SSH</span>
                        </DropdownMenuItem>
                        {(host.targetType === 'proxmox_vm' || host.targetType === 'proxmox_lxc' || host.proxmox) && (
                          <DropdownMenuItem
                            onClick={() => {
                              setSnapshotModalHost(host)
                              setIsSnapshotModalOpen(true)
                            }}
                          >
                            <Camera className="h-3.5 w-3.5 text-purple-400" />
                            <span>Proxmox Snapshots</span>
                          </DropdownMenuItem>
                        )}

                        <DropdownMenuSeparator />

                        <DropdownMenuLabel>Danger Zone</DropdownMenuLabel>
                        <DropdownMenuItem
                          destructive
                          disabled={!isAdmin}
                          onClick={() => handleDeleteClick(host)}
                        >
                          <Trash2 className="h-3.5 w-3.5" />
                          <span>Delete Host</span>
                        </DropdownMenuItem>
                      </DropdownMenuContent>
                    </DropdownMenu>
                  </div>
                </TableCell>
              </TableRow>
            )})}
          </TableBody>
        </Table>
        </div>
          )}

        {/* Pagination Controls */}
        {totalHosts > 0 && (
          <div className="flex flex-col sm:flex-row items-center justify-between gap-3 px-4 py-3 bg-zinc-900/60 border border-zinc-800/80 rounded-xl text-xs text-zinc-400 backdrop-blur-sm">
            <div className="flex items-center gap-2">
              <span>
                Showing <strong className="text-zinc-200 font-mono">{totalHosts === 0 ? 0 : startIndex + 1}</strong> to{' '}
                <strong className="text-zinc-200 font-mono">{endIndex}</strong> of{' '}
                <strong className="text-zinc-200 font-mono">{totalHosts}</strong> hosts
              </span>
              <div className="h-3 w-px bg-zinc-800 mx-1 hidden sm:block" />
              <div className="flex items-center gap-1.5">
                <span className="text-zinc-500">Rows per page:</span>
                <select
                  value={pageSize}
                  onChange={(e) => setPageSize(Number(e.target.value))}
                  aria-label="Rows per page"
                  className="bg-zinc-950 border border-zinc-800 rounded px-2 py-1 text-zinc-300 text-xs focus:ring-1 focus:ring-emerald-500/30 cursor-pointer"
                >
                  <option value={5}>5</option>
                  <option value={10}>10</option>
                  <option value={25}>25</option>
                  <option value={50}>50</option>
                </select>
              </div>
            </div>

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
        </div>
      )}

      {/* Host Details Dialog */}
      <HostDetailsModal
        host={inspectHost}
        open={Boolean(inspectHost)}
        onClose={() => setInspectHostId(null)}
        onEdit={(h) => setHostToEdit(h)}
        onAdopt={(h) => {
          setAdoptHost(h)
          setIsAdoptModalOpen(true)
        }}
        onTriggerUpdate={(h) => handleTriggerUpdate(h)}
        onReboot={(h) => setRebootModalHost(h)}
      />

      {/* Proxmox Guest Power Confirmation Modal (shared across flat/grouped/mobile views) */}
      {proxmoxPowerRequest && (
        <ConfirmProxmoxPowerModal
          open
          onClose={() => setProxmoxPowerRequest(null)}
          hostId={proxmoxPowerRequest.host.id}
          hostname={proxmoxPowerRequest.host.hostname}
          node={proxmoxPowerRequest.host.proxmox?.node}
          vmid={proxmoxPowerRequest.host.proxmox?.vmid ?? 0}
          isLxc={isProxmoxLxc(proxmoxPowerRequest.host)}
          action={proxmoxPowerRequest.action}
          onConfirmed={(response) => {
            setProxmoxPowerRequest(null)
            proxmoxTracker.trackTask(response)
          }}
        />
      )}

      {/* Reboot Host Modal */}
      <RebootHostModal
        host={rebootModalHost}
        bulkHosts={rebootBulkHosts}
        open={Boolean(rebootModalHost || rebootBulkHosts)}
        onClose={() => {
          setRebootModalHost(null)
          setRebootBulkHosts(null)
        }}
        onRebootSuccess={(jobId, h) => {
          setTerminalJobId(jobId)
          setAutoTriggerUpdate(false)
          setTerminalHost(h)
        }}
      />

      {/* Edit Host Dialog */}
      <EditHostModal
        host={hostToEdit}
        open={Boolean(hostToEdit)}
        onClose={() => setHostToEdit(null)}
      />

      {/* Mass Agent Update Modal */}
      <MassAgentUpdateModal
        open={isMassUpdateModalOpen}
        onClose={() => setIsMassUpdateModalOpen(false)}
        onSuccess={() => refetch()}
      />

      {/* Modular Pipeline Launch Modal */}
      <LaunchWorkflowModal
        isOpen={Boolean(workflowModalHost)}
        onClose={() => setWorkflowModalHost(null)}
        host={workflowModalHost}
        availableHosts={hosts || []}
        onWorkflowLaunched={handleWorkflowLaunched}
      />

      {/* Visual DAG Canvas Modal for in-progress or selected job */}
      {canvasJob && (
        <Suspense fallback={null}>
          <WorkflowCanvasModal
            isOpen={isCanvasModalOpen}
            onClose={() => {
              setIsCanvasModalOpen(false)
              setCanvasJob(null)
            }}
            job={canvasJob}
            host={hosts?.find((h) => h.id === canvasJob.targetHostId) ?? null}
            onOpenTerminal={(job) => {
              setIsCanvasModalOpen(false)
              setCanvasJob(null)
              const targetHost = hosts?.find((h) => h.id === job.targetHostId)
              if (targetHost) {
                setTerminalHost(targetHost)
                setTerminalJobId(job.id)
              }
            }}
          />
        </Suspense>
      )}

      {/* Proxmox Snapshots Management Modal */}
      <SnapshotManagementModal
        isOpen={isSnapshotModalOpen}
        onClose={() => {
          setIsSnapshotModalOpen(false)
          setSnapshotModalHost(null)
        }}
        selectedHost={snapshotModalHost}
      />

      {/* Host Terminal Drawer */}
      {terminalHost && (
        <Suspense fallback={null}>
          <HostTerminalDrawer
            key={`${terminalHost.id}-${terminalJobId || 'live'}`}
            host={terminalHost}
            isOpen={Boolean(terminalHost)}
            initialJobId={terminalJobId}
            autoTriggerDag={autoTriggerUpdate}
            isWorkflow={Boolean(terminalJobId || autoTriggerUpdate)}
            onClose={() => {
              setTerminalHost(null)
              setTerminalJobId(null)
              setAutoTriggerUpdate(false)
            }}
          />
        </Suspense>
      )}

      {/* Adopt Node Modal */}
      {isAdoptModalOpen && (
        <AdoptNodeModal
          key={adoptHost?.id ?? 'new-adoption'}
          isOpen={isAdoptModalOpen}
          onClose={() => {
            setIsAdoptModalOpen(false)
            setAdoptHost(null)
          }}
          host={adoptHost}
          detectedIps={adoptHost?.detectedIps ?? undefined}
        />
      )}

      {/* Mass Adopt Modal */}
      {isMassAdoptModalOpen && (
        <MassAdoptHostsModal
          hosts={selectedHosts}
          open={isMassAdoptModalOpen}
          onClose={() => {
            setIsMassAdoptModalOpen(false)
            setSelectedHostIds(new Set())
          }}
          onSuccess={() => {
            refetch()
          }}
        />
      )}

      {/* Windows License Rearm Modal */}
      {rearmModalHost && (
        <RearmLicenseModal
          host={rearmModalHost}
          open={Boolean(rearmModalHost)}
          onClose={() => setRearmModalHost(null)}
          onRearmSuccess={() => {
            refetch()
          }}
        />
      )}

      {/* Delete Confirmation Dialog */}
      {hostToDelete && (
        <div className="fixed inset-0 z-50 flex items-center justify-center p-4 bg-black/75 backdrop-blur-sm animate-in fade-in">
          <div className="w-full max-w-sm bg-zinc-900 border border-zinc-800 rounded-xl p-6 shadow-2xl space-y-4">
            <h3 className="text-base font-semibold text-zinc-100">Delete Host</h3>
            <p className="text-xs text-zinc-400">
              Are you sure you want to remove <strong className="text-zinc-200">{hostToDelete.hostname}</strong> from inventory? This action cannot be undone.
            </p>
            <div className="flex items-center justify-end gap-2 pt-2">
              <Button
                variant="outline"
                size="sm"
                onClick={() => setHostToDelete(null)}
              >
                Cancel
              </Button>
              <Button
                variant="destructive"
                size="sm"
                onClick={handleDeleteConfirm}
                isLoading={deleteMutation.isPending}
              >
                Delete Host
              </Button>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}
