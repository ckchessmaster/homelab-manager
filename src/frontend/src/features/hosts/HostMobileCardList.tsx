import React from 'react'
import type { Host } from '../../api/hosts'
import type { JobSummary } from '../../api/jobs'
import type { SecurityAssetSummaryDto } from '../../api/security'
import { AssetSecurityBadges } from '../security/SecuritySeverityBadge'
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
import {
  MoreVertical,
  Eye,
  Pencil,
  RotateCcw,
  Sparkles,
  Terminal,
  Trash2,
  Copy,
  Check,
  GitFork,
  Camera,
  ShieldAlert,
  Power,
  PowerOff,
  Square,
  RefreshCw,
} from 'lucide-react'
import { isJobAwaitingApproval } from '../orchestration/usePendingApprovals'
import {
  DropdownMenu,
  DropdownMenuTrigger,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuLabel,
} from '../../components/ui/dropdown-menu'
import { isProxmoxHost, isProxmoxGuest, isProxmoxLxc, type ProxmoxPowerAction } from '../../api/hosts'

interface HostMobileCardListProps {
  hosts: Host[]
  selectedHostIds: Set<string>
  onToggleSelect: (hostId: string) => void
  onInspect: (host: Host) => void
  onEdit: (host: Host) => void
  onDelete: (host: Host) => void
  onReboot: (host: Host) => void
  onOpenTerminal: (host: Host) => void
  onTriggerUpdate: (host: Host) => void
  onOpenSnapshots: (host: Host) => void
  onViewDag: (job: JobSummary) => void
  activeJobsByHost: Map<string, JobSummary>
  copiedIp: string | null
  onCopyIp: (ip: string, e: React.MouseEvent) => void
  isAdmin: boolean
  isOperator: boolean
  /** Optional shared security asset summaries index (keyed by host id). */
  securityByHost?: Map<string, SecurityAssetSummaryDto>
  /** Opens the shared Proxmox guest power confirmation flow (HostTable-owned). */
  onProxmoxPower?: (host: Host, action: ProxmoxPowerAction) => void
}

export function HostMobileCardList({
  hosts,
  selectedHostIds,
  onToggleSelect,
  onInspect,
  onEdit,
  onDelete,
  onReboot,
  onOpenTerminal,
  onTriggerUpdate,
  onOpenSnapshots,
  onViewDag,
  activeJobsByHost,
  copiedIp,
  onCopyIp,
  isAdmin,
  isOperator,
  securityByHost,
  onProxmoxPower,
}: HostMobileCardListProps) {
  return (
    <div className="space-y-3 md:hidden" data-testid="host-mobile-cards">
      {hosts.map((host) => {
        const activeJob = activeJobsByHost.get(host.id)
        const isSelected = selectedHostIds.has(host.id)
        const proxmoxPowerStatus = isProxmoxGuest(host) ? host.proxmox?.status ?? null : null
        const hasProxmoxPowerBadge =
          Boolean(proxmoxPowerStatus) &&
          !['running', 'on'].includes(proxmoxPowerStatus!.toLowerCase())

        return (
          <div
            key={host.id}
            onClick={() => onInspect(host)}
            className={`p-3.5 rounded-xl border transition-all cursor-pointer space-y-2.5 active:bg-zinc-800/60 shadow-xs ${
              isSelected
                ? 'bg-zinc-900 border-sky-500/50'
                : 'bg-zinc-900/60 border-zinc-800/80 hover:border-zinc-700/80'
            }`}
          >
            {/* Header: Checkbox, Hostname, Target type, and Kebab menu */}
            <div className="flex items-center justify-between gap-2">
              <div className="flex items-center gap-2.5 min-w-0">
                <input
                  type="checkbox"
                  aria-label={`Select ${host.hostname}`}
                  checked={isSelected}
                  onChange={() => onToggleSelect(host.id)}
                  onClick={(e) => e.stopPropagation()}
                  className="rounded border-zinc-700 bg-zinc-900 text-emerald-500 focus:ring-emerald-500/20 cursor-pointer h-4.5 w-4.5 shrink-0"
                />
                <div className="min-w-0">
                  <div className="flex items-center gap-1.5 flex-wrap">
                    <span className="font-semibold text-zinc-100 text-sm truncate">
                      {host.hostname}
                    </span>
                    <TargetTypeBadge type={host.targetType} />
                  </div>
                  {host.friendlyName && (
                    <div className="text-[11px] text-zinc-400 truncate">
                      {host.friendlyName}
                    </div>
                  )}
                </div>
              </div>

              {/* Kebab Action Menu */}
              <div onClick={(e) => e.stopPropagation()} className="shrink-0">
                <DropdownMenu>
                  <DropdownMenuTrigger asChild>
                    <button
                      type="button"
                      className="p-2 text-zinc-400 hover:text-zinc-100 hover:bg-zinc-800 rounded-lg min-w-[40px] min-h-[40px] flex items-center justify-center transition-colors cursor-pointer"
                      aria-label={`Actions for ${host.hostname}`}
                    >
                      <MoreVertical className="w-4.5 h-4.5" />
                    </button>
                  </DropdownMenuTrigger>
                  <DropdownMenuContent align="right" className="w-48">
                    <DropdownMenuLabel className="text-xs text-zinc-400">
                      Node Operations
                    </DropdownMenuLabel>
                    <DropdownMenuItem
                      onClick={() => onInspect(host)}
                      className="gap-2 text-xs"
                    >
                      <Eye className="w-3.5 h-3.5 text-zinc-400" />
                      View Details
                    </DropdownMenuItem>

                    {isOperator && (
                      <>
                        <DropdownMenuItem
                          onClick={() => onOpenTerminal(host)}
                          className="gap-2 text-xs"
                        >
                          <Terminal className="w-3.5 h-3.5 text-sky-400" />
                          Open Terminal
                        </DropdownMenuItem>
                        <DropdownMenuItem
                          onClick={() => onTriggerUpdate(host)}
                          className="gap-2 text-xs text-sky-400"
                        >
                          <Sparkles className="w-3.5 h-3.5" />
                          Trigger Upgrade DAG
                        </DropdownMenuItem>
                        <DropdownMenuItem
                          onClick={() => onReboot(host)}
                          className="gap-2 text-xs text-amber-400"
                        >
                          <RotateCcw className="w-3.5 h-3.5" />
                          Reboot Node
                        </DropdownMenuItem>
                      </>
                    )}

                    {isProxmoxHost(host) && (
                      <DropdownMenuItem
                        onClick={() => onOpenSnapshots(host)}
                        className="gap-2 text-xs"
                      >
                        <Camera className="w-3.5 h-3.5 text-purple-400" />
                        Snapshots
                      </DropdownMenuItem>
                    )}

                    {isProxmoxGuest(host) && onProxmoxPower && (
                      <>
                        <DropdownMenuSeparator />
                        <DropdownMenuLabel className="text-xs text-zinc-400">
                          Proxmox Power
                        </DropdownMenuLabel>
                        <DropdownMenuItem
                          disabled={!isOperator}
                          onClick={() => onProxmoxPower(host, 'start')}
                          className="gap-2 text-xs min-h-[44px] text-emerald-400"
                        >
                          <Power className="w-3.5 h-3.5" />
                          Start Guest
                        </DropdownMenuItem>
                        <DropdownMenuItem
                          disabled={!isOperator}
                          onClick={() => onProxmoxPower(host, 'shutdown')}
                          className="gap-2 text-xs min-h-[44px] text-amber-400"
                        >
                          <PowerOff className="w-3.5 h-3.5" />
                          Graceful Shutdown
                        </DropdownMenuItem>
                        <DropdownMenuItem
                          disabled={!isOperator}
                          onClick={() => onProxmoxPower(host, 'reboot')}
                          className="gap-2 text-xs min-h-[44px] text-sky-400"
                        >
                          <RotateCcw className="w-3.5 h-3.5" />
                          Graceful Reboot
                        </DropdownMenuItem>
                        <DropdownMenuItem
                          disabled={!isOperator}
                          onClick={() => onProxmoxPower(host, 'stop')}
                          className="gap-2 text-xs min-h-[44px] text-rose-400"
                        >
                          <Square className="w-3.5 h-3.5" />
                          Force Stop
                        </DropdownMenuItem>
                        {!isProxmoxLxc(host) && (
                          <DropdownMenuItem
                            disabled={!isOperator}
                            onClick={() => onProxmoxPower(host, 'reset')}
                            className="gap-2 text-xs min-h-[44px] text-rose-400"
                          >
                            <RefreshCw className="w-3.5 h-3.5" />
                            Hard Reset (QEMU)
                          </DropdownMenuItem>
                        )}
                      </>
                    )}

                    {isAdmin && (
                      <>
                        <DropdownMenuSeparator />
                        <DropdownMenuItem
                          onClick={() => onEdit(host)}
                          className="gap-2 text-xs"
                        >
                          <Pencil className="w-3.5 h-3.5 text-zinc-400" />
                          Edit Host
                        </DropdownMenuItem>
                        <DropdownMenuItem
                          onClick={() => onDelete(host)}
                          className="gap-2 text-xs text-rose-400 hover:text-rose-300"
                        >
                          <Trash2 className="w-3.5 h-3.5" />
                          Delete Host
                        </DropdownMenuItem>
                      </>
                    )}
                  </DropdownMenuContent>
                </DropdownMenu>
              </div>
            </div>

            {/* Network, OS & Agent status */}
            <div className="flex items-center justify-between gap-2 text-xs pt-1 border-t border-zinc-800/60 flex-wrap">
              <div className="flex items-center gap-1.5 min-w-0">
                <span className="font-mono text-zinc-300 text-xs">
                  {host.ipAddress}
                </span>
                <button
                  type="button"
                  onClick={(e) => onCopyIp(host.ipAddress, e)}
                  className="p-1 rounded text-zinc-400 hover:text-zinc-200 transition-colors min-w-[28px] min-h-[28px] flex items-center justify-center"
                  title="Copy IP"
                  aria-label="Copy IP address"
                >
                  {copiedIp === host.ipAddress ? (
                    <Check className="h-3.5 w-3.5 text-emerald-400" />
                  ) : (
                    <Copy className="h-3.5 w-3.5" />
                  )}
                </button>
                <OsBadge osFamily={host.osFamily} />
                <AssetSecurityBadges summary={securityByHost?.get(host.id)} />
              </div>

              <AgentStatusBadge agent={host.agent} />
            </div>

            {/* Prominent power-on for stopped/paused Proxmox guests (Operator+, ≥44px touch target) */}
            {hasProxmoxPowerBadge && isOperator && onProxmoxPower && (
              <button
                type="button"
                onClick={(e) => {
                  e.stopPropagation()
                  onProxmoxPower(host, 'start')
                }}
                className="w-full min-h-[44px] flex items-center justify-center gap-2 rounded-lg border border-emerald-700/60 bg-emerald-950/50 text-emerald-300 text-xs font-semibold hover:bg-emerald-900/60 transition-colors cursor-pointer"
                data-testid={`start-proxmox-${host.id}`}
              >
                <Power className="h-4 w-4" />
                Start {isProxmoxLxc(host) ? 'LXC' : 'VM'}
              </button>
            )}

            {/* Vitals, Flags & Active DAG */}
            <div className="flex items-center justify-between gap-2 pt-1">
              <div className="flex items-center gap-1.5 flex-wrap">
                <HostVitalsBadge vitals={host.vitals} />
                <ProxmoxPowerStateBadge status={proxmoxPowerStatus} hideRunning />
                <HardwareHealthBadge
                  status={host.hardwareHealth || host.vitals?.hardwareHealth}
                  alerts={host.hardwareAlerts || host.vitals?.hardwareAlerts}
                />
                {host.agent?.pendingReboot && <RebootBadge pending={true} />}
                {Boolean(host.agent?.upgradablePackagesCount) && (
                  <UpdatesBadge count={host.agent?.upgradablePackagesCount} />
                )}
                <WindowsLicenseBadge license={host.windowsLicense} />
              </div>

              {activeJob && (
                isJobAwaitingApproval(activeJob) ? (
                  <button
                    type="button"
                    onClick={(e) => {
                      e.stopPropagation()
                      onViewDag(activeJob)
                    }}
                    className="inline-flex items-center gap-1 px-2 py-0.5 rounded-full text-[10px] font-semibold bg-amber-500/20 text-amber-300 border border-amber-500/40 hover:bg-amber-500/30 transition-colors animate-pulse shrink-0 cursor-pointer shadow-xs shadow-amber-950/30"
                    title={`Approval Required: ${activeJob.activeStep || activeJob.status}. Tap to review.`}
                  >
                    <ShieldAlert className="w-2.5 h-2.5 text-amber-400" />
                    Awaiting Approval
                  </button>
                ) : (
                  <button
                    type="button"
                    onClick={(e) => {
                      e.stopPropagation()
                      onViewDag(activeJob)
                    }}
                    className="inline-flex items-center gap-1 px-2 py-0.5 rounded-full text-[10px] font-semibold bg-sky-500/15 text-sky-400 border border-sky-500/30 hover:bg-sky-500/25 transition-colors animate-pulse shrink-0 cursor-pointer"
                    title={`Active DAG: ${activeJob.activeStep || activeJob.status}. Tap to view DAG Canvas.`}
                  >
                    <GitFork className="w-2.5 h-2.5" />
                    DAG Active
                  </button>
                )
              )}
            </div>
          </div>
        )
      })}
    </div>
  )
}
