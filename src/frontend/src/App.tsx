import { lazy, Suspense, useEffect, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Layout } from './components/layout/Layout'
import type { NavTab } from './components/layout/AppSidebar'
import { HostTable } from './features/hosts/HostTable'
import { AddHostModal } from './features/hosts/AddHostModal'
import { useHosts } from './features/hosts/useHosts'
import { hasActiveJob } from './features/orchestration/useJobs'
import { usePendingApprovals } from './features/orchestration/usePendingApprovals'
import { ApprovalToastNotification } from './features/orchestration/ApprovalToastNotification'
import type { JobSummary } from './api/jobs'
import { fetchPendingRemediationApprovalCount } from './api/remediations'
import type { SecurityTab } from './features/security/SecurityAuditView'
import {
  Server,
  ShieldCheck,
  RotateCcw,
  Sparkles,
} from 'lucide-react'
import { MetricStrip } from './components/ui/metric-strip'
import { CallbackPage } from './features/auth/CallbackPage'
import { AuthGatePage } from './features/auth/AuthGatePage'
import { useAuthUser } from './features/auth/useAuthUser'
import type { SettingsSubTab } from './features/settings/SystemSettingsView'
import { ErrorBoundary } from './components/ErrorBoundary'
import { usePwa } from './features/pwa/usePwa'

const WorkloadsPage = lazy(() =>
  import('./features/workloads/WorkloadsPage').then((m) => ({ default: m.WorkloadsPage }))
)
const DiscoveryView = lazy(() =>
  import('./features/discovery/DiscoveryView').then((m) => ({ default: m.DiscoveryView }))
)
const NetworkPage = lazy(() =>
  import('./features/network/NetworkPage').then((m) => ({ default: m.NetworkPage }))
)
const WorkflowsView = lazy(() =>
  import('./features/orchestration/WorkflowsView').then((m) => ({ default: m.WorkflowsView }))
)
const SecurityAuditView = lazy(() =>
  import('./features/security/SecurityAuditView').then((m) => ({ default: m.SecurityAuditView }))
)
const SystemSettingsView = lazy(() =>
  import('./features/settings/SystemSettingsView').then((m) => ({ default: m.SystemSettingsView }))
)
const QuickApprovalModal = lazy(() =>
  import('./features/orchestration/QuickApprovalModal').then((m) => ({ default: m.QuickApprovalModal }))
)
const WorkflowCanvasModal = lazy(() =>
  import('./features/orchestration/canvas/WorkflowCanvasModal').then((m) => ({ default: m.WorkflowCanvasModal }))
)

function RouteLoadingFallback() {
  return (
    <div className="flex items-center justify-center py-20 text-zinc-400 text-xs gap-2">
      <div className="h-4 w-4 border-2 border-sky-500 border-t-transparent rounded-full animate-spin" />
      <span>Loading view...</span>
    </div>
  )
}

const VALID_NAV_TABS: readonly NavTab[] = [
  'hosts',
  'workloads',
  'discovery',
  'workflows',
  'network',
  'security',
  'settings',
]

const VALID_SETTINGS_TABS: readonly SettingsSubTab[] = [
  'logs',
  'security',
  'integrations',
  'agents',
  'hardware',
  'orchestration',
  'storage',
  'notifications',
]

const VALID_SECURITY_TABS: readonly SecurityTab[] = [
  'findings',
  'rules',
  'sboms',
  'remediations',
  'identity',
]

function parseDeepLink(searchOrUrl: string): {
  tab?: NavTab
  approvalsOpen?: boolean
  settingsTab?: SettingsSubTab
  securityTab?: SecurityTab
  remediationRunId?: string
} {
  try {
    const parsed = searchOrUrl.startsWith('http') || searchOrUrl.startsWith('/')
      ? new URL(searchOrUrl, 'http://localhost')
      : new URL(`/${searchOrUrl.startsWith('?') ? searchOrUrl : `?${searchOrUrl}`}`, 'http://localhost')
    const params = parsed.searchParams
    const rawTab = params.get('tab') as NavTab | null
    const rawSettingsTab = params.get('settingsTab') as SettingsSubTab | null
    const rawSecurityTab = params.get('securityTab') as SecurityTab | null
    const approvalsOpen = params.get('approvals') === 'open'
    const runId = params.get('runId')
    return {
      tab: rawTab && VALID_NAV_TABS.includes(rawTab) ? rawTab : undefined,
      approvalsOpen: approvalsOpen || undefined,
      settingsTab:
        rawSettingsTab && VALID_SETTINGS_TABS.includes(rawSettingsTab)
          ? rawSettingsTab
          : undefined,
      securityTab:
        rawSecurityTab && VALID_SECURITY_TABS.includes(rawSecurityTab)
          ? rawSecurityTab
          : undefined,
      remediationRunId: runId && runId.trim() ? runId.trim() : undefined,
    }
  } catch {
    return {}
  }
}

function AuthenticatedApp() {
  const initialLink =
    typeof window !== 'undefined' ? parseDeepLink(window.location.search) : {}

  const [activeTab, setActiveTab] = useState<NavTab>(initialLink.tab ?? 'hosts')
  const [settingsSubTab, setSettingsSubTab] = useState<SettingsSubTab | undefined>(
    initialLink.settingsTab
  )
  const [securitySubTab, setSecuritySubTab] = useState<SecurityTab | undefined>(
    initialLink.securityTab
  )
  const [remediationDeepLinkRunId, setRemediationDeepLinkRunId] = useState<string | undefined>(
    initialLink.remediationRunId
  )
  const [addHostOpen, setAddHostOpen] = useState(false)
  const [quickApprovalOpen, setQuickApprovalOpen] = useState(
    Boolean(initialLink.approvalsOpen)
  )
  const [canvasJob, setCanvasJob] = useState<JobSummary | null>(null)
  const { subscribeNavigate } = usePwa()

  useEffect(() => {
    if (typeof window === 'undefined') return
    const params = new URLSearchParams(window.location.search)
    if (
      params.has('tab') ||
      params.has('approvals') ||
      params.has('settingsTab') ||
      params.has('securityTab') ||
      params.has('runId') ||
      params.has('source')
    ) {
      params.delete('tab')
      params.delete('approvals')
      params.delete('settingsTab')
      params.delete('securityTab')
      params.delete('runId')
      params.delete('source')
      const remaining = params.toString()
      const nextUrl = remaining
        ? `${window.location.pathname}?${remaining}`
        : window.location.pathname
      window.history.replaceState({}, document.title, nextUrl)
    }
  }, [])

  useEffect(() => {
    return subscribeNavigate((url) => {
      const target = parseDeepLink(url)
      if (target.tab) {
        setActiveTab(target.tab)
      }
      if (target.settingsTab) {
        setSettingsSubTab(target.settingsTab)
      }
      if (target.securityTab) {
        setSecuritySubTab(target.securityTab)
      }
      if (target.remediationRunId) {
        setRemediationDeepLinkRunId(target.remediationRunId)
      }
      if (target.approvalsOpen) {
        setQuickApprovalOpen(true)
      }
    })
  }, [subscribeNavigate])

  const { data: allHosts } = useHosts()
  const { pendingApprovals, pendingCount } = usePendingApprovals({
    refetchInterval: (jobs) => (activeTab === 'workflows' || hasActiveJob(jobs) ? 3000 : 15000),
  })

  // Pending remediation script runs awaiting human approval (Security sidebar badge).
  // Viewer+ endpoints; failures are silent (the badge simply stays hidden).
  const { data: remediationApprovalCount = 0 } = useQuery({
    queryKey: ['security', 'remediations', 'pending-count'],
    queryFn: ({ signal }) => fetchPendingRemediationApprovalCount(signal),
    refetchInterval: 30_000,
    retry: false,
    staleTime: 15_000,
  })
  const totalHosts = allHosts?.length ?? 0
  const rebootPendingCount = allHosts?.filter((h) => h.agent?.pendingReboot).length ?? 0

  return (
    <>
      <Layout
        activeTab={activeTab}
        onSelectTab={setActiveTab}
        totalHosts={totalHosts}
        rebootPendingCount={rebootPendingCount}
        pendingApprovalCount={pendingCount}
        remediationApprovalCount={remediationApprovalCount}
        onOpenApprovals={() => setQuickApprovalOpen(true)}
      >
      {activeTab === 'hosts' && (
        <div className="space-y-6 w-full max-w-[1700px] mx-auto">
          {/* Sleek Top Metric Strip */}
          <MetricStrip
            items={[
              {
                id: 'total-nodes',
                label: 'Total Managed Nodes',
                value: totalHosts,
                icon: Server,
                iconColor: 'text-sky-400',
                subtext: 'Physical & virtual compute nodes',
              },
              {
                id: 'agents-online',
                label: 'Agents Online',
                value: allHosts?.filter((h) => h.agent?.installed).length ?? 0,
                icon: ShieldCheck,
                iconColor: 'text-emerald-400',
                badge: (allHosts?.filter((h) => h.agent?.installed).length ?? 0) === totalHosts && totalHosts > 0 ? 'All Active' : undefined,
                badgeVariant: 'success',
                subtext: 'Daemon heartbeats active',
              },
              {
                id: 'reboot-required',
                label: 'Reboot Required',
                value: rebootPendingCount,
                icon: RotateCcw,
                iconColor: rebootPendingCount > 0 ? 'text-amber-400' : 'text-zinc-500',
                badge: rebootPendingCount > 0 ? `${rebootPendingCount} Pending` : 'Clean',
                badgeVariant: rebootPendingCount > 0 ? 'warning' : 'default',
                badgeDot: rebootPendingCount > 0,
                subtext: 'Kernel or package flags set',
              },
              {
                id: 'updates-pending',
                label: 'Updates Pending',
                value: allHosts?.reduce((acc, h) => acc + (h.agent?.upgradablePackagesCount || 0), 0) ?? 0,
                icon: Sparkles,
                iconColor: (allHosts?.reduce((acc, h) => acc + (h.agent?.upgradablePackagesCount || 0), 0) ?? 0) > 0 ? 'text-sky-400' : 'text-zinc-500',
                badge: (allHosts?.reduce((acc, h) => acc + (h.agent?.upgradablePackagesCount || 0), 0) ?? 0) > 0 ? 'Upgrades' : 'Up-to-date',
                badgeVariant: (allHosts?.reduce((acc, h) => acc + (h.agent?.upgradablePackagesCount || 0), 0) ?? 0) > 0 ? 'info' : 'default',
                subtext: 'Packages across fleet',
              },
            ]}
          />

          {/* Host Inventory Table */}
          <HostTable onOpenAddModal={() => setAddHostOpen(true)} />

          {/* Add Host Modal */}
          <AddHostModal open={addHostOpen} onClose={() => setAddHostOpen(false)} />
        </div>
      )}

      {activeTab === 'workloads' && (
        <ErrorBoundary fallbackTitle="Apps & Services Encountered an Error">
          <Suspense fallback={<RouteLoadingFallback />}>
            <WorkloadsPage />
          </Suspense>
        </ErrorBoundary>
      )}

      {activeTab === 'discovery' && (
        <ErrorBoundary fallbackTitle="Service Discovery Encountered an Error">
          <Suspense fallback={<RouteLoadingFallback />}>
            <DiscoveryView onSelectHost={() => setActiveTab('hosts')} />
          </Suspense>
        </ErrorBoundary>
      )}

      {activeTab === 'network' && (
        <ErrorBoundary fallbackTitle="Network Encountered an Error">
          <Suspense fallback={<RouteLoadingFallback />}>
            <NetworkPage />
          </Suspense>
        </ErrorBoundary>
      )}

      {activeTab === 'workflows' && (
        <ErrorBoundary fallbackTitle="Workflows & DAGs Encountered an Error">
          <Suspense fallback={<RouteLoadingFallback />}>
            <WorkflowsView />
          </Suspense>
        </ErrorBoundary>
      )}

      {activeTab === 'security' && (
        <ErrorBoundary fallbackTitle="Security Audit Encountered an Error">
          <Suspense fallback={<RouteLoadingFallback />}>
            <SecurityAuditView
              onNavigateToTab={setActiveTab}
              initialSecurityTab={securitySubTab}
              initialRemediationRunId={remediationDeepLinkRunId}
              onInitialRemediationRunHandled={() => setRemediationDeepLinkRunId(undefined)}
            />
          </Suspense>
        </ErrorBoundary>
      )}

      {activeTab === 'settings' && (
        <ErrorBoundary fallbackTitle="System & Settings Encountered an Error">
          <Suspense fallback={<RouteLoadingFallback />}>
            <SystemSettingsView initialSubTab={settingsSubTab} />
          </Suspense>
        </ErrorBoundary>
      )}
    </Layout>

    {/* Floating Approval Alert Toast */}
    <ApprovalToastNotification
      pendingApprovals={pendingApprovals}
      onOpenApprovals={() => setQuickApprovalOpen(true)}
    />

    {/* Quick Approval Modal (lazy-mounted only when open to avoid duplicate approval polling) */}
    {quickApprovalOpen && (
      <Suspense fallback={null}>
        <QuickApprovalModal
          isOpen={quickApprovalOpen}
          onClose={() => setQuickApprovalOpen(false)}
          onOpenCanvas={(job) => {
            setCanvasJob(job)
          }}
        />
      </Suspense>
    )}

    {/* Visual DAG Canvas Modal (when launched via Quick Approval) */}
    {canvasJob && (
      <Suspense fallback={null}>
        <WorkflowCanvasModal
          isOpen={Boolean(canvasJob)}
          onClose={() => setCanvasJob(null)}
          job={canvasJob}
          host={allHosts?.find((h) => h.id === canvasJob.targetHostId) || null}
        />
      </Suspense>
    )}
  </>
  )
}

export default function App() {
  const { isAuthenticated, isLoading } = useAuthUser()

  if (typeof window !== 'undefined' && window.location.pathname.startsWith('/auth/callback')) {
    return <CallbackPage />
  }

  if (isLoading) {
    return (
      <div className="min-h-screen bg-zinc-950 flex flex-col items-center justify-center p-4">
        <div className="flex items-center gap-3 text-zinc-300 font-medium text-sm">
          <div className="h-5 w-5 border-2 border-emerald-500 border-t-transparent rounded-full animate-spin" />
          <span>Authenticating with ControlPlane...</span>
        </div>
      </div>
    )
  }

  if (!isAuthenticated) {
    return <AuthGatePage />
  }

  return <AuthenticatedApp />
}
