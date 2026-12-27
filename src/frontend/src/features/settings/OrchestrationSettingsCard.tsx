import { useEffect, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Timer } from 'lucide-react'
import { Button } from '../../components/ui/button'
import { Input } from '../../components/ui/input'
import { RoleGate } from '../auth/RoleGate'
import {
  fetchOrchestrationSettings,
  updateOrchestrationSettings,
} from '../../api/orchestration'

export const ORCHESTRATION_SETTINGS_QUERY_KEY = ['orchestrationSettings'] as const

/**
 * Global orchestration settings: the package upgrade deadline applied to new standalone and
 * rolling Temporal upgrade workflows across all OSes. Persisted via
 * PUT /api/v1/orchestration/settings (Admin). Raised default (90 min) accommodates long
 * Windows Server cumulative updates that previously hit the hardcoded 35-minute cutoff.
 */
export function OrchestrationSettingsCard() {
  const queryClient = useQueryClient()
  const { data: settings, isLoading } = useQuery({
    queryKey: ORCHESTRATION_SETTINGS_QUERY_KEY,
    queryFn: fetchOrchestrationSettings,
  })

  const updateMutation = useMutation({
    mutationFn: (request: { upgradeTimeoutMinutes: number }) =>
      updateOrchestrationSettings(request),
    onSuccess: (updated) => {
      queryClient.setQueryData(ORCHESTRATION_SETTINGS_QUERY_KEY, updated)
    },
  })

  const minMinutes = settings?.minUpgradeTimeoutMinutes ?? 10
  const maxMinutes = settings?.maxUpgradeTimeoutMinutes ?? 360

  const [timeoutValue, setTimeoutValue] = useState('')
  const [validationError, setValidationError] = useState<string | null>(null)
  const [saveNotice, setSaveNotice] = useState<string | null>(null)

  useEffect(() => {
    if (!settings) return
    setTimeoutValue(String(settings.upgradeTimeoutMinutes))
  }, [settings])

  const handleSave = async () => {
    setSaveNotice(null)
    setValidationError(null)

    const parsed = Number.parseInt(timeoutValue, 10)
    if (!Number.isFinite(parsed) || parsed < minMinutes || parsed > maxMinutes) {
      setValidationError(`Timeout must be between ${minMinutes} and ${maxMinutes} minutes.`)
      return
    }

    try {
      await updateMutation.mutateAsync({ upgradeTimeoutMinutes: parsed })
      setSaveNotice('Orchestration settings saved.')
      setTimeout(() => setSaveNotice(null), 4000)
    } catch (err) {
      setSaveNotice(err instanceof Error ? err.message : 'Failed to save orchestration settings.')
    }
  }

  if (isLoading) {
    return (
      <div className="p-6 bg-zinc-900/60 border border-zinc-800 rounded-xl text-xs text-zinc-500">
        Loading orchestration settings...
      </div>
    )
  }

  return (
    <div className="p-6 bg-zinc-900/60 border border-zinc-800 rounded-xl space-y-4">
      <div className="flex items-center justify-between gap-3">
        <h3 className="text-base font-semibold text-zinc-100 flex items-center gap-2">
          <Timer className="h-5 w-5 text-sky-400" />
          Orchestration &amp; Upgrade Timeouts
        </h3>
      </div>
      <p className="text-xs text-zinc-400">
        Global package upgrade deadline applied to new standalone and rolling Temporal upgrade
        workflows on every host. The platform default of 90 minutes accommodates long Windows
        Server cumulative updates (~57 minutes observed on WIN-TITA-SERVER) that previously hit
        the hardcoded 35-minute cutoff mid-install.
      </p>

      <div className="grid grid-cols-1 sm:grid-cols-2 gap-4 pt-1">
        <Input
          type="number"
          min={minMinutes}
          max={maxMinutes}
          label="Package Upgrade Timeout (minutes)"
          value={timeoutValue}
          onChange={(e) => setTimeoutValue(e.target.value)}
          error={validationError ?? undefined}
          helperText={`Valid range: ${minMinutes}-${maxMinutes} minutes. Applies to new upgrades started after saving; in-flight workflows keep the timeout they were started with.`}
          className="bg-zinc-950/80 border-zinc-800 text-xs text-zinc-100"
          aria-label="Package upgrade timeout in minutes"
        />
      </div>

      <div className="flex items-center gap-3 pt-2 border-t border-zinc-800">
        <RoleGate requiredRole="Admin" mode="disable">
          <Button
            type="button"
            size="sm"
            variant="primary"
            onClick={handleSave}
            isLoading={updateMutation.isPending}
            className="min-h-[44px] sm:min-h-0"
          >
            Save Settings
          </Button>
        </RoleGate>
        {saveNotice && <span className="text-xs text-zinc-400">{saveNotice}</span>}
      </div>
    </div>
  )
}