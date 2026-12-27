import { useEffect, useState } from 'react'
import { Sliders, Plus, Trash2 } from 'lucide-react'
import { Dialog, DialogHeader, DialogTitle, DialogDescription, DialogBody, DialogFooter } from '../../components/ui/dialog'
import { Button } from '../../components/ui/button'
import { Input } from '../../components/ui/input'
import { Select } from '../../components/ui/select'
import { useUpdateCloudflareZone } from './useCloudflare'
import { CLOUDFLARE_EXPOSURE_MODES } from '../../api/cloudflare'
import type { CloudflareZoneDto } from '../../api/cloudflare'

interface CloudflareZoneSettingsModalProps {
  open: boolean
  onClose: () => void
  zone: CloudflareZoneDto | null
  onSaved?: (msg: string) => void
}

interface ExposureRow {
  hostname: string
  mode: string
}

export function CloudflareZoneSettingsModal({ open, onClose, zone, onSaved }: CloudflareZoneSettingsModalProps) {
  const [enabled, setEnabled] = useState(true)
  const [expectedIpsText, setExpectedIpsText] = useState('')
  const [exposureRows, setExposureRows] = useState<ExposureRow[]>([])
  const [errorMsg, setErrorMsg] = useState<string | null>(null)
  const updateMutation = useUpdateCloudflareZone()

  useEffect(() => {
    if (open && zone) {
      setEnabled(zone.enabled)
      setExpectedIpsText(zone.expectedTargetIps.join(', '))
      const rows = Object.entries(zone.expectedExposureOverrides || {}).map(([hostname, mode]) => ({
        hostname,
        mode,
      }))
      setExposureRows(rows)
      setErrorMsg(null)
    }
  }, [open, zone])

  if (!zone) return null

  const handleSave = async (e: React.FormEvent) => {
    e.preventDefault()
    setErrorMsg(null)
    const ips = expectedIpsText
      .split(',')
      .map((s) => s.trim())
      .filter(Boolean)

    const overrides: Record<string, string> = {}
    for (const row of exposureRows) {
      if (row.hostname.trim()) {
        overrides[row.hostname.trim().toLowerCase()] = row.mode
      }
    }

    try {
      await updateMutation.mutateAsync({
        zoneId: zone.zoneId,
        request: {
          enabled,
          expectedTargetIps: ips,
          expectedExposureOverrides: overrides,
        },
      })
      onSaved?.(`Updated settings for ${zone.name}.`)
      onClose()
    } catch (err) {
      setErrorMsg(err instanceof Error ? err.message : 'Failed to save zone settings.')
    }
  }

  return (
    <Dialog open={open} onClose={onClose}>
      <form onSubmit={handleSave}>
        <DialogHeader onClose={onClose}>
          <div className="flex items-center gap-2">
            <Sliders className="h-4 w-4 text-sky-400" />
            <DialogTitle>Zone Settings — {zone.name}</DialogTitle>
          </div>
          <DialogDescription>
            Configure scheduled sync and drift-audit expectations for this zone.
          </DialogDescription>
        </DialogHeader>

        <DialogBody className="space-y-4">
          <label className="flex items-center gap-3 p-3 rounded-lg bg-zinc-950/60 border border-zinc-800 cursor-pointer">
            <input
              type="checkbox"
              checked={enabled}
              onChange={(e) => setEnabled(e.target.checked)}
              className="h-4 w-4 accent-sky-500"
            />
            <div>
              <div className="text-xs font-medium text-zinc-100">Sync Enabled</div>
              <div className="text-[11px] text-zinc-400">Include this zone in hourly scheduled sync snapshots.</div>
            </div>
          </label>

          <Input
            label="Expected Target IPs (comma-separated override)"
            placeholder="Leave blank to derive dynamically from OPNsense WAN IP"
            value={expectedIpsText}
            onChange={(e) => setExpectedIpsText(e.target.value)}
            helperText="Used by Drift Audit target-mismatch checks when behind NAT or multi-WAN."
          />

          <div className="space-y-2">
            <div className="flex items-center justify-between">
              <span className="text-xs font-medium text-zinc-200">Expected Exposure Overrides</span>
              <Button
                type="button"
                variant="outline"
                size="sm"
                className="min-h-[44px] md:min-h-0 gap-1"
                onClick={() => setExposureRows((prev) => [...prev, { hostname: '', mode: 'public_proxied' }])}
              >
                <Plus className="h-3.5 w-3.5" />
                Add Hostname
              </Button>
            </div>

            {exposureRows.length === 0 ? (
              <div className="text-[11px] text-zinc-500 p-3 rounded-lg border border-dashed border-zinc-800">
                No hostname exposure overrides configured.
              </div>
            ) : (
              <div className="space-y-2">
                {exposureRows.map((row, idx) => (
                  <div key={idx} className="flex flex-col sm:flex-row items-stretch sm:items-center gap-2">
                    <input
                      type="text"
                      placeholder={`app.${zone.name}`}
                      value={row.hostname}
                      onChange={(e) => {
                        const next = [...exposureRows]
                        next[idx] = { ...row, hostname: e.target.value }
                        setExposureRows(next)
                      }}
                      className="flex-1 h-9 px-3 rounded-md bg-zinc-950/60 border border-zinc-800 text-xs text-zinc-100 focus:outline-none focus:ring-1 focus:ring-sky-500"
                    />
                    <Select
                      value={row.mode}
                      onChange={(e) => {
                        const next = [...exposureRows]
                        next[idx] = { ...row, mode: e.target.value }
                        setExposureRows(next)
                      }}
                      className="sm:w-48 h-9 text-xs"
                    >
                      {CLOUDFLARE_EXPOSURE_MODES.map((mode) => (
                        <option key={mode.value} value={mode.value}>
                          {mode.label}
                        </option>
                      ))}
                    </Select>
                    <Button
                      type="button"
                      variant="outline"
                      size="sm"
                      aria-label={`Remove override row ${idx + 1}`}
                      className="min-h-[44px] md:min-h-0 text-rose-400"
                      onClick={() => setExposureRows((prev) => prev.filter((_, i) => i !== idx))}
                    >
                      <Trash2 className="h-3.5 w-3.5" />
                    </Button>
                  </div>
                ))}
              </div>
            )}
          </div>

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
          <Button type="submit" variant="primary" size="sm" className="min-h-[44px] md:min-h-0" disabled={updateMutation.isPending}>
            {updateMutation.isPending ? 'Saving...' : 'Save Settings'}
          </Button>
        </DialogFooter>
      </form>
    </Dialog>
  )
}
