import {
  Server,
  Compass,
  GitFork,
  Globe,
  Settings,
  Layers,
  Database,
  ShieldCheck,
} from 'lucide-react'
import { Badge } from '../ui/badge'
import { useAppVersion } from '../../hooks/useAppVersion'

export type NavTab = 'hosts' | 'workloads' | 'discovery' | 'workflows' | 'network' | 'security' | 'settings'

interface AppSidebarProps {
  activeTab: NavTab
  onSelectTab: (tab: NavTab) => void
  totalHosts?: number
  rebootPendingCount?: number
  pendingApprovalCount?: number
  /** Pending remediation script runs awaiting human approval (Security badge). */
  remediationApprovalCount?: number
}

export function AppSidebar({
  activeTab,
  onSelectTab,
  totalHosts = 0,
  rebootPendingCount = 0,
  pendingApprovalCount = 0,
  remediationApprovalCount = 0,
}: AppSidebarProps) {
  const appVersion = useAppVersion()

  const navItems: {
    id: NavTab
    label: string
    icon: typeof Server
    badge?: string
    badgeVariant?: 'default' | 'success' | 'warning' | 'purple'
    badgeDot?: boolean
  }[] = [
    {
      id: 'hosts',
      label: 'Host Inventory',
      icon: Server,
      badge: totalHosts > 0 ? String(totalHosts) : undefined,
      badgeVariant: rebootPendingCount > 0 ? 'warning' : 'default',
      badgeDot: rebootPendingCount > 0,
    },
    {
      id: 'workloads',
      label: 'Apps & Services',
      icon: Layers,
      badge: 'K8s',
      badgeVariant: 'default',
    },
    {
      id: 'discovery',
      label: 'Service Discovery',
      icon: Compass,
      badge: 'Auto',
      badgeVariant: 'default',
    },
    {
      id: 'workflows',
      label: 'Workflows & DAGs',
      icon: GitFork,
      badge: pendingApprovalCount > 0 ? `${pendingApprovalCount} waiting` : 'M3',
      badgeVariant: pendingApprovalCount > 0 ? 'warning' : 'default',
      badgeDot: pendingApprovalCount > 0,
    },
    {
      id: 'network',
      label: 'Network',
      icon: Globe,
      badge: 'Edge',
      badgeVariant: 'default',
    },
    {
      id: 'security',
      label: 'Security Audit',
      icon: ShieldCheck,
      badge: remediationApprovalCount > 0 ? `${remediationApprovalCount} awaiting` : undefined,
      badgeVariant: remediationApprovalCount > 0 ? 'warning' : 'default',
      badgeDot: remediationApprovalCount > 0,
    },
    {
      id: 'settings',
      label: 'System & Settings',
      icon: Settings,
    },
  ]

  return (
    <aside className="hidden md:flex w-64 bg-zinc-950/90 border-r border-zinc-800 flex-col shrink-0 h-screen sticky top-0">
      {/* Brand Header */}
      <div className="p-5 border-b border-zinc-800/80 flex items-center justify-between">
        <div className="flex items-center gap-2.5">
          <div className="h-8 w-8 rounded-lg bg-gradient-to-br from-sky-500 to-sky-700 flex items-center justify-center shadow-md shadow-sky-950">
            <Layers className="h-4.5 w-4.5 text-white" />
          </div>
          <div>
            <h1 className="text-sm font-bold text-zinc-100 tracking-tight flex items-center gap-1.5">
              ControlPlane
            </h1>
            <span className="text-[10px] text-zinc-500 font-mono">{appVersion.label}</span>
          </div>
        </div>
      </div>

      {/* Navigation Links */}
      <nav className="p-3 space-y-1 flex-1 overflow-y-auto">
        <div className="px-3 py-1.5 text-[10px] font-semibold uppercase tracking-wider text-zinc-500">
          Management
        </div>

        {navItems.map((item) => {
          const Icon = item.icon
          const isActive = activeTab === item.id

          return (
            <button
              key={item.id}
              onClick={() => onSelectTab(item.id)}
              className={`w-full flex items-center justify-between px-3 py-2.5 rounded-lg text-xs font-medium transition-all cursor-pointer ${
                isActive
                  ? 'bg-zinc-800/90 text-white shadow-xs border border-zinc-700/60'
                  : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-900'
              }`}
            >
              <div className="flex items-center gap-2.5">
                <Icon
                  className={`w-[18px] h-[18px] shrink-0 ${
                    isActive ? 'text-sky-400' : 'text-zinc-500 group-hover:text-zinc-400'
                  }`}
                />
                <span>{item.label}</span>
              </div>

              {item.badge && (
                <Badge
                  variant={item.badgeVariant || 'default'}
                  dot={item.badgeDot}
                  className="text-[10px] px-1.5 py-0"
                >
                  {item.badge}
                </Badge>
              )}
            </button>
          )
        })}
      </nav>

      {/* Standby / Cluster Topology Indicator */}
      <div className="p-3 border-t border-zinc-800/80 bg-zinc-950">
        <div className="p-3 rounded-lg bg-zinc-900/60 border border-zinc-800 space-y-2">
          <div className="flex items-center justify-between">
            <span className="text-[11px] font-medium text-zinc-400 flex items-center gap-1.5">
              <Database className="h-3.5 w-3.5 text-sky-400" />
              Storage Engine
            </span>
            <span className="text-[10px] font-mono text-emerald-400 bg-emerald-950/60 px-1.5 py-0.5 rounded border border-emerald-800/50">
              Active
            </span>
          </div>
          <p className="text-[10px] text-zinc-500 leading-tight">
            PostgreSQL-backed cluster state with lease-coordinated workers.
          </p>
        </div>
      </div>
    </aside>
  )
}
