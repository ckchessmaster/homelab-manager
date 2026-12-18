import { useEffect, useState } from 'react'
import { ShieldCheck } from 'lucide-react'
import { Button } from '../../components/ui/button'
import { Input } from '../../components/ui/input'
import { Select } from '../../components/ui/select'
import { Badge } from '../../components/ui/badge'
import { RoleGate } from '../auth/RoleGate'
import { useSecurityAuditSettings, useUpdateSecurityAuditSettings } from './useSecurityAudit'
import { SECURITY_SEVERITIES, type SecuritySeverity } from '../../api/security'

/**
 * Minimal "Security audit" settings section: enable/disable the audit engine,
 * scan interval, critical/high push notifications, and minimum reported severity.
 * Persisted via PUT /api/v1/security/settings (Operator+).
 */
export function SecurityAuditSettingsCard() {
  const { data: settings, isLoading } = useSecurityAuditSettings()
  const updateMutation = useUpdateSecurityAuditSettings()

  const [enabled, setEnabled] = useState(true)
  const [intervalHours, setIntervalHours] = useState('24')
  const [notifyCriticalHigh, setNotifyCriticalHigh] = useState(true)
  const [minSeverityToReport, setMinSeverityToReport] = useState<SecuritySeverity>('Low')
  const [saveNotice, setSaveNotice] = useState<string | null>(null)

  useEffect(() => {
    if (!settings) return
    setEnabled(settings.enabled)
    setIntervalHours(String(settings.intervalHours))
    setNotifyCriticalHigh(settings.notifyCriticalHigh)
    setMinSeverityToReport(settings.minSeverityToReport)
  }, [settings])

  const handleSave = async () => {
    setSaveNotice(null)
    const parsedInterval = Number.parseInt(intervalHours, 10)
    try {
      await updateMutation.mutateAsync({
        enabled,
        intervalHours: Number.isFinite(parsedInterval) && parsedInterval > 0 ? parsedInterval : 24,
        notifyCriticalHigh,
        minSeverityToReport,
      })
      setSaveNotice('Security audit settings saved.')
      setTimeout(() => setSaveNotice(null), 4000)
    } catch (err) {
      setSaveNotice(err instanceof Error ? err.message : 'Failed to save security audit settings.')
    }
  }

  if (isLoading) {
    return (
      <div className="p-6 bg-zinc-900/60 border border-zinc-800 rounded-xl text-xs text-zinc-500">
        Loading security audit settings...
      </div>
    )
  }

  return (
    <div className="p-6 bg-zinc-900/60 border border-zinc-800 rounded-xl space-y-4">
      <div className="flex items-center justify-between gap-3">
        <h3 className="text-base font-semibold text-zinc-100 flex items-center gap-2">
          <ShieldCheck className="h-5 w-5 text-sky-400" />
          Security Audit Engine
        </h3>
        <Badge variant={settings?.enabled ? 'success' : 'default'} dot>
          {settings?.enabled ? 'Active' : 'Disabled'}
        </Badge>
      </div>
      <p className="text-xs text-zinc-400">
        Scheduled vulnerability scans across managed hosts, Kubernetes workloads, Helm releases, and
        appliance adapters. Findings appear in the Security Audit tab.
      </p>

      <div className="grid grid-cols-1 sm:grid-cols-2 gap-4 pt-1">
        <div className="space-y-1.5">
          <span className="block text-xs font-medium text-zinc-300 tracking-wide">Scan Interval (hours)</span>
          <Input
            type="number"
            min={1}
            max={720}
            value={intervalHours}
            onChange={(e) => setIntervalHours(e.target.value)}
            className="bg-zinc-950/80 border-zinc-800 text-xs text-zinc-100"
            aria-label="Scan interval in hours"
          />
        </div>
        <div className="space-y-1.5">
          <span className="block text-xs font-medium text-zinc-300 tracking-wide">Minimum Severity Reported</span>
          <Select
            value={minSeverityToReport}
            onChange={(e) => setMinSeverityToReport(e.target.value as SecuritySeverity)}
            className="bg-zinc-950/80 text-xs"
            aria-label="Minimum severity reported"
          >
            {SECURITY_SEVERITIES.map((severity) => (
              <option key={severity} value={severity}>
                {severity}
              </option>
            ))}
          </Select>
        </div>
      </div>

      <div className="flex flex-wrap items-center gap-3 pt-1">
        <RoleGate requiredRole="Operator" mode="disable">
          <button
            type="button"
            role="switch"
            aria-checked={enabled}
            aria-label="Enable scheduled security audits"
            disabled={updateMutation.isPending}
            onClick={() => setEnabled((v) => !v)}
            className="relative inline-flex h-7 w-12 min-w-[48px] min-h-[44px] items-center justify-center shrink-0 cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sky-500 rounded-lg"
          >
            <span
              className={`relative inline-flex h-6 w-11 items-center rounded-full transition-colors ${
                enabled ? 'bg-sky-500' : 'bg-zinc-700'
              }`}
            >
              <span
                className={`inline-block h-4 w-4 transform rounded-full bg-white transition-transform ${
                  enabled ? 'translate-x-6' : 'translate-x-1'
                }`}
              />
            </span>
          </button>
          <span className="text-xs text-zinc-300 -ml-1">Scheduled audits enabled</span>
        </RoleGate>

        <RoleGate requiredRole="Operator" mode="disable">
          <button
            type="button"
            role="switch"
            aria-checked={notifyCriticalHigh}
            aria-label="Push notify on critical and high findings"
            disabled={updateMutation.isPending}
            onClick={() => setNotifyCriticalHigh((v) => !v)}
            className="relative inline-flex h-7 w-12 min-w-[48px] min-h-[44px] items-center justify-center shrink-0 cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sky-500 rounded-lg"
          >
            <span
              className={`relative inline-flex h-6 w-11 items-center rounded-full transition-colors ${
                notifyCriticalHigh ? 'bg-sky-500' : 'bg-zinc-700'
              }`}
            >
              <span
                className={`inline-block h-4 w-4 transform rounded-full bg-white transition-transform ${
                  notifyCriticalHigh ? 'translate-x-6' : 'translate-x-1'
                }`}
              />
            </span>
          </button>
          <span className="text-xs text-zinc-300 -ml-1">Push alerts for Critical/High</span>
        </RoleGate>
      </div>

      <div className="flex items-center gap-3 pt-2 border-t border-zinc-800">
        <RoleGate requiredRole="Operator" mode="disable">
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