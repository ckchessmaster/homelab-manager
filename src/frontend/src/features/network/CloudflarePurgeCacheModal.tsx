import { useEffect, useState } from 'react'
import { Flame } from 'lucide-react'
import { Dialog, DialogHeader, DialogTitle, DialogDescription, DialogBody, DialogFooter } from '../../components/ui/dialog'
import { Button } from '../../components/ui/button'
import { usePurgeCloudflareCache } from './useCloudflare'

interface CloudflarePurgeCacheModalProps {
  open: boolean
  onClose: () => void
  zoneId: string
  zoneName: string
  onPurged?: (msg: string) => void
}

export function CloudflarePurgeCacheModal({
  open,
  onClose,
  zoneId,
  zoneName,
  onPurged,
}: CloudflarePurgeCacheModalProps) {
  const [mode, setMode] = useState<'everything' | 'custom'>('everything')
  const [confirmEverything, setConfirmEverything] = useState(false)
  const [targetsText, setTargetsText] = useState('')
  const [errorMsg, setErrorMsg] = useState<string | null>(null)
  const purgeMutation = usePurgeCloudflareCache()

  useEffect(() => {
    if (open) {
      setMode('everything')
      setConfirmEverything(false)
      setTargetsText('')
      setErrorMsg(null)
    }
  }, [open])

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault()
    setErrorMsg(null)

    if (mode === 'everything' && !confirmEverything) {
      setErrorMsg('Please confirm purging the entire zone cache.')
      return
    }

    const lines = targetsText
      .split('\n')
      .map((l) => l.trim())
      .filter(Boolean)

    const files = mode === 'custom' ? lines.filter((l) => l.startsWith('http://') || l.startsWith('https://')) : undefined
    const hosts = mode === 'custom' ? lines.filter((l) => !l.startsWith('http://') && !l.startsWith('https://')) : undefined

    if (mode === 'custom' && lines.length === 0) {
      setErrorMsg('Enter at least one URL or hostname (one per line).')
      return
    }

    try {
      const res = await purgeMutation.mutateAsync({
        zoneId,
        request:
          mode === 'everything'
            ? { purgeEverything: true }
            : {
                purgeEverything: false,
                files: files && files.length > 0 ? files : undefined,
                hosts: hosts && hosts.length > 0 ? hosts : undefined,
              },
      })
      if (!res.success) {
        setErrorMsg(res.message || 'Cache purge failed.')
        return
      }
      onPurged?.(`Purged Cloudflare cache for ${zoneName} (${res.scope}).`)
      onClose()
    } catch (err) {
      setErrorMsg(err instanceof Error ? err.message : 'Cache purge failed.')
    }
  }

  return (
    <Dialog open={open} onClose={onClose}>
      <form onSubmit={handleSubmit}>
        <DialogHeader onClose={onClose}>
          <div className="flex items-center gap-2 text-amber-400">
            <Flame className="h-4 w-4" />
            <DialogTitle>Purge Cache — {zoneName}</DialogTitle>
          </div>
          <DialogDescription>
            Invalidate cached assets at the Cloudflare edge for this zone.
          </DialogDescription>
        </DialogHeader>

        <DialogBody className="space-y-4">
          <div className="flex gap-2">
            <button
              type="button"
              onClick={() => setMode('everything')}
              className={`flex-1 min-h-[44px] md:min-h-0 py-2 px-3 rounded-lg text-xs font-medium border cursor-pointer ${
                mode === 'everything'
                  ? 'bg-amber-500/15 border-amber-500/50 text-amber-200'
                  : 'bg-zinc-950/60 border-zinc-800 text-zinc-400'
              }`}
            >
              Purge Everything
            </button>
            <button
              type="button"
              onClick={() => setMode('custom')}
              className={`flex-1 min-h-[44px] md:min-h-0 py-2 px-3 rounded-lg text-xs font-medium border cursor-pointer ${
                mode === 'custom'
                  ? 'bg-sky-500/15 border-sky-500/50 text-sky-200'
                  : 'bg-zinc-950/60 border-zinc-800 text-zinc-400'
              }`}
            >
              Specific URLs / Hosts
            </button>
          </div>

          {mode === 'everything' ? (
            <label className="flex items-start gap-3 p-3 rounded-lg bg-amber-950/20 border border-amber-800/40 cursor-pointer">
              <input
                type="checkbox"
                checked={confirmEverything}
                onChange={(e) => setConfirmEverything(e.target.checked)}
                className="h-4 w-4 mt-0.5 accent-amber-500"
              />
              <span className="text-xs text-amber-200">
                I understand this clears all cached assets across <span className="font-mono">{zoneName}</span>.
              </span>
            </label>
          ) : (
            <div className="space-y-1.5">
              <label className="block text-xs font-medium text-zinc-300">URLs or Hostnames (one per line)</label>
              <textarea
                rows={4}
                placeholder={`https://${zoneName}/assets/app.js\napp.${zoneName}`}
                value={targetsText}
                onChange={(e) => setTargetsText(e.target.value)}
                className="w-full rounded-lg bg-zinc-950/60 border border-zinc-800 p-3 text-xs font-mono text-zinc-100 focus:outline-none focus:ring-1 focus:ring-sky-500"
              />
              <p className="text-[11px] text-zinc-500">
                Full URLs (http:// or https://) and hostnames can be mixed; separate Cloudflare purge requests are sent for each type.
              </p>
            </div>
          )}

          {errorMsg && (
            <div className="p-3 rounded-lg bg-rose-950/30 border border-rose-800/50 text-xs text-rose-300">
              {errorMsg}
            </div>
          )}
        </DialogBody>

        <DialogFooter>
          <Button type="button" variant="outline" size="sm" className="min-h-[44px] md:min-h-0" onClick={onClose}>
            Cancel
          </Button>
          <Button
            type="submit"
            size="sm"
            className="bg-amber-600 hover:bg-amber-500 text-white min-h-[44px] md:min-h-0"
            disabled={purgeMutation.isPending}
          >
            {purgeMutation.isPending ? 'Purging...' : 'Purge Cache'}
          </Button>
        </DialogFooter>
      </form>
    </Dialog>
  )
}
