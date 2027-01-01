import { useEffect, useState } from 'react'
import {
  Dialog,
  DialogHeader,
  DialogTitle,
  DialogBody,
  DialogFooter,
} from '../../components/ui/dialog'
import { Button } from '../../components/ui/button'
import {
  AlertTriangle,
  Power,
  PowerOff,
  RotateCcw,
  RefreshCw,
  Loader2,
  ShieldAlert,
} from 'lucide-react'
import {
  executeProxmoxPowerAction,
  type ProxmoxPowerAction,
  type ProxmoxPowerActionResponse,
} from '../../api/hosts'

interface ConfirmProxmoxPowerModalProps {
  open: boolean
  onClose: () => void
  hostId: string
  hostname: string
  node?: string | null
  vmid: number
  isLxc: boolean
  action: ProxmoxPowerAction
  /** Called with the 202 response so the caller can start task tracking. */
  onConfirmed: (response: ProxmoxPowerActionResponse) => void
}

interface ActionCopy {
  title: string
  confirmLabel: string
  warningTitle: string
  warningBody: string
  icon: typeof Power
  /** Tailwind palette fragments (semantic-only per DESIGN_SYSTEM.md). */
  iconClasses: string
  calloutClasses: string
  buttonClasses: string
}

function getActionCopy(action: ProxmoxPowerAction, isLxc: boolean): ActionCopy {
  const guestLabel = isLxc ? 'LXC container' : 'virtual machine'
  switch (action) {
    case 'start':
      return {
        title: `Start ${isLxc ? 'LXC' : 'VM'}`,
        confirmLabel: `Start ${isLxc ? 'LXC' : 'VM'}`,
        warningTitle: 'Power On Guest',
        warningBody: `Sends a start command to Proxmox VE for this ${guestLabel}. The guest will boot from its configured disk image; no data is modified.`,
        icon: Power,
        iconClasses: 'bg-emerald-500/10 border-emerald-500/30 text-emerald-400',
        calloutClasses: 'bg-emerald-950/20 border-emerald-900/40 text-emerald-200',
        buttonClasses: 'bg-emerald-600 hover:bg-emerald-500',
      }
    case 'shutdown':
      return {
        title: 'Graceful Shutdown',
        confirmLabel: 'Confirm Shutdown',
        warningTitle: 'Graceful ACPI Shutdown',
        warningBody: `Sends an ACPI shutdown signal to the ${guestLabel} so the guest OS can stop services and unmount filesystems cleanly. Guests without an ACPI agent may not power off.`,
        icon: PowerOff,
        iconClasses: 'bg-amber-500/10 border-amber-500/30 text-amber-400',
        calloutClasses: 'bg-amber-950/20 border-amber-900/40 text-amber-200',
        buttonClasses: 'bg-amber-600 hover:bg-amber-500',
      }
    case 'reboot':
      return {
        title: 'Graceful Reboot',
        confirmLabel: 'Confirm Reboot',
        warningTitle: 'Graceful Guest Reboot',
        warningBody: `Requests a reboot through the ${guestLabel}'s operating system. Running workloads will restart and the guest will be briefly unavailable until it boots again.`,
        icon: RotateCcw,
        iconClasses: 'bg-sky-500/10 border-sky-500/30 text-sky-400',
        calloutClasses: 'bg-sky-950/20 border-sky-900/40 text-sky-200',
        buttonClasses: 'bg-sky-600 hover:bg-sky-500',
      }
    case 'stop':
      return {
        title: 'Force Stop',
        confirmLabel: 'Force Stop',
        warningTitle: 'Immediate Force-Off Warning',
        warningBody: `Instantly powers off the ${guestLabel} like pulling the power plug. Unsaved data will be lost and filesystems may require journal recovery on next boot.`,
        icon: AlertTriangle,
        iconClasses: 'bg-rose-500/10 border-rose-500/30 text-rose-400',
        calloutClasses: 'bg-rose-950/20 border-rose-900/50 text-rose-200',
        buttonClasses: 'bg-rose-600 hover:bg-rose-500',
      }
    case 'reset':
      return {
        title: 'Hard Reset',
        confirmLabel: 'Hard Reset',
        warningTitle: 'Hard Reset Warning',
        warningBody: `Hard-resets the QEMU VM without guest OS cooperation — equivalent to an immediate power cycle. Unsaved data will be lost. (Not available for LXC containers.)`,
        icon: RefreshCw,
        iconClasses: 'bg-rose-500/10 border-rose-500/30 text-rose-400',
        calloutClasses: 'bg-rose-950/20 border-rose-900/50 text-rose-200',
        buttonClasses: 'bg-rose-600 hover:bg-rose-500',
      }
  }
}

/**
 * Confirmation dialog for Proxmox VE guest power actions. Mirrors the visual
 * design of ConfirmBmcPowerModal (zinc-900 surface, zinc-800 borders,
 * semantic-only action colors) and never closes on API error — the exact
 * message (400/403/404/409/500/502/network) is rendered inside the dialog.
 *
 * Local error state resets are keyed on primitive props (`open`, `hostId`,
 * `action`) — never on host object references — so background host-list
 * refetches cannot wipe a visible error.
 */
export function ConfirmProxmoxPowerModal({
  open,
  onClose,
  hostId,
  hostname,
  node,
  vmid,
  isLxc,
  action,
  onConfirmed,
}: ConfirmProxmoxPowerModalProps) {
  const [isSubmitting, setIsSubmitting] = useState(false)
  const [errorMsg, setErrorMsg] = useState<string | null>(null)

  // Reset transient state on open / target / action change (primitive keys only).
  useEffect(() => {
    setErrorMsg(null)
    setIsSubmitting(false)
  }, [open, hostId, action])

  if (!open) return null

  const copy = getActionCopy(action, isLxc)
  const Icon = copy.icon
  // Defensive: hard reset is QEMU-only (backend rejects with 400 regardless).
  const resetBlocked = isLxc && action === 'reset'

  const handleProceed = async () => {
    if (resetBlocked) return
    setErrorMsg(null)
    setIsSubmitting(true)
    try {
      const response = await executeProxmoxPowerAction(hostId, action)
      setIsSubmitting(false)
      onConfirmed(response)
      onClose()
    } catch (err: unknown) {
      setIsSubmitting(false)
      setErrorMsg(
        err instanceof Error ? err.message : `Failed to dispatch the '${action}' power action.`
      )
      // Modal intentionally stays open so the operator can read the error.
    }
  }

  return (
    <Dialog open={open} onClose={() => !isSubmitting && onClose()} maxWidth="md">
      <DialogHeader onClose={() => !isSubmitting && onClose()}>
        <div className="flex items-center gap-2.5">
          <div className={`p-2 rounded-lg border ${copy.iconClasses}`}>
            <Icon className="h-5 w-5" />
          </div>
          <div>
            <DialogTitle>Confirm Proxmox Power Action</DialogTitle>
            <p className="text-xs text-zinc-400 mt-0.5">
              {copy.title} · Proxmox VE guest lifecycle
            </p>
          </div>
        </div>
      </DialogHeader>

      <DialogBody className="space-y-4">
        {/* Target guest card */}
        <div className="p-3 bg-zinc-950/60 border border-zinc-800 rounded-lg flex items-center justify-between gap-3 text-xs">
          <div className="min-w-0">
            <span className="text-[10px] text-zinc-500 uppercase tracking-wider block">Target Guest</span>
            <span className="font-semibold text-zinc-100 text-sm truncate block">{hostname}</span>
            {node && (
              <span className="text-[11px] text-zinc-400 font-mono block mt-0.5">
                Node: {node}
              </span>
            )}
          </div>
          <div className="text-right shrink-0">
            <span className="text-[10px] text-zinc-500 uppercase tracking-wider block">VMID</span>
            <span className="font-mono text-zinc-300">{vmid}</span>
            <span
              className={`ml-2 inline-flex items-center px-1.5 py-0.5 rounded text-[10px] font-semibold border ${
                isLxc
                  ? 'bg-sky-950/50 text-sky-300 border-sky-800/50'
                  : 'bg-purple-950/50 text-purple-300 border-purple-800/50'
              }`}
            >
              {isLxc ? 'LXC' : 'QEMU VM'}
            </span>
          </div>
        </div>

        {/* Action-specific warning callout */}
        <div
          className={`p-3.5 rounded-lg border text-xs leading-relaxed space-y-1.5 ${copy.calloutClasses}`}
        >
          <div className="flex items-center gap-1.5 font-semibold">
            <ShieldAlert className="h-4 w-4" />
            <span>{copy.warningTitle}</span>
          </div>
          <p className="text-[11px] opacity-90">{copy.warningBody}</p>
        </div>

        {resetBlocked && (
          <div className="p-3 bg-rose-950/40 border border-rose-800 rounded-lg text-xs text-rose-300">
            Hard reset is only supported for QEMU virtual machines, not LXC containers.
          </div>
        )}

        {errorMsg && (
          <div
            className="p-3 bg-red-950/40 border border-red-800 rounded-lg text-xs text-red-300"
            role="alert"
          >
            {errorMsg}
          </div>
        )}
      </DialogBody>

      <DialogFooter>
        <Button
          variant="outline"
          size="sm"
          onClick={onClose}
          disabled={isSubmitting}
          className="border-zinc-700 text-zinc-300 hover:bg-zinc-800"
        >
          Cancel
        </Button>
        <Button
          variant="primary"
          size="sm"
          onClick={handleProceed}
          disabled={isSubmitting || resetBlocked}
          className={`gap-2 text-white font-semibold shadow-xs ${copy.buttonClasses}`}
          data-testid="confirm-proxmox-power-submit"
        >
          {isSubmitting ? (
            <>
              <Loader2 className="h-4 w-4 animate-spin" />
              Dispatching...
            </>
          ) : (
            <>
              <Icon className="h-4 w-4" />
              {copy.confirmLabel}
            </>
          )}
        </Button>
      </DialogFooter>
    </Dialog>
  )
}