import { useEffect, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import {
  Terminal,
  ShieldCheck,
  Cpu,
  Database,
  Activity,
  Server,
  Clock,
  Layers,
  HardDrive,
  Sliders,
  Bell,
  Timer,
} from 'lucide-react'
import { SystemLogsView } from '../system/SystemLogsView'
import { PersonalAccessTokensCard } from '../auth/PersonalAccessTokensCard'
import { SecurityAuditSettingsCard } from '../security/SecurityAuditSettingsCard'
import { AgentBinariesCard } from './AgentBinariesCard'
import { HardwareThresholdsCard } from './HardwareThresholdsCard'
import { NotificationsSettingsCard } from './NotificationsSettingsCard'
import { IntegrationsSettingsTab } from './IntegrationsSettingsTab'
import { OrchestrationSettingsCard } from './OrchestrationSettingsCard'
import { useAuthUser } from '../auth/useAuthUser'
import { getApiKey } from '../../api/client'
import { fetchSystemInfo, type SystemInfoDto } from '../../api/system'
import { Badge } from '../../components/ui/badge'
import { useAppVersion } from '../../hooks/useAppVersion'

export type SettingsSubTab = 'logs' | 'security' | 'integrations' | 'agents' | 'hardware' | 'orchestration' | 'storage' | 'notifications'

export function SystemSettingsView({ initialSubTab }: { initialSubTab?: SettingsSubTab }) {
  const [activeSubTab, setActiveSubTab] = useState<SettingsSubTab>(initialSubTab ?? 'logs')
  const { authMode } = useAuthUser()
  const appVersion = useAppVersion()

  useEffect(() => {
    if (initialSubTab) {
      setActiveSubTab(initialSubTab)
    }
  }, [initialSubTab])

  const { data: sysInfo } = useQuery<SystemInfoDto>({
    queryKey: ['system-info'],
    queryFn: fetchSystemInfo,
    enabled: activeSubTab === 'storage',
    refetchInterval: activeSubTab === 'storage' ? 30000 : false,
  })

  const formatBytes = (bytes?: number) => {
    if (!bytes) return '0 MB'
    const mb = bytes / (1024 * 1024)
    return `${mb.toFixed(1)} MB`
  }

  const formatUptime = (uptimeStr?: string) => {
    if (!uptimeStr) return 'Active'
    // uptime format can be dd.hh:mm:ss or hh:mm:ss
    return uptimeStr.split('.')[0] || uptimeStr
  }

  return (
    <div className="space-y-6 w-full max-w-[1700px] mx-auto">
      {/* Sub-navigation Segmented Bar */}
      <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-4 border-b border-zinc-800 pb-4">
        <div>
          <h2 className="text-lg font-bold text-zinc-100 tracking-tight flex items-center gap-2">
            <Layers className="h-5 w-5 text-sky-400" />
            System & Settings
            <span className="text-[10px] font-mono font-normal text-zinc-500 border border-zinc-800 bg-zinc-900/60 rounded px-1.5 py-0.5">
              {appVersion.label}
            </span>
          </h2>
          <p className="text-xs text-zinc-400 mt-0.5">
            Diagnostics, live backend logs, authentication credentials, and platform infrastructure.
          </p>
        </div>

        {/* Tab Pills */}
        <div className="flex items-center gap-1.5 p-1 bg-zinc-900/80 border border-zinc-800 rounded-xl overflow-x-auto max-w-full">
          <button
            type="button"
            onClick={() => setActiveSubTab('logs')}
            className={`px-3 py-1.5 rounded-lg text-xs font-medium flex items-center gap-2 transition-all cursor-pointer whitespace-nowrap shrink-0 ${
              activeSubTab === 'logs'
                ? 'bg-sky-500 text-zinc-950 font-semibold shadow-xs'
                : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-800/60'
            }`}
          >
            <Terminal className="w-3.5 h-3.5" />
            <span>Backend Logs</span>
          </button>

          <button
            type="button"
            onClick={() => setActiveSubTab('security')}
            className={`px-3 py-1.5 rounded-lg text-xs font-medium flex items-center gap-2 transition-all cursor-pointer whitespace-nowrap shrink-0 ${
              activeSubTab === 'security'
                ? 'bg-sky-500 text-zinc-950 font-semibold shadow-xs'
                : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-800/60'
            }`}
          >
            <ShieldCheck className="w-3.5 h-3.5" />
            <span>Security &amp; Tokens</span>
          </button>

          <button
            type="button"
            onClick={() => setActiveSubTab('notifications')}
            className={`px-3 py-1.5 rounded-lg text-xs font-medium flex items-center gap-2 transition-all cursor-pointer whitespace-nowrap shrink-0 ${
              activeSubTab === 'notifications'
                ? 'bg-sky-500 text-zinc-950 font-semibold shadow-xs'
                : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-800/60'
            }`}
          >
            <Bell className="w-3.5 h-3.5" />
            <span>App &amp; Notifications</span>
          </button>

          <button
            type="button"
            onClick={() => setActiveSubTab('integrations')}
            className={`px-3 py-1.5 rounded-lg text-xs font-medium flex items-center gap-2 transition-all cursor-pointer whitespace-nowrap shrink-0 ${
              activeSubTab === 'integrations'
                ? 'bg-sky-500 text-zinc-950 font-semibold shadow-xs'
                : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-800/60'
            }`}
          >
            <Layers className="w-3.5 h-3.5" />
            <span>Integrations</span>
          </button>

          <button
            type="button"
            onClick={() => setActiveSubTab('agents')}
            className={`px-3 py-1.5 rounded-lg text-xs font-medium flex items-center gap-2 transition-all cursor-pointer whitespace-nowrap shrink-0 ${
              activeSubTab === 'agents'
                ? 'bg-sky-500 text-zinc-950 font-semibold shadow-xs'
                : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-800/60'
            }`}
          >
            <Cpu className="w-3.5 h-3.5" />
            <span>Agent Binaries</span>
          </button>

          <button
            type="button"
            onClick={() => setActiveSubTab('hardware')}
            className={`px-3 py-1.5 rounded-lg text-xs font-medium flex items-center gap-2 transition-all cursor-pointer whitespace-nowrap shrink-0 ${
              activeSubTab === 'hardware'
                ? 'bg-sky-500 text-zinc-950 font-semibold shadow-xs'
                : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-800/60'
            }`}
          >
            <Sliders className="w-3.5 h-3.5" />
            <span>Hardware Health</span>
          </button>

          <button
            type="button"
            onClick={() => setActiveSubTab('orchestration')}
            className={`px-3 py-1.5 rounded-lg text-xs font-medium flex items-center gap-2 transition-all cursor-pointer whitespace-nowrap shrink-0 ${
              activeSubTab === 'orchestration'
                ? 'bg-sky-500 text-zinc-950 font-semibold shadow-xs'
                : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-800/60'
            }`}
          >
            <Timer className="w-3.5 h-3.5" />
            <span>Orchestration</span>
          </button>

          <button
            type="button"
            onClick={() => setActiveSubTab('storage')}
            className={`px-3 py-1.5 rounded-lg text-xs font-medium flex items-center gap-2 transition-all cursor-pointer whitespace-nowrap shrink-0 ${
              activeSubTab === 'storage'
                ? 'bg-sky-500 text-zinc-950 font-semibold shadow-xs'
                : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-800/60'
            }`}
          >
            <Database className="w-3.5 h-3.5" />
            <span>Storage &amp; Runtime</span>
          </button>
        </div>
      </div>

      {/* Tab 1: Backend Logs */}
      {activeSubTab === 'logs' && <SystemLogsView />}

      {/* Tab 2: Security & Tokens */}
      {activeSubTab === 'security' && (
        <div className="max-w-4xl mx-auto space-y-6">
          <div className="p-6 bg-zinc-900/60 border border-zinc-800 rounded-xl space-y-4">
            <h3 className="text-base font-semibold text-zinc-100 flex items-center gap-2">
              <ShieldCheck className="h-5 w-5 text-emerald-400" />
              Authentication & Security Credentials
            </h3>
            <p className="text-xs text-zinc-400">
              {authMode === 'api_key'
                ? 'ControlPlane is running in API Key mode with administrative access.'
                : 'ControlPlane is running in OIDC (Single Sign-On) mode with role-based access control.'}
            </p>

            {authMode === 'api_key' && (
              <div className="p-3.5 bg-zinc-950/80 border border-zinc-800 rounded-lg space-y-1 font-mono text-xs">
                <div className="text-zinc-500">// Active Header Format</div>
                <div className="text-emerald-400">X-ControlPlane-Key: {getApiKey()}</div>
              </div>
            )}
          </div>

          <PersonalAccessTokensCard />

          <SecurityAuditSettingsCard />
        </div>
      )}

      {/* Tab 3: App & Notifications */}
      {activeSubTab === 'notifications' && <NotificationsSettingsCard />}

      {/* Tab: Compute & Cluster Integrations */}
      {activeSubTab === 'integrations' && <IntegrationsSettingsTab />}

      {/* Tab 3: Agent Binaries */}
      {activeSubTab === 'agents' && (
        <div className="max-w-4xl mx-auto">
          <AgentBinariesCard />
        </div>
      )}

      {/* Tab 4: Hardware Health Thresholds */}
      {activeSubTab === 'hardware' && (
        <div className="max-w-4xl mx-auto">
          <HardwareThresholdsCard />
        </div>
      )}

      {/* Tab: Global Orchestration Settings */}
      {activeSubTab === 'orchestration' && (
        <div className="max-w-4xl mx-auto">
          <OrchestrationSettingsCard />
        </div>
      )}

      {/* Tab 5: Storage & Runtime Architecture */}
      {activeSubTab === 'storage' && (
        <div className="max-w-4xl mx-auto space-y-6">
          {/* Runtime Process Diagnostics */}
          <div className="p-6 bg-zinc-900/60 border border-zinc-800 rounded-xl space-y-4">
            <div className="flex items-center justify-between">
              <h3 className="text-base font-semibold text-zinc-100 flex items-center gap-2">
                <Activity className="h-5 w-5 text-sky-400" />
                Backend Process Diagnostics
              </h3>
              <Badge variant="success">Online</Badge>
            </div>

            <div className="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-3 pt-2">
              <div className="p-3 bg-zinc-950/60 border border-zinc-800 rounded-lg space-y-1">
                <span className="text-[11px] font-medium text-zinc-500 uppercase tracking-wider block">
                  Host Machine
                </span>
                <span className="text-xs text-zinc-200 font-mono font-medium flex items-center gap-1.5">
                  <Server className="h-3.5 w-3.5 text-zinc-400" />
                  {sysInfo?.machineName || 'localhost'}
                </span>
              </div>

              <div className="p-3 bg-zinc-950/60 border border-zinc-800 rounded-lg space-y-1">
                <span className="text-[11px] font-medium text-zinc-500 uppercase tracking-wider block">
                  Process Memory
                </span>
                <span className="text-xs text-sky-400 font-mono font-semibold flex items-center gap-1.5">
                  <HardDrive className="h-3.5 w-3.5" />
                  {formatBytes(sysInfo?.workingSetBytes)}
                </span>
              </div>

              <div className="p-3 bg-zinc-950/60 border border-zinc-800 rounded-lg space-y-1">
                <span className="text-[11px] font-medium text-zinc-500 uppercase tracking-wider block">
                  Core Runtime
                </span>
                <span className="text-xs text-zinc-200 font-mono">
                  {sysInfo?.frameworkDescription || '.NET 10.0'}
                </span>
              </div>

              <div className="p-3 bg-zinc-950/60 border border-zinc-800 rounded-lg space-y-1">
                <span className="text-[11px] font-medium text-zinc-500 uppercase tracking-wider block">
                  Process Uptime
                </span>
                <span className="text-xs text-emerald-400 font-mono flex items-center gap-1.5">
                  <Clock className="h-3.5 w-3.5" />
                  {formatUptime(sysInfo?.uptime)}
                </span>
              </div>
            </div>

            <div className="p-3 bg-zinc-950/40 border border-zinc-800 rounded-lg font-mono text-[11px] text-zinc-400">
              <span className="text-zinc-500">Operating System: </span>
              {sysInfo?.osDescription || 'Linux (Container)'}
            </div>
          </div>

          {/* PostgreSQL Storage Information */}
          <div className="p-6 bg-zinc-900/60 border border-zinc-800 rounded-xl space-y-4">
            <h3 className="text-base font-semibold text-zinc-100 flex items-center gap-2">
              <Database className="h-5 w-5 text-sky-400" />
              PostgreSQL Storage Architecture
            </h3>
            <p className="text-xs text-zinc-400 leading-relaxed">
              ControlPlane persists inventory, snapshots, adapter credentials, and audit records in PostgreSQL (<code>controlplane</code> schema) with lease-coordinated background workers across replicas.
            </p>

            <div className="p-4 bg-zinc-950/80 border border-zinc-800 rounded-lg space-y-2 text-xs">
              <div className="flex items-center justify-between text-zinc-300">
                <span className="font-medium">Active Database Provider:</span>
                <span className="font-mono text-sky-400">PostgreSQL</span>
              </div>
              <div className="flex items-center justify-between text-zinc-300">
                <span className="font-medium">Worker Lease Coordination:</span>
                <span className="font-mono text-emerald-400">cluster_leases</span>
              </div>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}
