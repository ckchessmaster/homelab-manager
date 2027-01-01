import { Loader2, CheckCircle2, AlertTriangle, AlertCircle, X } from 'lucide-react'
import type { ProxmoxTaskState } from './useProxmoxTaskTracker'

interface ProxmoxTaskBannerProps {
  state: ProxmoxTaskState
  onDismiss?: () => void
  /** Compact variant for inline use inside the host details drawer. */
  compact?: boolean
}

/**
 * Inline status banner for an in-flight or completed Proxmox power task.
 * Renders polling progress, success/warning/error terminal states, and an
 * optional dismiss button. Errors are always surfaced visibly (never swallowed).
 */
export function ProxmoxTaskBanner({ state, onDismiss, compact = false }: ProxmoxTaskBannerProps) {
  const isPolling = state.status === 'polling'
  const isSuccess = state.status === 'success'
  const isWarning = state.status === 'warning'

  const palette = isPolling
    ? 'bg-sky-950/60 border-sky-800/80 text-sky-200'
    : isSuccess
    ? 'bg-emerald-950/50 border-emerald-800/70 text-emerald-200'
    : isWarning
    ? 'bg-amber-950/50 border-amber-800/70 text-amber-200'
    : 'bg-rose-950/50 border-rose-800/70 text-rose-200'

  const iconColor = isPolling
    ? 'text-sky-400'
    : isSuccess
    ? 'text-emerald-400'
    : isWarning
    ? 'text-amber-400'
    : 'text-rose-400'

  return (
    <div
      className={`flex items-center justify-between gap-2 border rounded-lg ${palette} ${
        compact ? 'px-2.5 py-1.5 text-[11px]' : 'px-3.5 py-2.5 text-xs'
      } animate-in fade-in`}
      role="status"
      data-testid="proxmox-task-banner"
    >
      <div className="flex items-center gap-2.5 min-w-0">
        {isPolling ? (
          <Loader2 className={`h-4 w-4 shrink-0 animate-spin ${iconColor}`} />
        ) : isSuccess ? (
          <CheckCircle2 className={`h-4 w-4 shrink-0 ${iconColor}`} />
        ) : isWarning ? (
          <AlertTriangle className={`h-4 w-4 shrink-0 ${iconColor}`} />
        ) : (
          <AlertCircle className={`h-4 w-4 shrink-0 ${iconColor}`} />
        )}
        <span className="min-w-0">
          <span className="font-medium">{state.message}</span>
          {!compact && (
            <span className="block text-[10px] font-mono opacity-70 truncate mt-0.5" title={state.upid}>
              {state.upid}
            </span>
          )}
        </span>
      </div>

      {onDismiss && (
        <button
          type="button"
          onClick={onDismiss}
          className="p-1 rounded hover:bg-white/5 transition-colors shrink-0 cursor-pointer"
          title="Dismiss"
          aria-label="Dismiss Proxmox task status"
        >
          <X className="h-3.5 w-3.5" />
        </button>
      )}
    </div>
  )
}