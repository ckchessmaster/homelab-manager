import {
  Sheet,
  SheetHeader,
  SheetTitle,
  SheetDescription,
  SheetBody,
  SheetFooter,
} from '../../components/ui/sheet'
import { Button } from '../../components/ui/button'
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
import { useHostVitals } from './useHosts'
import { HardwareInventoryTab } from './HardwareInventoryTab'
import { ConfirmProxmoxPowerModal } from './ConfirmProxmoxPowerModal'
import { ProxmoxTaskBanner } from './ProxmoxTaskBanner'
import { useProxmoxTaskTracker } from './useProxmoxTaskTracker'
import { useSecurityAssetSummaries } from '../security/useSecurityAudit'
import { buildSecurityAssetIndex } from '../../api/security'
import { RearmLicenseModal } from './RearmLicenseModal'
import {
  Server,
  Shield,
  Network,
  Calendar,
  Copy,
  Check,
  Pencil,
  Sparkles,
  RotateCcw,
  ExternalLink,
  Cpu,
  Layers,
  Fan,
  Radio,
  ArrowRight,
  AlertTriangle,
  HardDrive,
  KeyRound,
  Clock,
} from 'lucide-react'
import { useState } from 'react'
import type { Host } from '../../api/hosts'
import { isProxmoxGuest, isProxmoxLxc, type ProxmoxPowerAction } from '../../api/hosts'
import {
  useIdracPowerActionByIp,
  useIdracInstances,
  useIdracIdentifyByIp,
} from '../adapters/idrac/useIdrac'
import { ConfirmBmcPowerModal } from '../adapters/idrac/ConfirmBmcPowerModal'
import { BmcFanControlModal } from '../adapters/idrac/BmcFanControlModal'
import { HostAuthRotationDialog } from '../security/HostAuthRotationDialog'
import { RoleGate } from '../auth/RoleGate'

export interface HostDetailsModalProps {
  host: Host | null
  open: boolean
  onClose: () => void
  onEdit?: (host: Host) => void
  onAdopt?: (host: Host) => void
  onTriggerUpdate?: (host: Host) => void
  onReboot?: (host: Host) => void
}

export function HostDetailsModal({
  host,
  open,
  onClose,
  onEdit,
  onAdopt,
  onTriggerUpdate,
  onReboot,
}: HostDetailsModalProps) {
  const [copied, setCopied] = useState(false)
  const [powerModalConfig, setPowerModalConfig] = useState<{
    open: boolean
    action: string
    label: string
  } | null>(null)
  const [fanModalOpen, setFanModalOpen] = useState(false)
  const [isBlinking, setIsBlinking] = useState(false)
  const [rebootConfirmOpen, setRebootConfirmOpen] = useState(false)
  const [rearmModalOpen, setRearmModalOpen] = useState(false)
  // Agent auth token lifecycle dialog (Hosts → host details → Agent Auth).
  const [authDialogOpen, setAuthDialogOpen] = useState(false)
  const [activeTab, setActiveTab] = useState<'overview' | 'hardware'>('overview')
  // Proxmox guest power action awaiting confirmation + bounded task tracker
  // (scoped to the host ID string so 10s list refetches never wipe the banner).
  const [proxmoxPowerAction, setProxmoxPowerAction] = useState<ProxmoxPowerAction | null>(null)
  const proxmoxTracker = useProxmoxTaskTracker(host?.id)

  const bmcPowerMutation = useIdracPowerActionByIp()
  const bmcIdentifyMutation = useIdracIdentifyByIp()
  const { data: idracInstances } = useIdracInstances()
  const { data: liveVitals } = useHostVitals(host?.id)

  // Shared security asset summaries (single cached fetch) for the security section.
  const { data: securitySummaries } = useSecurityAssetSummaries()
  const securityByAsset = buildSecurityAssetIndex(securitySummaries?.assets)
  const hostSecurity = host ? securityByAsset.get(host.id) : undefined

  if (!host) return null

  // A null rearm count means Windows CIM never reported one; that is NOT the same
  // as a verified 0 (exhausted). Only a verified 0 disables the rearm action.
  const licenseRearms = host.windowsLicense?.rearmsRemaining ?? null
  const rearmsKnown = typeof licenseRearms === 'number'
  const rearmsExhausted = rearmsKnown && (licenseRearms as number) <= 0

  const linkedBmcInstance = Array.isArray(idracInstances)
    ? idracInstances.find(
        (inst) =>
          inst.hostId === host.id ||
          (inst.hostnameOrIp &&
            (inst.hostnameOrIp === host.ipAddress || inst.hostnameOrIp === host.hostname))
      )
    : undefined

  const handleCopyIp = () => {
    navigator.clipboard.writeText(host.ipAddress)
    setCopied(true)
    setTimeout(() => setCopied(false), 2000)
  }

  const handleBlinkLed = async () => {
    setIsBlinking(true)
    try {
      await bmcIdentifyMutation.mutateAsync({
        hostId: host.id,
        idracIp:
          host.idrac?.ipAddress ||
          linkedBmcInstance?.hostnameOrIp ||
          linkedBmcInstance?.bmcUrl ||
          undefined,
        state: 'Blink',
        durationSeconds: 15,
      })
      setTimeout(() => setIsBlinking(false), 15000)
    } catch {
      setIsBlinking(false)
    }
  }

  const handleRebootClick = () => {
    if (onReboot) {
      setRebootConfirmOpen(false)
      onClose()
      onReboot(host)
    }
  }

  return (
    <>
      <Sheet open={open} onClose={onClose} width="sm:w-[560px]">
        <SheetHeader onClose={onClose}>
          <div className="flex items-center justify-between gap-3">
            <div className="flex items-center gap-2.5 min-w-0">
              <SheetTitle>{host.hostname}</SheetTitle>
              <TargetTypeBadge type={host.targetType} />
            </div>
          </div>
          <SheetDescription>
            Hardware & agent telemetry inspector
          </SheetDescription>
        </SheetHeader>

        <SheetBody>
          {/* Top Summary Banner */}
          <div className="flex flex-wrap items-center justify-between gap-3 p-3.5 bg-zinc-950/60 border border-zinc-800 rounded-xl">
            <div className="flex items-center gap-2">
              <span className="font-mono text-xs text-zinc-100 font-medium">
                {host.ipAddress}
              </span>
              <button
                onClick={handleCopyIp}
                className="p-1 rounded text-zinc-400 hover:text-zinc-100 hover:bg-zinc-800 transition-colors cursor-pointer"
                title="Copy IP"
              >
                {copied ? (
                  <Check className="h-3.5 w-3.5 text-emerald-400" />
                ) : (
                  <Copy className="h-3.5 w-3.5" />
                )}
              </button>
              <OsBadge osFamily={host.osFamily} />
            </div>

            <div className="flex items-center gap-2">
              <HardwareHealthBadge
                status={host.hardwareHealth || host.vitals?.hardwareHealth}
                alerts={host.hardwareAlerts || host.vitals?.hardwareAlerts}
              />
              <AgentStatusBadge agent={host.agent} />
              <RebootBadge pending={host.agent.pendingReboot} />
              <UpdatesBadge count={host.agent.upgradablePackagesCount} />
              <WindowsLicenseBadge license={host.windowsLicense} onClick={() => setRearmModalOpen(true)} />
            </div>
          </div>

          {/* Navigation Tab Bar */}
          <div className="flex items-center gap-1 border-b border-zinc-800 pb-1">
            <button
              type="button"
              onClick={() => setActiveTab('overview')}
              className={`px-3 py-1.5 rounded-lg text-xs font-medium transition-colors cursor-pointer ${
                activeTab === 'overview'
                  ? 'bg-zinc-800 text-zinc-100 font-semibold shadow-xs'
                  : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-900/60'
              }`}
            >
              Overview & Topology
            </button>
            <button
              type="button"
              onClick={() => setActiveTab('hardware')}
              className={`px-3 py-1.5 rounded-lg text-xs font-medium transition-colors flex items-center gap-1.5 cursor-pointer ${
                activeTab === 'hardware'
                  ? 'bg-zinc-800 text-zinc-100 font-semibold shadow-xs'
                  : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-900/60'
              }`}
            >
              <HardDrive className="w-3.5 h-3.5 text-sky-400" />
              <span>Hardware & Disks</span>
              {Boolean(host.hardwareAlerts && host.hardwareAlerts.length > 0) && (
                <span className="w-2 h-2 rounded-full bg-amber-400 animate-pulse" />
              )}
            </button>
          </div>

          {activeTab === 'hardware' ? (
            <HardwareInventoryTab hostId={host.id} isOnline={host.agent.isOnline} />
          ) : (
            <>
              {/* Identity & Metadata */}
          <div className="grid grid-cols-2 gap-3 p-3 bg-zinc-950/40 border border-zinc-800/60 rounded-xl text-xs">
            <div className="space-y-1">
              <span className="text-[11px] text-zinc-400">Host ID</span>
              <p className="font-mono text-zinc-200 truncate">{host.id}</p>
            </div>
            <div className="space-y-1">
              <span className="text-[11px] text-zinc-400">Friendly Name</span>
              <p className="text-zinc-200">{host.friendlyName || 'None'}</p>
            </div>
          </div>

          {/* Live Resource Vitals */}
          <HostVitalsBadge vitals={liveVitals || host.vitals} mode="detailed" />

          {/* Security Posture (vulnerability audit) */}
          {hostSecurity && hostSecurity.totalOpen > 0 && (
            <div className="p-3.5 bg-zinc-950/60 border border-zinc-800 rounded-xl space-y-2.5">
              <h4 className="text-xs font-semibold text-zinc-400 uppercase tracking-wider flex items-center gap-1.5">
                <Shield className="h-3.5 w-3.5 text-rose-400" />
                Security Posture
              </h4>
              <div className="flex items-center gap-2 flex-wrap text-xs">
                {hostSecurity.criticalCount > 0 && (
                  <span className="px-2 py-0.5 rounded-full text-[11px] font-semibold bg-rose-950/60 text-rose-300 border border-rose-800/60">
                    {hostSecurity.criticalCount} Critical
                  </span>
                )}
                {hostSecurity.highCount > 0 && (
                  <span className="px-2 py-0.5 rounded-full text-[11px] font-semibold bg-orange-950/60 text-orange-300 border border-orange-800/60">
                    {hostSecurity.highCount} High
                  </span>
                )}
                {hostSecurity.mediumCount > 0 && (
                  <span className="px-2 py-0.5 rounded-full text-[11px] font-semibold bg-yellow-950/60 text-yellow-300 border border-yellow-800/60">
                    {hostSecurity.mediumCount} Medium
                  </span>
                )}
                {hostSecurity.lowCount > 0 && (
                  <span className="px-2 py-0.5 rounded-full text-[11px] font-semibold bg-sky-950/60 text-sky-300 border border-sky-800/60">
                    {hostSecurity.lowCount} Low
                  </span>
                )}
                {hostSecurity.fixAvailableCount > 0 && (
                  <span className="text-[11px] text-emerald-400">
                    {hostSecurity.fixAvailableCount} fix{hostSecurity.fixAvailableCount === 1 ? '' : 'es'} available
                  </span>
                )}
              </div>
              <p className="text-[11px] text-zinc-500">
                Review details in the Security Audit tab.
              </p>
            </div>
          )}

          {/* Windows Evaluation License Management Card */}
          {(host.osFamily?.toLowerCase().includes('windows') || Boolean(host.windowsLicense)) && (
            <div className="space-y-2.5">
              <div className="flex items-center justify-between">
                <h4 className="text-xs font-semibold text-zinc-400 uppercase tracking-wider flex items-center gap-1.5">
                  <KeyRound className="h-3.5 w-3.5 text-sky-400" />
                  Windows Evaluation License
                </h4>
                {host.windowsLicense && (
                  <WindowsLicenseBadge license={host.windowsLicense} />
                )}
              </div>

              <div className="p-3.5 bg-zinc-950/60 border border-zinc-800 rounded-xl space-y-3">
                {host.windowsLicense ? (
                  <>
                    <div className="flex items-center justify-between text-xs pb-2 border-b border-zinc-800/80">
                      <div>
                        <span className="font-semibold text-zinc-200">{host.windowsLicense.edition}</span>
                        <p className="text-[11px] text-zinc-400 font-mono mt-0.5">
                          Channel: {host.windowsLicense.licenseStatus}
                          {host.windowsLicense.partialProductKey ? ` | Key: ...-${host.windowsLicense.partialProductKey}` : ''}
                        </p>
                      </div>
                      <Button
                        variant="outline"
                        size="sm"
                        onClick={() => setRearmModalOpen(true)}
                        disabled={rearmsExhausted}
                        className="text-xs h-7 gap-1 border-sky-800/60 bg-sky-950/30 text-sky-300 hover:bg-sky-900/50 hover:text-white cursor-pointer"
                      >
                        <KeyRound className="h-3 w-3" />
                        <span>Rearm License</span>
                      </Button>
                    </div>

                    <div className="grid grid-cols-2 sm:grid-cols-3 gap-2.5 text-xs">
                      <div className={`p-2.5 rounded-lg border ${
                        host.windowsLicense.isCritical
                          ? 'bg-rose-950/30 border-rose-800/50 text-rose-300'
                          : host.windowsLicense.isExpiringSoon
                          ? 'bg-amber-950/30 border-amber-800/50 text-amber-300'
                          : 'bg-zinc-900/60 border-zinc-800/60 text-zinc-200'
                      }`}>
                        <span className="text-[10px] text-zinc-400 uppercase tracking-wider flex items-center gap-1">
                          <Clock className="w-3 h-3" />
                          Time Remaining
                        </span>
                        <p className="font-bold text-sm mt-1">
                          {host.windowsLicense.daysRemaining} days
                        </p>
                        <p className="text-[10px] text-zinc-400 mt-0.5">
                          {host.windowsLicense.hoursRemaining} hours ({host.windowsLicense.gracePeriodMinutes.toLocaleString()} mins)
                        </p>
                      </div>

                      <div className={`p-2.5 rounded-lg border ${
                        rearmsExhausted
                          ? 'bg-rose-950/30 border-rose-800/50 text-rose-300'
                          : !rearmsKnown
                          ? 'bg-amber-950/30 border-amber-800/50 text-amber-300'
                          : licenseRearms === 1
                          ? 'bg-amber-950/30 border-amber-800/50 text-amber-300'
                          : 'bg-zinc-900/60 border-zinc-800/60 text-zinc-200'
                      }`}>
                        <span className="text-[10px] text-zinc-400 uppercase tracking-wider flex items-center gap-1">
                          <KeyRound className="w-3 h-3" />
                          Rearms Left
                        </span>
                        <p className="font-bold text-sm mt-1">
                          {rearmsKnown ? `${licenseRearms} / 6` : 'Unknown'}
                        </p>
                        <p className="text-[10px] text-zinc-400 mt-0.5 truncate">
                          {rearmsExhausted
                            ? 'Exhausted'
                            : !rearmsKnown
                            ? (host.windowsLicense.error ? `CIM warning: ${host.windowsLicense.error}` : 'CIM warning: count unavailable')
                            : `${(licenseRearms as number) - 1} left after next`}
                        </p>
                      </div>

                      <div className="p-2.5 rounded-lg border bg-zinc-900/60 border-zinc-800/60 text-zinc-200 col-span-2 sm:col-span-1">
                        <span className="text-[10px] text-zinc-400 uppercase tracking-wider flex items-center gap-1">
                          <Calendar className="w-3 h-3" />
                          Expires At
                        </span>
                        <p className="font-semibold text-xs mt-1 truncate">
                          {host.windowsLicense.expirationDate ? new Date(host.windowsLicense.expirationDate).toLocaleDateString() : 'Active Evaluation'}
                        </p>
                        <p className="text-[10px] text-zinc-400 mt-0.5 truncate">
                          {host.windowsLicense.expirationDate ? new Date(host.windowsLicense.expirationDate).toLocaleTimeString() : 'Grace Period'}
                        </p>
                      </div>
                    </div>

                    {rearmsExhausted && (
                      <div className="p-2.5 rounded-lg bg-rose-950/40 border border-rose-800/50 text-xs text-rose-300 flex items-start gap-2">
                        <AlertTriangle className="h-4 w-4 text-rose-400 shrink-0 mt-0.5" />
                        <div>
                          <p className="font-medium">All evaluation rearm cycles have been used.</p>
                          <p className="text-[11px] text-rose-300/80 mt-0.5">
                            Activate Windows with a genuine product key (<code className="font-mono text-zinc-200">slmgr.vbs /ipk &lt;key&gt;</code>) to avoid automated shutdowns.
                          </p>
                        </div>
                      </div>
                    )}
                  </>
                ) : (
                  <div className="flex items-center justify-between text-xs text-zinc-400 py-1">
                    <span>License telemetry not yet collected for this Windows host.</span>
                    <Button
                      variant="outline"
                      size="sm"
                      onClick={() => setRearmModalOpen(true)}
                      className="text-xs h-7 gap-1"
                    >
                      <KeyRound className="h-3 w-3" />
                      <span>Manage License</span>
                    </Button>
                  </div>
                )}
              </div>
            </div>
          )}

          {/* Clean Horizontal Correlation Pipeline */}
          <div className="space-y-2.5">
            <h4 className="text-xs font-semibold text-zinc-400 uppercase tracking-wider">
              Infrastructure Correlation Pipeline
            </h4>

            <div className="p-3 bg-zinc-950/60 border border-zinc-800 rounded-xl space-y-3">
              <div className="flex items-center gap-1.5 overflow-x-auto pb-1 scrollbar-none text-xs">
                {/* 1. Proxmox */}
                {host.proxmox ? (
                  <div
                    className="flex items-center gap-1.5 px-2.5 py-1.5 rounded-lg bg-purple-950/50 border border-purple-800/70 text-purple-200 shrink-0"
                    title={`Proxmox VE - Node: ${host.proxmox.node}, VMID: ${host.proxmox.vmid}`}
                  >
                    <Server className="h-3.5 w-3.5 text-purple-400 shrink-0" />
                    <span className="font-semibold">Proxmox:</span>
                    <span className="font-mono text-purple-300">VM {host.proxmox.vmid}</span>
                  </div>
                ) : (
                  <div className="flex items-center gap-1.5 px-2.5 py-1.5 rounded-lg border border-dashed border-zinc-800 text-zinc-500 shrink-0">
                    <Server className="h-3.5 w-3.5 opacity-40 shrink-0" />
                    <span>Proxmox: Unmapped</span>
                  </div>
                )}

                <ArrowRight className="h-3.5 w-3.5 text-zinc-600 shrink-0" />

                {/* 2. Kubernetes */}
                {host.kubernetes?.clusterId || host.k8sClusterId ? (
                  <div
                    className="flex items-center gap-1.5 px-2.5 py-1.5 rounded-lg bg-sky-950/50 border border-sky-800/70 text-sky-200 shrink-0"
                    title={`Cluster: ${host.kubernetes?.clusterId || host.k8sClusterId}`}
                  >
                    <Cpu className="h-3.5 w-3.5 text-sky-400 shrink-0" />
                    <span className="font-semibold">K8s:</span>
                    <span className="font-mono text-sky-300">
                      {host.kubernetes?.nodeName || host.k8sNodeName || host.hostname}
                    </span>
                  </div>
                ) : (
                  <div className="flex items-center gap-1.5 px-2.5 py-1.5 rounded-lg border border-dashed border-zinc-800 text-zinc-500 shrink-0">
                    <Cpu className="h-3.5 w-3.5 opacity-40 shrink-0" />
                    <span>K8s: None</span>
                  </div>
                )}

                <ArrowRight className="h-3.5 w-3.5 text-zinc-600 shrink-0" />

                {/* 3. UniFi Port */}
                {host.networkPort ? (
                  <div
                    className="flex items-center gap-1.5 px-2.5 py-1.5 rounded-lg bg-emerald-950/50 border border-emerald-800/70 text-emerald-200 shrink-0"
                    title={`Switch MAC: ${host.networkPort.switchMac}`}
                  >
                    <Network className="h-3.5 w-3.5 text-emerald-400 shrink-0" />
                    <span className="font-semibold">UniFi:</span>
                    <span className="font-mono text-emerald-300">
                      Port #{host.networkPort.portNumber}
                    </span>
                  </div>
                ) : (
                  <div className="flex items-center gap-1.5 px-2.5 py-1.5 rounded-lg border border-dashed border-zinc-800 text-zinc-500 shrink-0">
                    <Network className="h-3.5 w-3.5 opacity-40 shrink-0" />
                    <span>UniFi: Unmapped</span>
                  </div>
                )}

                <ArrowRight className="h-3.5 w-3.5 text-zinc-600 shrink-0" />

                {/* 4. BMC */}
                {linkedBmcInstance || host.idrac?.ipAddress ? (
                  <div
                    className="flex items-center gap-1.5 px-2.5 py-1.5 rounded-lg bg-amber-950/50 border border-amber-800/70 text-amber-200 shrink-0"
                    title={`BMC IP: ${host.idrac?.ipAddress || linkedBmcInstance?.hostnameOrIp || linkedBmcInstance?.bmcUrl}`}
                  >
                    <Shield className="h-3.5 w-3.5 text-amber-400 shrink-0" />
                    <span className="font-semibold">BMC:</span>
                    <span className="font-mono text-amber-300">
                      {host.idrac?.ipAddress || linkedBmcInstance?.hostnameOrIp || 'Active'}
                    </span>
                  </div>
                ) : (
                  <div className="flex items-center gap-1.5 px-2.5 py-1.5 rounded-lg border border-dashed border-zinc-800 text-zinc-500 shrink-0">
                    <Shield className="h-3.5 w-3.5 opacity-40 shrink-0" />
                    <span>BMC: None</span>
                  </div>
                )}
              </div>

              {/* BMC Controls & Hardware Management when configured */}
              {(linkedBmcInstance || host.idrac?.ipAddress) && (
                <div className="pt-2 border-t border-zinc-800/80 space-y-2 text-xs">
                  <div className="flex items-center justify-between">
                    <span className="text-zinc-400 font-medium">Out-of-Band IPMI / Redfish Controls:</span>
                    <div className="flex items-center gap-1.5">
                      {isBlinking && (
                        <span className="text-[10px] font-mono px-1.5 py-0.5 rounded bg-amber-950/40 border border-amber-500/40 text-amber-300 animate-pulse flex items-center gap-1">
                          <Radio className="h-2.5 w-2.5" />
                          LED
                        </span>
                      )}
                      {host.idrac?.ipAddress && (
                        <a
                          href={`https://${host.idrac.ipAddress}`}
                          target="_blank"
                          rel="noreferrer"
                          className="text-zinc-400 hover:text-zinc-200 text-[10px] flex items-center gap-1 hover:underline"
                        >
                          <span>WebGUI</span>
                          <ExternalLink className="h-2.5 w-2.5" />
                        </a>
                      )}
                    </div>
                  </div>

                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <div className="flex items-center gap-1.5">
                      <button
                        onClick={() =>
                          setPowerModalConfig({ open: true, action: 'On', label: 'Power On' })
                        }
                        disabled={bmcPowerMutation.isPending}
                        className="px-2 py-1 rounded text-[11px] font-semibold bg-emerald-950/40 text-emerald-400 border border-emerald-800/50 hover:bg-emerald-900/60 transition-colors cursor-pointer"
                        title="Power On Hardware"
                      >
                        Power On
                      </button>
                      <button
                        onClick={() =>
                          setPowerModalConfig({
                            open: true,
                            action: 'PowerCycle',
                            label: 'Cold Power Cycle',
                          })
                        }
                        disabled={bmcPowerMutation.isPending}
                        className="px-2 py-1 rounded text-[11px] font-semibold bg-sky-950/40 text-sky-400 border border-sky-800/50 hover:bg-sky-900/60 transition-colors cursor-pointer"
                        title="Cold Hardware Power Cycle"
                      >
                        Power Cycle
                      </button>
                      <button
                        onClick={() =>
                          setPowerModalConfig({
                            open: true,
                            action: 'ForceOff',
                            label: 'Immediate Force Off',
                          })
                        }
                        disabled={bmcPowerMutation.isPending}
                        className="px-2 py-1 rounded text-[11px] font-semibold bg-rose-950/40 text-rose-400 border border-rose-800/50 hover:bg-rose-900/60 transition-colors cursor-pointer"
                        title="Force Off (Hard Power Cut)"
                      >
                        Force Off
                      </button>
                    </div>

                    <div className="flex items-center gap-1.5">
                      <button
                        type="button"
                        onClick={() => setFanModalOpen(true)}
                        className="px-2.5 py-1 rounded text-[11px] font-medium bg-sky-950/30 text-sky-300 border border-sky-800/40 hover:bg-sky-900/50 transition-colors flex items-center gap-1 cursor-pointer"
                        title="Adjust server fan curve / manual duty cycle"
                      >
                        <Fan className="h-3 w-3 text-sky-400" />
                        Fans
                      </button>
                      <button
                        type="button"
                        onClick={handleBlinkLed}
                        disabled={isBlinking || bmcIdentifyMutation.isPending}
                        className="px-2.5 py-1 rounded text-[11px] font-medium bg-amber-950/30 text-amber-300 border border-amber-800/40 hover:bg-amber-900/50 transition-colors flex items-center gap-1 disabled:opacity-50 cursor-pointer"
                        title="Blink Chassis Locator LED for 15s"
                      >
                        <Radio className="h-3 w-3 text-amber-400" />
                        LED
                      </button>
                    </div>
                  </div>
                </div>
              )}

              {/* Proxmox Guest Power Controls (managed VM/LXC guests only — physical
                  hypervisor nodes are powered through the BMC controls above). */}
              {isProxmoxGuest(host) && (
                <div className="pt-2 border-t border-zinc-800/80 space-y-2 text-xs">
                  <div className="flex items-center justify-between gap-2">
                    <span className="text-zinc-400 font-medium">Proxmox Guest Power Controls:</span>
                    <ProxmoxPowerStateBadge status={host.proxmox?.status || liveVitals?.powerState} />
                  </div>

                  {proxmoxTracker.taskState && (
                    <ProxmoxTaskBanner
                      state={proxmoxTracker.taskState}
                      onDismiss={proxmoxTracker.clearTask}
                      compact
                    />
                  )}

                  <RoleGate requiredRole="Operator" mode="hide">
                    <div className="flex flex-wrap items-center gap-1.5">
                      <button
                        type="button"
                        onClick={() => setProxmoxPowerAction('start')}
                        disabled={proxmoxTracker.isPolling}
                        className="px-2 py-1 rounded text-[11px] font-semibold bg-emerald-950/40 text-emerald-400 border border-emerald-800/50 hover:bg-emerald-900/60 transition-colors cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
                        title="Start this Proxmox guest"
                        data-testid="proxmox-power-start"
                      >
                        Start
                      </button>
                      <button
                        type="button"
                        onClick={() => setProxmoxPowerAction('shutdown')}
                        disabled={proxmoxTracker.isPolling}
                        className="px-2 py-1 rounded text-[11px] font-semibold bg-amber-950/30 text-amber-300 border border-amber-800/40 hover:bg-amber-900/50 transition-colors cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
                        title="Graceful ACPI shutdown"
                      >
                        Shutdown
                      </button>
                      <button
                        type="button"
                        onClick={() => setProxmoxPowerAction('reboot')}
                        disabled={proxmoxTracker.isPolling}
                        className="px-2 py-1 rounded text-[11px] font-semibold bg-sky-950/30 text-sky-300 border border-sky-800/40 hover:bg-sky-900/50 transition-colors cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
                        title="Graceful guest reboot"
                      >
                        Reboot
                      </button>
                      <button
                        type="button"
                        onClick={() => setProxmoxPowerAction('stop')}
                        disabled={proxmoxTracker.isPolling}
                        className="px-2 py-1 rounded text-[11px] font-semibold bg-rose-950/40 text-rose-400 border border-rose-800/50 hover:bg-rose-900/60 transition-colors cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
                        title="Force power off (hard stop)"
                      >
                        Force Stop
                      </button>
                      {!isProxmoxLxc(host) && (
                        <button
                          type="button"
                          onClick={() => setProxmoxPowerAction('reset')}
                          disabled={proxmoxTracker.isPolling}
                          className="px-2 py-1 rounded text-[11px] font-semibold bg-rose-950/40 text-rose-400 border border-rose-800/50 hover:bg-rose-900/60 transition-colors cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
                          title="Hard reset (QEMU VMs only)"
                        >
                          Hard Reset
                        </button>
                      )}
                    </div>
                  </RoleGate>
                </div>
              )}
            </div>
          </div>

          {/* Hosted Virtual Machines section for Hypervisors */}
          {host.hostedVms && host.hostedVms.length > 0 && (
            <div className="space-y-2.5">
              <h4 className="text-xs font-semibold text-zinc-400 uppercase tracking-wider flex items-center gap-1.5">
                <Layers className="h-3.5 w-3.5 text-purple-400" />
                Correlated Guest Virtual Machines ({host.hostedVms.length})
              </h4>
              <div className="border border-zinc-800/80 rounded-xl bg-zinc-950/50 overflow-hidden divide-y divide-zinc-800/60">
                {host.hostedVms.map((vm) => (
                  <div
                    key={vm.hostId}
                    className="p-2.5 flex flex-wrap items-center justify-between gap-2 text-xs hover:bg-zinc-900/40 transition-colors"
                  >
                    <div className="flex items-center gap-2 min-w-0">
                      <span className="font-mono text-[11px] px-1.5 py-0.5 rounded bg-zinc-800 text-purple-300 border border-purple-500/20 font-semibold shrink-0">
                        VM #{vm.vmid}
                      </span>
                      <span className="font-medium text-zinc-200 truncate">{vm.hostname}</span>
                      {vm.friendlyName && (
                        <span className="text-zinc-500 text-[11px] truncate">({vm.friendlyName})</span>
                      )}
                    </div>
                    <div className="flex items-center gap-2 flex-wrap">
                      <HostVitalsBadge vitals={vm.vitals} />
                      <span className="text-[11px] text-zinc-400">{vm.targetType}</span>
                      <span
                        className={`px-2 py-0.5 rounded text-[10px] font-semibold ${
                          vm.isOnline
                            ? 'bg-emerald-950/50 text-emerald-400 border border-emerald-800/50'
                            : 'bg-zinc-800 text-zinc-400'
                        }`}
                      >
                        {vm.isOnline ? 'Online' : 'Offline'}
                      </span>
                    </div>
                  </div>
                ))}
              </div>
            </div>
          )}
          </>
          )}

          {/* Timestamps */}
          <div className="flex items-center justify-between text-xs text-zinc-500 pt-3 border-t border-zinc-800/60">
            <div className="flex items-center gap-1.5">
              <Calendar className="h-3.5 w-3.5" />
              <span>Created: {new Date(host.createdAt).toLocaleDateString()}</span>
            </div>
            <div>
              Updated: {new Date(host.updatedAt).toLocaleTimeString()}
            </div>
          </div>
        </SheetBody>

        {/* Sticky Drawer Footer for Primary Mutations */}
        <SheetFooter>
          {host.agent.installed && onTriggerUpdate && (
            <Button
              variant="primary"
              size="sm"
              className="gap-1.5 bg-emerald-600 hover:bg-emerald-500 text-white font-semibold shadow-xs"
              onClick={() => {
                onClose()
                onTriggerUpdate(host)
              }}
            >
              <Sparkles className="h-3.5 w-3.5" />
              Run DAG Update
            </Button>
          )}

          {host.agent.installed && onReboot && (
            <div className="relative">
              {rebootConfirmOpen ? (
                <div className="flex items-center gap-1 bg-zinc-950 border border-amber-500/50 rounded-lg p-1 animate-in fade-in">
                  <span className="text-[11px] text-amber-300 font-medium px-1 flex items-center gap-1">
                    <AlertTriangle className="h-3 w-3 text-amber-400" />
                    Confirm?
                  </span>
                  <button
                    type="button"
                    onClick={handleRebootClick}
                    className="px-2 py-0.5 rounded text-[10px] font-bold bg-amber-500 text-zinc-950 hover:bg-amber-400 transition-colors cursor-pointer"
                  >
                    Yes, Reboot
                  </button>
                  <button
                    type="button"
                    onClick={() => setRebootConfirmOpen(false)}
                    className="px-2 py-0.5 rounded text-[10px] text-zinc-400 hover:text-zinc-200 hover:bg-zinc-800 transition-colors cursor-pointer"
                  >
                    Cancel
                  </button>
                </div>
              ) : (
                <Button
                  variant="outline"
                  size="sm"
                  className="gap-1.5 border-amber-600/40 text-amber-300 hover:bg-amber-950/40 hover:text-amber-200"
                  onClick={() => setRebootConfirmOpen(true)}
                  title="Initiate graceful host reboot workflow with impact verification"
                >
                  <RotateCcw className="h-3.5 w-3.5 text-amber-400" />
                  Reboot Node
                </Button>
              )}
            </div>
          )}

          {/* Agent auth token lifecycle (Admin-only): the discoverable entry
              point for rotating / remotely enrolling the host's per-host token
              (review #8 — the guidance text references this path). */}
          {host.agent.installed && (
            <RoleGate requiredRole="Admin" mode="hide">
              <Button
                variant="outline"
                size="sm"
                className="gap-1.5 min-h-[44px]"
                onClick={() => setAuthDialogOpen(true)}
                title="View auth health, rotate the per-host agent token, or migrate via agent"
                data-testid="host-agent-auth-button"
              >
                <KeyRound className="h-3.5 w-3.5 text-sky-400" />
                Agent Auth
              </Button>
            </RoleGate>
          )}

          {!host.agent.installed && onAdopt && (
            <Button
              variant="primary"
              size="sm"
              className="gap-1.5 bg-sky-500 hover:bg-sky-400 text-zinc-950 font-semibold"
              onClick={() => {
                onClose()
                onAdopt(host)
              }}
            >
              <Shield className="h-3.5 w-3.5" />
              Adopt Agent
            </Button>
          )}

          {onEdit && (
            <Button
              variant="outline"
              size="sm"
              className="gap-1.5"
              onClick={() => {
                onClose()
                onEdit(host)
              }}
            >
              <Pencil className="h-3.5 w-3.5" />
              Edit Host
            </Button>
          )}

          <Button variant="secondary" size="sm" onClick={onClose}>
            Close
          </Button>
        </SheetFooter>
      </Sheet>

      {/* Power Confirmation Dialog Modal */}
      {powerModalConfig && (
        <ConfirmBmcPowerModal
          open={powerModalConfig.open}
          onClose={() => setPowerModalConfig(null)}
          targetName={linkedBmcInstance?.name || host.hostname}
          targetIp={
            host.idrac?.ipAddress ||
            linkedBmcInstance?.hostnameOrIp ||
            linkedBmcInstance?.bmcUrl ||
            undefined
          }
          action={powerModalConfig.action}
          actionLabel={powerModalConfig.label}
          onConfirm={async () => {
            await bmcPowerMutation.mutateAsync({
              hostId: host.id,
              idracIp:
                host.idrac?.ipAddress ||
                linkedBmcInstance?.hostnameOrIp ||
                linkedBmcInstance?.bmcUrl ||
                undefined,
              resetType: powerModalConfig.action,
            })
          }}
        />
      )}

      {/* Proxmox Guest Power Confirmation Modal */}
      {proxmoxPowerAction && (
        <ConfirmProxmoxPowerModal
          open={Boolean(proxmoxPowerAction)}
          onClose={() => setProxmoxPowerAction(null)}
          hostId={host.id}
          hostname={host.hostname}
          node={host.proxmox?.node}
          vmid={host.proxmox?.vmid ?? 0}
          isLxc={isProxmoxLxc(host)}
          action={proxmoxPowerAction}
          onConfirmed={(response) => {
            setProxmoxPowerAction(null)
            proxmoxTracker.trackTask(response)
          }}
        />
      )}

      {/* Fan Control Modal */}
      {fanModalOpen && (
        <BmcFanControlModal
          open={fanModalOpen}
          onClose={() => setFanModalOpen(false)}
          instanceId={linkedBmcInstance?.id}
          hostId={host.id}
          idracIp={host.idrac?.ipAddress}
          serverName={linkedBmcInstance?.name || host.hostname}
        />
      )}

      {/* Windows License Rearm Modal */}
      {rearmModalOpen && (
        <RearmLicenseModal
          host={host}
          open={rearmModalOpen}
          onClose={() => setRearmModalOpen(false)}
        />
      )}

      {/* Agent Auth Token Lifecycle Dialog */}
      {authDialogOpen && (
        <HostAuthRotationDialog
          host={{
            hostId: host.id,
            hostname: host.hostname,
            friendlyName: host.friendlyName,
            ipAddress: host.ipAddress,
            osFamily: host.osFamily,
            agentInstalled: host.agent.installed,
          }}
          onClose={() => setAuthDialogOpen(false)}
        />
      )}
    </>
  )
}

export const InspectorSheet = HostDetailsModal
