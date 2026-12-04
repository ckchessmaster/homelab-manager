import { WifiOff } from 'lucide-react'
import { usePwa } from './usePwa'

export function OfflineBanner() {
  const { isOnline } = usePwa()

  if (isOnline) return null

  return (
    <div
      role="status"
      aria-live="polite"
      className="bg-amber-500/10 border-b border-amber-500/30 px-3 sm:px-6 py-2 flex items-center gap-2 text-xs text-amber-300"
    >
      <WifiOff className="h-3.5 w-3.5 text-amber-400 shrink-0" />
      <span>
        Offline — ControlPlane API unreachable. Live actions are disabled until reconnected.
      </span>
    </div>
  )
}
