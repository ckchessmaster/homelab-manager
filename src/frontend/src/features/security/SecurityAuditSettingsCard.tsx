import { useEffect, useState } from 'react'
import { ShieldCheck } from 'lucide-react'
import { Button } from '../../components/ui/button'
import { Input } from '../../components/ui/input'
import { Select } from '../../components/ui/select'
import { Badge } from '../../components/ui/badge'
import { RoleGate } from '../auth/RoleGate'
import { useSecurityAuditSettings, useUpdateSecurityAuditSettings } from './useSecurityAudit'
import { SECURITY_SEVERITIES, type SecuritySeverity } from '../../api/security'

interface ToggleSwitchProps {
  checked: boolean
  onChange: (next: boolean) => void
  ariaLabel: string
  label: string
  disabled?: boolean
  testId?: string
}

function ToggleSwitch({ checked, onChange, ariaLabel, label, disabled, testId }: ToggleSwitchProps) {
  return (
    <RoleGate requiredRole="Admin" mode="disable">
      <div className="flex items-center gap-2">
        <button
          type="button"
          role="switch"
          aria-checked={checked}
          aria-label={ariaLabel}
          disabled={disabled}
          onClick={() => onChange(!checked)}
          data-testid={testId}
          className="relative inline-flex h-7 w-12 min-w-[48px] min-h-[44px] items-center justify-center shrink-0 cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sky-500 rounded-lg"
        >
          <span
            className={`relative inline-flex h-6 w-11 items-center rounded-full transition-colors ${
              checked ? 'bg-sky-500' : 'bg-zinc-700'
            }`}
          >
            <span
              className={`inline-block h-4 w-4 transform rounded-full bg-white transition-transform ${
                checked ? 'translate-x-6' : 'translate-x-1'
              }`}
            />
          </span>
        </button>
        <span className="text-xs text-zinc-300">{label}</span>
      </div>
    </RoleGate>
  )
}

/**
 * "Security audit" settings section: enable/disable the audit engine, scan interval,
 * critical/high push notifications, minimum reported severity, and the Trivy
 * enhancement toggles (SBOM scanning, K8s misconfig scanning, NVD/MSRC enrichment,
 * KEV auto-resurface). Persisted via PUT /api/v1/security/settings (Admin).
 */
export function SecurityAuditSettingsCard() {
  const { data: settings, isLoading } = useSecurityAuditSettings()
  const updateMutation = useUpdateSecurityAuditSettings()

  const [enabled, setEnabled] = useState(true)
  const [intervalHours, setIntervalHours] = useState('24')
  const [notifyCriticalHigh, setNotifyCriticalHigh] = useState(true)
  const [minSeverityToReport, setMinSeverityToReport] = useState<SecuritySeverity>('Low')
  const [enableSbomScanning, setEnableSbomScanning] = useState(true)
  const [enableK8sMisconfigScanning, setEnableK8sMisconfigScanning] = useState(true)
  const [enableNvdEnrichment, setEnableNvdEnrichment] = useState(true)
  const [enableMsrcEnrichment, setEnableMsrcEnrichment] = useState(true)
  const [autoResurfaceSuppressedOnKev, setAutoResurfaceSuppressedOnKev] = useState(true)
  const [saveNotice, setSaveNotice] = useState<string | null>(null)

  useEffect(() => {
    if (!settings) return
    setEnabled(settings.enabled)
    setIntervalHours(String(settings.intervalHours))
    setNotifyCriticalHigh(settings.notifyCriticalHigh)
    setMinSeverityToReport(settings.minSeverityToReport)
    setEnableSbomScanning(settings.enableSbomScanning ?? true)
    setEnableK8sMisconfigScanning(settings.enableK8sMisconfigScanning ?? true)
    setEnableNvdEnrichment(settings.enableNvdEnrichment ?? true)
    setEnableMsrcEnrichment(settings.enableMsrcEnrichment ?? true)
    setAutoResurfaceSuppressedOnKev(settings.autoResurfaceSuppressedOnKev ?? true)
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
        enableSbomScanning,
        enableK8sMisconfigScanning,
        enableNvdEnrichment,
        enableMsrcEnrichment,
        autoResurfaceSuppressedOnKev,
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

      <div className="flex flex-wrap items-center gap-x-6 gap-y-3 pt-1">
        <ToggleSwitch
          checked={enabled}
          onChange={setEnabled}
          ariaLabel="Enable scheduled security audits"
          label="Scheduled audits enabled"
          disabled={updateMutation.isPending}
          testId="toggle-scheduled-audits"
        />

        <ToggleSwitch
          checked={notifyCriticalHigh}
          onChange={setNotifyCriticalHigh}
          ariaLabel="Push notify on critical and high findings"
          label="Push alerts for Critical/High"
          disabled={updateMutation.isPending}
          testId="toggle-push-alerts"
        />
      </div>

      <div className="pt-2 border-t border-zinc-800 space-y-3">
        <h4 className="text-xs font-semibold uppercase tracking-wider text-zinc-400">
          Scanning &amp; Enrichment
        </h4>
        <div className="flex flex-wrap items-center gap-x-6 gap-y-3">
          <ToggleSwitch
            checked={enableSbomScanning}
            onChange={setEnableSbomScanning}
            ariaLabel="Enable host SBOM scanning"
            label="Host SBOM scanning (syft → trivy sbom)"
            disabled={updateMutation.isPending}
            testId="toggle-sbom-scanning"
          />
          <ToggleSwitch
            checked={enableK8sMisconfigScanning}
            onChange={setEnableK8sMisconfigScanning}
            ariaLabel="Enable Kubernetes misconfiguration scanning"
            label="Kubernetes misconfig scanning (trivy k8s)"
            disabled={updateMutation.isPending}
            testId="toggle-k8s-misconfig"
          />
          <ToggleSwitch
            checked={enableNvdEnrichment}
            onChange={setEnableNvdEnrichment}
            ariaLabel="Enable NVD CVSS enrichment"
            label="NVD CVSS enrichment"
            disabled={updateMutation.isPending}
            testId="toggle-nvd-enrichment"
          />
          <ToggleSwitch
            checked={enableMsrcEnrichment}
            onChange={setEnableMsrcEnrichment}
            ariaLabel="Enable Microsoft MSRC CVRF enrichment"
            label="MSRC CVRF enrichment (Windows KBs)"
            disabled={updateMutation.isPending}
            testId="toggle-msrc-enrichment"
          />
          <ToggleSwitch
            checked={autoResurfaceSuppressedOnKev}
            onChange={setAutoResurfaceSuppressedOnKev}
            ariaLabel="Auto-resurface suppressed findings on KEV"
            label="Auto-resurface suppressed on KEV"
            disabled={updateMutation.isPending}
            testId="toggle-kev-resurface"
          />
        </div>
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