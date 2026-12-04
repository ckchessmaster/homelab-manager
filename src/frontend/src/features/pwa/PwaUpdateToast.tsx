import { RefreshCw, X } from 'lucide-react'
import { usePwa } from './usePwa'

export function PwaUpdateToast() {
  const { updateAvailable, applyUpdate, dismissUpdate } = usePwa()

  if (!updateAvailable) return null

  return (
    <div
      role="status"
      aria-live="polite"
      className="fixed bottom-20 md:bottom-4 right-4 left-4 sm:left-auto sm:w-[340px] z-50 bg-zinc-900 border border-zinc-800 rounded-xl shadow-2xl p-3.5 flex items-center justify-between gap-3"
    >
      <div className="min-w-0">
        <p className="text-xs font-semibold text-zinc-100">New version available</p>
        <p className="text-[11px] text-zinc-400 truncate">
          Reload to apply the latest ControlPlane update.
        </p>
      </div>

      <div className="flex items-center gap-1.5 shrink-0">
        <button
          type="button"
          onClick={applyUpdate}
          className="inline-flex items-center gap-1.5 px-3 py-1.5 min-h-[36px] rounded-lg bg-sky-500 hover:bg-sky-400 text-zinc-950 text-xs font-semibold transition-colors cursor-pointer"
        >
          <RefreshCw className="h-3.5 w-3.5" />
          <span>Reload</span>
        </button>
        <button
          type="button"
          onClick={dismissUpdate}
          aria-label="Dismiss update notification"
          className="p-2 min-h-[36px] min-w-[36px] flex items-center justify-center rounded-lg text-zinc-400 hover:text-zinc-100 hover:bg-zinc-800 transition-colors cursor-pointer"
        >
          <X className="h-4 w-4" />
        </button>
      </div>
    </div>
  )
}
