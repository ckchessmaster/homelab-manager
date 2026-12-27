import { useEffect, useState } from 'react'
import { KeyRound, CheckCircle2, AlertTriangle, Trash2, ShieldCheck } from 'lucide-react'
import { Dialog, DialogHeader, DialogTitle, DialogDescription, DialogBody, DialogFooter } from '../../components/ui/dialog'
import { Button } from '../../components/ui/button'
import { Input } from '../../components/ui/input'
import {
  useDeleteCloudflareConfig,
  useSaveCloudflareConfig,
  useTestCloudflareToken,
} from './useCloudflare'
import type { CloudflareConfigDto, CloudflareTestTokenResultDto } from '../../api/cloudflare'

interface CloudflareConfigModalProps {
  open: boolean
  onClose: () => void
  config?: CloudflareConfigDto
  onSaved?: (msg: string) => void
}

export function CloudflareConfigModal({ open, onClose, config, onSaved }: CloudflareConfigModalProps) {
  const [apiToken, setApiToken] = useState('')
  const [syncIntervalMinutes, setSyncIntervalMinutes] = useState(config?.syncIntervalMinutes ?? 60)
  const [testResult, setTestResult] = useState<CloudflareTestTokenResultDto | null>(null)
  const [errorMsg, setErrorMsg] = useState<string | null>(null)
  const [confirmRemove, setConfirmRemove] = useState(false)

  const testMutation = useTestCloudflareToken()
  const saveMutation = useSaveCloudflareConfig()
  const deleteMutation = useDeleteCloudflareConfig()

  useEffect(() => {
    if (open) {
      setApiToken('')
      setSyncIntervalMinutes(config?.syncIntervalMinutes ?? 60)
      setTestResult(null)
      setErrorMsg(null)
      setConfirmRemove(false)
    }
  }, [open, config])

  const handleTest = async () => {
    setErrorMsg(null)
    setTestResult(null)
    try {
      const res = await testMutation.mutateAsync(apiToken.trim() || undefined)
      setTestResult(res)
    } catch (err) {
      setErrorMsg(err instanceof Error ? err.message : 'Token test failed.')
    }
  }

  const handleSave = async (e: React.FormEvent) => {
    e.preventDefault()
    setErrorMsg(null)
    try {
      await saveMutation.mutateAsync({
        apiToken: apiToken.trim() || undefined,
        syncIntervalMinutes: Number(syncIntervalMinutes) || 60,
      })
      onSaved?.('Cloudflare API token saved and zones discovered.')
      onClose()
    } catch (err) {
      setErrorMsg(err instanceof Error ? err.message : 'Failed to save Cloudflare config.')
    }
  }

  const handleRemove = async () => {
    setErrorMsg(null)
    try {
      await deleteMutation.mutateAsync()
      onSaved?.('Cloudflare API token removed.')
      onClose()
    } catch (err) {
      setErrorMsg(err instanceof Error ? err.message : 'Failed to remove Cloudflare config.')
    }
  }

  return (
    <Dialog open={open} onClose={onClose}>
      <form onSubmit={handleSave}>
        <DialogHeader onClose={onClose}>
          <div className="flex items-center gap-2">
            <KeyRound className="h-4 w-4 text-sky-400" />
            <DialogTitle>Configure Cloudflare API Token</DialogTitle>
          </div>
          <DialogDescription>
            Store one scoped User or Account API token encrypted with AES-256-GCM in PostgreSQL. Recommended scopes: Zone:Read, DNS:Read, DNS:Edit, Analytics:Read, Cache Purge:Purge, SSL &amp; Certificates:Read.
          </DialogDescription>
        </DialogHeader>

        <DialogBody className="space-y-4">
          {config?.hasApiToken && (
            <div className="flex items-center gap-2 p-2.5 rounded-lg bg-emerald-950/30 border border-emerald-800/50 text-xs text-emerald-300">
              <ShieldCheck className="h-4 w-4 shrink-0" />
              <span>Token configured ({config.apiTokenMasked}). Leave blank to keep existing token.</span>
            </div>
          )}

          <Input
            label="Cloudflare API Token"
            type="password"
            placeholder={config?.hasApiToken ? 'Leave blank to keep existing token' : 'Paste scoped Cloudflare API token'}
            required={!config?.hasApiToken}
            value={apiToken}
            onChange={(e) => setApiToken(e.target.value)}
          />

          <Input
            label="Scheduled Sync Interval (minutes)"
            type="number"
            min={15}
            max={1440}
            value={String(syncIntervalMinutes)}
            onChange={(e) => setSyncIntervalMinutes(Number(e.target.value))}
            helperText="Hourly default (60 min). Retains last 30 snapshots per zone."
          />

          <div className="flex items-center gap-2">
            <Button
              type="button"
              variant="outline"
              size="sm"
              className="min-h-[44px] md:min-h-0"
              onClick={handleTest}
              disabled={testMutation.isPending || (!apiToken.trim() && !config?.hasApiToken)}
            >
              {testMutation.isPending ? 'Testing...' : 'Test Connection'}
            </Button>
          </div>

          {testResult && (
            <div
              className={`p-3 rounded-lg border text-xs flex items-start gap-2 ${
                testResult.success
                  ? 'bg-emerald-950/30 border-emerald-800/50 text-emerald-300'
                  : 'bg-rose-950/30 border-rose-800/50 text-rose-300'
              }`}
            >
              {testResult.success ? (
                <CheckCircle2 className="h-4 w-4 shrink-0 mt-0.5" />
              ) : (
                <AlertTriangle className="h-4 w-4 shrink-0 mt-0.5" />
              )}
              <div className="space-y-1">
                <div className="font-medium">{testResult.message}</div>
                {testResult.zoneNames.length > 0 && (
                  <div className="text-[11px] font-mono text-zinc-300">
                    Zones: {testResult.zoneNames.join(', ')}
                  </div>
                )}
              </div>
            </div>
          )}

          {errorMsg && (
            <div className="p-3 rounded-lg bg-rose-950/30 border border-rose-800/50 text-xs text-rose-300">
              {errorMsg}
            </div>
          )}

          {config?.hasApiToken && (
            <div className="pt-2 border-t border-zinc-800">
              {!confirmRemove ? (
                <Button
                  type="button"
                  variant="outline"
                  size="sm"
                  className="text-rose-400 border-rose-900/60 hover:bg-rose-950/30 min-h-[44px] md:min-h-0 gap-1.5"
                  onClick={() => setConfirmRemove(true)}
                >
                  <Trash2 className="h-3.5 w-3.5" />
                  Remove Token
                </Button>
              ) : (
                <div className="flex flex-wrap items-center gap-2 p-2.5 rounded-lg bg-rose-950/30 border border-rose-800/60">
                  <span className="text-xs text-rose-300">Remove stored Cloudflare API token?</span>
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    className="min-h-[44px] md:min-h-0"
                    onClick={() => setConfirmRemove(false)}
                  >
                    Cancel
                  </Button>
                  <Button
                    type="button"
                    size="sm"
                    className="bg-rose-600 hover:bg-rose-500 text-white min-h-[44px] md:min-h-0"
                    onClick={handleRemove}
                    disabled={deleteMutation.isPending}
                  >
                    {deleteMutation.isPending ? 'Removing...' : 'Confirm Remove'}
                  </Button>
                </div>
              )}
            </div>
          )}
        </DialogBody>

        <DialogFooter>
          <Button type="button" variant="outline" size="sm" className="min-h-[44px] md:min-h-0" onClick={onClose}>
            Cancel
          </Button>
          <Button
            type="submit"
            variant="primary"
            size="sm"
            className="min-h-[44px] md:min-h-0"
            disabled={saveMutation.isPending}
          >
            {saveMutation.isPending ? 'Saving...' : 'Save & Discover Zones'}
          </Button>
        </DialogFooter>
      </form>
    </Dialog>
  )
}
