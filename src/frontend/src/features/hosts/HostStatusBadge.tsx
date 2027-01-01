import { Server, Box, Layers, AlertTriangle, ArrowUpCircle, Cpu, Network, Shield, Router, Wifi, CheckCircle, AlertCircle, Clock, PowerOff } from 'lucide-react'
import { Badge } from '../../components/ui/badge'
import { isNewerVersion } from '../../lib/semver'
import type { AgentState, HardwareHealthStatus, WindowsLicenseSummary } from '../../api/hosts'

export function TargetTypeBadge({ type }: { type: string }) {
  switch (type?.toLowerCase()) {
    case 'baremetal':
    case 'physical':
      return (
        <span className="inline-flex items-center gap-1 text-xs font-medium text-zinc-300 bg-zinc-800/60 px-2 py-0.5 rounded border border-zinc-700/50">
          <Server className="h-3 w-3 text-zinc-400" />
          Bare-Metal
        </span>
      )
    case 'proxmox_node':
    case 'hypervisor':
      return (
        <span className="inline-flex items-center gap-1 text-xs font-medium text-purple-300 bg-purple-950/40 px-2 py-0.5 rounded border border-purple-800/40">
          <Server className="h-3 w-3 text-purple-400" />
          Proxmox VE Host
        </span>
      )
    case 'k8s_node':
    case 'kubernetes_node':
      return (
        <span className="inline-flex items-center gap-1 text-xs font-medium text-sky-300 bg-sky-950/40 px-2 py-0.5 rounded border border-sky-800/40">
          <Cpu className="h-3 w-3 text-sky-400" />
          Kubernetes Node
        </span>
      )
    case 'proxmox_vm':
    case 'proxmox_qemu':
      return (
        <span className="inline-flex items-center gap-1 text-xs font-medium text-purple-300 bg-purple-950/40 px-2 py-0.5 rounded border border-purple-800/40">
          <Box className="h-3 w-3 text-purple-400" />
          Proxmox VM
        </span>
      )
    case 'proxmox_lxc':
      return (
        <span className="inline-flex items-center gap-1 text-xs font-medium text-sky-300 bg-sky-950/40 px-2 py-0.5 rounded border border-sky-800/40">
          <Layers className="h-3 w-3 text-sky-400" />
          Proxmox LXC
        </span>
      )
    case 'switch':
      return (
        <span className="inline-flex items-center gap-1 text-xs font-medium text-cyan-300 bg-cyan-950/40 px-2 py-0.5 rounded border border-cyan-800/40">
          <Network className="h-3 w-3 text-cyan-400" />
          Switch
        </span>
      )
    case 'access_point':
      return (
        <span className="inline-flex items-center gap-1 text-xs font-medium text-sky-300 bg-sky-950/40 px-2 py-0.5 rounded border border-sky-800/40">
          <Wifi className="h-3 w-3 text-sky-400" />
          Access Point
        </span>
      )
    case 'gateway':
      return (
        <span className="inline-flex items-center gap-1 text-xs font-medium text-emerald-300 bg-emerald-950/40 px-2 py-0.5 rounded border border-emerald-800/40">
          <Router className="h-3 w-3 text-emerald-400" />
          Gateway
        </span>
      )
    case 'firewall':
      return (
        <span className="inline-flex items-center gap-1 text-xs font-medium text-amber-300 bg-amber-950/40 px-2 py-0.5 rounded border border-amber-800/40">
          <Shield className="h-3 w-3 text-amber-400" />
          Firewall
        </span>
      )
    case 'network_device':
    case 'appliance':
      return (
        <span className="inline-flex items-center gap-1 text-xs font-medium text-teal-300 bg-teal-950/40 px-2 py-0.5 rounded border border-teal-800/40">
          <Network className="h-3 w-3 text-teal-400" />
          Network Device
        </span>
      )
    default:
      return (
        <span className="inline-flex items-center gap-1 text-xs font-medium text-zinc-400 bg-zinc-800/40 px-2 py-0.5 rounded">
          {type}
        </span>
      )
  }
}

export function OsBadge({ osFamily }: { osFamily: string }) {
  const normalized = osFamily.toLowerCase()
  if (normalized.includes('debian')) {
    return <Badge variant="destructive" className="bg-rose-950/30 text-rose-300 border-rose-800/40 font-mono text-[11px]">Debian</Badge>
  }
  if (normalized.includes('ubuntu')) {
    return <Badge variant="warning" className="bg-orange-950/30 text-orange-300 border-orange-800/40 font-mono text-[11px]">Ubuntu</Badge>
  }
  if (normalized.includes('rhel') || normalized.includes('rocky') || normalized.includes('fedora')) {
    return <Badge variant="info" className="bg-blue-950/30 text-blue-300 border-blue-800/40 font-mono text-[11px]">RHEL / Rocky</Badge>
  }
  if (normalized.includes('windows')) {
    return <Badge variant="info" className="bg-sky-950/30 text-sky-300 border-sky-800/40 font-mono text-[11px]">Windows</Badge>
  }
  if (normalized.includes('bsd') || normalized.includes('freebsd')) {
    return <Badge variant="warning" className="bg-amber-950/30 text-amber-300 border-amber-800/40 font-mono text-[11px]">FreeBSD</Badge>
  }
  if (normalized.includes('unifi')) {
    return <Badge variant="info" className="bg-cyan-950/30 text-cyan-300 border-cyan-800/40 font-mono text-[11px]">UniFi OS</Badge>
  }
  return <Badge variant="outline" className="font-mono text-[11px]">{osFamily}</Badge>
}

function checkIsOnline(agent: AgentState): boolean {
  if (agent.isOnline !== undefined) return agent.isOnline
  if (!agent.lastSeenAt) return false
  return Date.now() - new Date(agent.lastSeenAt).getTime() < 60 * 1000
}

export function AgentStatusBadge({
  agent,
  targetVersion,
}: {
  agent: AgentState
  targetVersion?: string | null
}) {
  if (!agent.installed) {
    return (
      <Badge variant="outline" className="text-zinc-500 border-dashed border-zinc-700">
        No Agent
      </Badge>
    )
  }

  const isOnline = checkIsOnline(agent)
  const isOutdated = isNewerVersion(targetVersion, agent.version)

  if (isOnline) {
    return (
      <div className="inline-flex items-center gap-1.5 flex-wrap">
        <Badge variant="success" dot>
          Online {agent.version ? `(v${agent.version.replace(/^v/, '')})` : ''}
        </Badge>
        {isOutdated && (
          <span className="inline-flex items-center gap-1 text-[10px] font-medium text-amber-300 bg-amber-950/60 px-1.5 py-0.5 rounded-md border border-amber-700/50">
            <ArrowUpCircle className="w-2.5 h-2.5 text-amber-400" />
            v{targetVersion?.replace(/^v/, '')} avail
          </span>
        )}
      </div>
    )
  }

  return (
    <Badge variant="default" dot className="text-zinc-400 border-zinc-800">
      Offline
    </Badge>
  )
}

export function RebootBadge({ pending }: { pending?: boolean | null }) {
  if (!pending) return null
  return (
    <span className="inline-flex items-center gap-1 text-[11px] font-semibold text-amber-300 bg-amber-950/80 px-2 py-0.5 rounded-full border border-amber-600/60 shadow-xs shadow-amber-900/40">
      <AlertTriangle className="h-3 w-3 text-amber-400 shrink-0" />
      Reboot Pending
    </span>
  )
}

export function UpdatesBadge({ count }: { count?: number | null }) {
  if (count == null || isNaN(count) || count <= 0) return null
  return (
    <span className="inline-flex items-center gap-1 text-[11px] font-medium text-sky-300 bg-sky-950/60 px-2 py-0.5 rounded-full border border-sky-700/50">
      <ArrowUpCircle className="h-3 w-3 text-sky-400 shrink-0" />
      {count} {count === 1 ? 'update' : 'updates'}
    </span>
  )
}

export function HardwareHealthBadge({
  status,
  alerts,
}: {
  status?: HardwareHealthStatus | null
  alerts?: string[] | null
}) {
  if (!status || status === 'Unknown') return null

  if (status === 'Ok') {
    return (
      <span
        className="inline-flex items-center gap-1 text-[11px] font-medium text-emerald-400 bg-emerald-950/40 px-2 py-0.5 rounded-full border border-emerald-800/40"
        title="Hardware Health: OK"
      >
        <CheckCircle className="h-3 w-3 text-emerald-400 shrink-0" />
        Hardware OK
      </span>
    )
  }

  if (status === 'Critical') {
    const alertTooltip = alerts && alerts.length > 0 ? alerts.join('; ') : 'Critical hardware fault detected'
    return (
      <span
        className="inline-flex items-center gap-1 text-[11px] font-semibold text-rose-300 bg-rose-950/80 px-2 py-0.5 rounded-full border border-rose-600/60 shadow-xs shadow-rose-900/40"
        title={alertTooltip}
      >
        <AlertCircle className="h-3 w-3 text-rose-400 shrink-0" />
        Hardware Critical {alerts && alerts.length > 0 ? `(${alerts.length})` : ''}
      </span>
    )
  }

  // Warning / Degraded
  const alertTooltip = alerts && alerts.length > 0 ? alerts.join('; ') : 'Hardware warning or degraded component'
  return (
    <span
      className="inline-flex items-center gap-1 text-[11px] font-medium text-amber-300 bg-amber-950/60 px-2 py-0.5 rounded-full border border-amber-600/50"
      title={alertTooltip}
    >
      <AlertTriangle className="h-3 w-3 text-amber-400 shrink-0" />
      Hardware Warning {alerts && alerts.length > 0 ? `(${alerts.length})` : ''}
    </span>
  )
}

/**
 * Compact semantic pill for a Proxmox VE guest's live power status
 * ('running' | 'stopped' | 'paused' | ...). Renders nothing when the status
 * is unknown so list views stay uncluttered for hosts without Proxmox vitals.
 *
 * `hideRunning` suppresses the emerald "Running" pill in dense list views —
 * running guests already carry telemetry badges there; the details drawer
 * shows the full state.
 */
export function ProxmoxPowerStateBadge({
  status,
  hideRunning = false,
}: {
  status?: string | null
  hideRunning?: boolean
}) {
  if (!status) return null
  const normalized = status.toLowerCase()

  if (normalized === 'running' || normalized === 'on') {
    if (hideRunning) return null
    return (
      <span
        className="inline-flex items-center gap-1 text-[11px] font-medium text-emerald-300 bg-emerald-950/40 px-2 py-0.5 rounded-full border border-emerald-800/40"
        title="Proxmox guest power state: running"
      >
        <span className="w-1.5 h-1.5 rounded-full bg-emerald-400 shrink-0" />
        Running
      </span>
    )
  }

  if (normalized === 'stopped' || normalized === 'off') {
    return (
      <span
        className="inline-flex items-center gap-1 text-[11px] font-semibold text-zinc-300 bg-zinc-800 px-2 py-0.5 rounded-full border border-zinc-600/60"
        title="Proxmox guest is powered off — start it from the power controls"
      >
        <PowerOff className="h-3 w-3 text-zinc-400 shrink-0" />
        Stopped
      </span>
    )
  }

  // Paused / suspended / any other non-running state
  const label = status.charAt(0).toUpperCase() + status.slice(1)
  return (
    <span
      className="inline-flex items-center gap-1 text-[11px] font-medium text-amber-300 bg-amber-950/60 px-2 py-0.5 rounded-full border border-amber-600/50"
      title={`Proxmox guest power state: ${status}`}
    >
      <AlertTriangle className="h-3 w-3 text-amber-400 shrink-0" />
      {label}
    </span>
  )
}

export function WindowsLicenseBadge({
  license,
  onClick,
}: {
  license?: WindowsLicenseSummary | null
  onClick?: () => void
}) {
  if (!license || !license.isEvaluation) return null

  // Mirror the agent's evaluation-only thresholds: a verified 0 rearms is only
  // critical near expiry (the grace period would run out with no budget to reset
  // it). An eval host far from expiry with 0 rearms is neutral, and an unknown
  // (null) count is never treated as exhausted.
  const rearmsKnown = typeof license.rearmsRemaining === 'number'
  const rearmsZero = rearmsKnown && license.rearmsRemaining === 0
  const hasGrace = license.gracePeriodMinutes > 0
  // gracePeriodMinutes == 0 means the grace period has fully run out, so the
  // evaluation license is EXPIRED. It must alert even when hasGrace is false —
  // gating purely on hasGrace renders an expired eval host as neutral.
  const isExpired = license.daysRemaining <= 0

  const isCritical =
    license.isCritical ||
    isExpired ||
    (hasGrace && (license.daysRemaining <= 3 || (rearmsZero && license.daysRemaining <= 14)))
  const isWarning =
    license.isExpiringSoon || isExpired || (hasGrace && license.daysRemaining <= 14)

  let badgeVariant = 'border-zinc-700/60 text-zinc-300 bg-zinc-800/40'
  let icon = <Clock className="h-3 w-3 text-zinc-400 shrink-0" />
  const rearmsLabel = rearmsKnown ? `${license.rearmsRemaining} rearms left` : 'rearms unknown'
  let label = `${license.daysRemaining}d eval (${rearmsLabel})`

  if (isCritical) {
    badgeVariant = 'border-rose-600/60 text-rose-300 bg-rose-950/80 shadow-xs shadow-rose-900/40 font-semibold'
    icon = <AlertCircle className="h-3 w-3 text-rose-400 shrink-0" />
    if (license.daysRemaining <= 0) {
      // Out of grace: say "Expired" whatever the rearm budget shows.
      label = rearmsZero ? 'License Expired (0 rearms left)' : 'License Expired'
    } else if (rearmsZero && license.daysRemaining <= 14) {
      label = `License Expiring (${license.daysRemaining}d, 0 rearms left)`
    } else {
      label = `License Expiring (${license.daysRemaining}d, ${rearmsLabel})`
    }
  } else if (isWarning) {
    badgeVariant = 'border-amber-600/50 text-amber-300 bg-amber-950/60 font-medium'
    icon = <AlertTriangle className="h-3 w-3 text-amber-400 shrink-0" />
    label = `License Expiring (${license.daysRemaining}d, ${rearmsLabel})`
  }

  const tooltip = `Windows Server Evaluation: ${license.daysRemaining} days remaining (${license.gracePeriodMinutes} mins). Rearms left: ${rearmsKnown ? license.rearmsRemaining : 'unknown'}.${license.expirationDate ? ` Expires: ${new Date(license.expirationDate).toLocaleString()}` : ''}${license.error ? ` Warning: ${license.error}` : ''}`

  return (
    <span
      className={`inline-flex items-center gap-1 text-[11px] px-2 py-0.5 rounded-full border ${badgeVariant} ${onClick ? 'cursor-pointer hover:brightness-110 transition-all' : ''}`}
      title={tooltip}
      onClick={onClick}
      role={onClick ? 'button' : undefined}
    >
      {icon}
      <span>{label}</span>
    </span>
  )
}

