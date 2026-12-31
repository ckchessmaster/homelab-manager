import { useEffect, useState } from 'react'
import { ChevronDown, ChevronRight, ShieldCheck } from 'lucide-react'
import { Button } from '../../components/ui/button'
import { Input } from '../../components/ui/input'
import { Select } from '../../components/ui/select'
import { Badge } from '../../components/ui/badge'
import { RoleGate } from '../auth/RoleGate'
import {
  useSbomDefaultExcludes,
  useSecurityAuditSettings,
  useUpdateSecurityAuditSettings,
} from './useSecurityAudit'
import {
  SECURITY_SEVERITIES,
  parseExcludeLines,
  validateExcludePatternsClient,
  type SecuritySeverity,
} from '../../api/security'

const SBOM_TIMEOUT_DEFAULT_MINUTES = 15
/** 0 = unlimited (the run is then bounded only by the heartbeat reaper). */
const SBOM_TIMEOUT_MIN_MINUTES = 0
const FLEET_CONCURRENT_DEFAULT = 4
const CHUNK_CONCURRENCY_DEFAULT = 1

/** Parses a numeric input; falls back when empty/invalid or below `min`. */
function parseBoundedInt(text: string, min: number, fallback: number): number {
  const parsed = Number.parseInt(text, 10)
  return Number.isFinite(parsed) && parsed >= min ? parsed : fallback
}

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
 * critical/high push notifications, minimum reported severity, the Trivy
 * enhancement toggles (SBOM scanning, K8s misconfig scanning, NVD/MSRC enrichment,
 * KEV auto-resurface), and the chunked SBOM collection controls (timeout with
 * 0 = unlimited, fleet/per-host concurrency, Windows user-profile splitting).
 * Persisted via PUT /api/v1/security/settings (Admin).
 */
export function SecurityAuditSettingsCard() {
  const { data: settings, isLoading } = useSecurityAuditSettings()
  const { data: defaultExcludes, isError: defaultsError } = useSbomDefaultExcludes()
  const updateMutation = useUpdateSecurityAuditSettings()
  const [showDefaults, setShowDefaults] = useState(false)

  const [enabled, setEnabled] = useState(true)
  const [intervalHours, setIntervalHours] = useState('24')
  const [sbomScanTimeoutMinutes, setSbomScanTimeoutMinutes] = useState(String(SBOM_TIMEOUT_DEFAULT_MINUTES))
  const [sbomMaxConcurrentCollections, setSbomMaxConcurrentCollections] = useState(
    String(FLEET_CONCURRENT_DEFAULT)
  )
  const [sbomPerHostChunkConcurrency, setSbomPerHostChunkConcurrency] = useState(
    String(CHUNK_CONCURRENCY_DEFAULT)
  )
  const [sbomSplitUserDirs, setSbomSplitUserDirs] = useState(false)
  const [notifyCriticalHigh, setNotifyCriticalHigh] = useState(true)
  const [minSeverityToReport, setMinSeverityToReport] = useState<SecuritySeverity>('Low')
  const [enableSbomScanning, setEnableSbomScanning] = useState(true)
  const [enableK8sMisconfigScanning, setEnableK8sMisconfigScanning] = useState(true)
  const [enableNvdEnrichment, setEnableNvdEnrichment] = useState(true)
  const [enableMsrcEnrichment, setEnableMsrcEnrichment] = useState(true)
  const [autoResurfaceSuppressedOnKev, setAutoResurfaceSuppressedOnKev] = useState(true)
  const [sbomExtraExcludesText, setSbomExtraExcludesText] = useState('')
  const [saveNotice, setSaveNotice] = useState<string | null>(null)

  useEffect(() => {
    if (!settings) return
    setEnabled(settings.enabled)
    setIntervalHours(String(settings.intervalHours))
    setSbomScanTimeoutMinutes(String(settings.sbomScanTimeoutMinutes ?? SBOM_TIMEOUT_DEFAULT_MINUTES))
    setSbomMaxConcurrentCollections(
      String(settings.sbomMaxConcurrentCollections ?? FLEET_CONCURRENT_DEFAULT)
    )
    setSbomPerHostChunkConcurrency(
      String(settings.sbomPerHostChunkConcurrency ?? CHUNK_CONCURRENCY_DEFAULT)
    )
    setSbomSplitUserDirs(settings.sbomSplitUserDirs ?? false)
    setNotifyCriticalHigh(settings.notifyCriticalHigh)
    setMinSeverityToReport(settings.minSeverityToReport)
    setEnableSbomScanning(settings.enableSbomScanning ?? true)
    setEnableK8sMisconfigScanning(settings.enableK8sMisconfigScanning ?? true)
    setEnableNvdEnrichment(settings.enableNvdEnrichment ?? true)
    setEnableMsrcEnrichment(settings.enableMsrcEnrichment ?? true)
    setAutoResurfaceSuppressedOnKev(settings.autoResurfaceSuppressedOnKev ?? true)
    setSbomExtraExcludesText((settings.sbomExtraExcludes ?? []).join('\n'))
  }, [settings])

  const handleSave = async () => {
    setSaveNotice(null)
    const parsedInterval = Number.parseInt(intervalHours, 10)
    // The API accepts 0 (unlimited — relies on the heartbeat reaper) or any
    // integer >= 1. There is NO client-side maximum any more; invalid or empty
    // input falls back to the default (the API validates again).
    const parsedSbomTimeout = Number.parseInt(sbomScanTimeoutMinutes, 10)
    const sbomTimeoutPayload =
      Number.isFinite(parsedSbomTimeout) && parsedSbomTimeout >= SBOM_TIMEOUT_MIN_MINUTES
        ? parsedSbomTimeout
        : SBOM_TIMEOUT_DEFAULT_MINUTES

    // Validate the extra exclude patterns client-side first (the server remains
    // authoritative): an invalid list blocks the request entirely so the
    // persisted value can never be partially clobbered.
    const extraExcludes = parseExcludeLines(sbomExtraExcludesText)
    const invalidExcludes = validateExcludePatternsClient(extraExcludes)
    if (invalidExcludes.length > 0) {
      setSaveNotice(
        `Invalid SBOM exclude pattern(s): ${invalidExcludes.join(', ')}. ` +
          "Patterns must start with './', '*/', or '**/' (forward slashes; no drive letters)."
      )
      return
    }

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
        sbomScanTimeoutMinutes: sbomTimeoutPayload,
        sbomExtraExcludes: extraExcludes,
        sbomMaxConcurrentCollections: parseBoundedInt(
          sbomMaxConcurrentCollections,
          1,
          FLEET_CONCURRENT_DEFAULT
        ),
        sbomPerHostChunkConcurrency: parseBoundedInt(
          sbomPerHostChunkConcurrency,
          1,
          CHUNK_CONCURRENCY_DEFAULT
        ),
        sbomSplitUserDirs,
      })
      setSaveNotice('Security audit settings saved.')
      setTimeout(() => setSaveNotice(null), 4000)
    } catch (err) {
      // API 400s (e.g. server-side pattern validation) surface here verbatim.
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

      <div className="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-3 gap-4 pt-1">
        <div className="space-y-1.5">
          <span className="block text-xs font-medium text-zinc-300 tracking-wide">Scan Interval (hours)</span>
          <Input
            type="number"
            min={1}
            max={720}
            value={intervalHours}
            onChange={(e) => setIntervalHours(e.target.value)}
            className="bg-zinc-950/80 border-zinc-800 text-xs text-zinc-100 min-h-[44px] sm:min-h-0"
            aria-label="Scan interval in hours"
          />
        </div>
        <div className="space-y-1.5">
          <span className="block text-xs font-medium text-zinc-300 tracking-wide">Minimum Severity Reported</span>
          <Select
            value={minSeverityToReport}
            onChange={(e) => setMinSeverityToReport(e.target.value as SecuritySeverity)}
            className="bg-zinc-950/80 text-xs min-h-[44px] sm:min-h-0"
            aria-label="Minimum severity reported"
          >
            {SECURITY_SEVERITIES.map((severity) => (
              <option key={severity} value={severity}>
                {severity}
              </option>
            ))}
          </Select>
        </div>
        <RoleGate requiredRole="Admin" mode="disable">
          <div className="space-y-1.5">
            <span className="block text-xs font-medium text-zinc-300 tracking-wide">SBOM Scan Timeout (minutes)</span>
            <Input
              type="number"
              min={SBOM_TIMEOUT_MIN_MINUTES}
              value={sbomScanTimeoutMinutes}
              onChange={(e) => setSbomScanTimeoutMinutes(e.target.value)}
              className="bg-zinc-950/80 border-zinc-800 text-xs text-zinc-100 min-h-[44px] sm:min-h-0"
              aria-label="SBOM scan timeout in minutes"
              data-testid="input-sbom-timeout-minutes"
            />
            <span className="block text-[11px] text-zinc-500">
              Per-host syft scan limit in minutes. 0 = Unlimited — relies on the heartbeat reaper.
              API adds +4m headroom for download/upload retries.
            </span>
          </div>
        </RoleGate>
        <RoleGate requiredRole="Admin" mode="disable">
          <div className="space-y-1.5">
            <span className="block text-xs font-medium text-zinc-300 tracking-wide">
              Fleet Concurrent SBOM Collections
            </span>
            <Input
              type="number"
              min={1}
              value={sbomMaxConcurrentCollections}
              onChange={(e) => setSbomMaxConcurrentCollections(e.target.value)}
              className="bg-zinc-950/80 border-zinc-800 text-xs text-zinc-100 min-h-[44px] sm:min-h-0"
              aria-label="Fleet concurrent SBOM collections"
              data-testid="input-sbom-max-concurrent"
            />
            <span className="block text-[11px] text-zinc-500">
              Maximum number of hosts collecting SBOMs simultaneously (default 4).
            </span>
          </div>
        </RoleGate>
        <RoleGate requiredRole="Admin" mode="disable">
          <div className="space-y-1.5">
            <span className="block text-xs font-medium text-zinc-300 tracking-wide">
              Per-Host Chunk Concurrency
            </span>
            <Input
              type="number"
              min={1}
              value={sbomPerHostChunkConcurrency}
              onChange={(e) => setSbomPerHostChunkConcurrency(e.target.value)}
              className="bg-zinc-950/80 border-zinc-800 text-xs text-zinc-100 min-h-[44px] sm:min-h-0"
              aria-label="Per-host chunk concurrency"
              data-testid="input-sbom-chunk-concurrency"
            />
            <span className="block text-[11px] text-zinc-500">
              Syft chunks collected in parallel per host (default 1).
            </span>
          </div>
        </RoleGate>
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
          <ToggleSwitch
            checked={sbomSplitUserDirs}
            onChange={setSbomSplitUserDirs}
            ariaLabel="Split Windows user profiles into separate SBOM chunks"
            label="Split Windows User Profiles (C:\\Users\\*)"
            disabled={updateMutation.isPending}
            testId="toggle-split-user-dirs"
          />
        </div>
      </div>

      <div className="pt-2 border-t border-zinc-800 space-y-3">
        <RoleGate requiredRole="Admin" mode="disable">
          <div className="space-y-1.5">
            <span className="block text-xs font-medium text-zinc-300 tracking-wide">
              Extra SBOM Exclude Patterns
            </span>
            <textarea
              value={sbomExtraExcludesText}
              onChange={(e) => setSbomExtraExcludesText(e.target.value)}
              rows={4}
              spellCheck={false}
              placeholder={'./data/custom/**\n**/sessions/**'}
              className="w-full min-h-[88px] rounded-lg bg-zinc-950/80 border border-zinc-800 px-3 py-2 font-mono text-xs text-zinc-100 placeholder:text-zinc-600 focus:outline-none focus:ring-1 focus:ring-sky-500 resize-y"
              aria-label="Extra SBOM exclude patterns, one glob per line"
              data-testid="input-sbom-extra-excludes"
            />
            <span className="block text-[11px] text-zinc-500">
              Root-relative syft globs using forward slashes (must start with ./, *&#47;, or
              **&#47;). One pattern per line. Applies to all hosts on the next collection, merged
              with the built-in OS/mount excludes and each host&apos;s own patterns.
            </span>
          </div>
        </RoleGate>

        <div className="pt-1">
          <button
            type="button"
            onClick={() => setShowDefaults((prev) => !prev)}
            aria-expanded={showDefaults}
            data-testid="toggle-builtin-sbom-excludes"
            className="flex items-center gap-1.5 text-xs font-medium text-sky-400 hover:text-sky-300 min-h-[44px] sm:min-h-[32px] cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sky-500 rounded-md"
          >
            {showDefaults ? (
              <ChevronDown className="h-3.5 w-3.5" />
            ) : (
              <ChevronRight className="h-3.5 w-3.5" />
            )}
            Built-in default excludes (Linux / Windows)
          </button>
          {showDefaults && (
            <div
              className="mt-2 p-3 rounded-lg bg-zinc-950/70 border border-zinc-800 space-y-3"
              data-testid="builtin-sbom-excludes-panel"
            >
              {defaultsError ? (
                <p className="text-xs text-rose-300">
                  Could not load built-in exclude defaults from the API.
                </p>
              ) : !defaultExcludes ? (
                <p className="text-xs text-zinc-500">Loading built-in default excludes…</p>
              ) : (
                <>
                  <div className="space-y-1.5">
                    <div className="flex items-center gap-2">
                      <span className="text-xs font-semibold text-zinc-200">Linux defaults</span>
                      <Badge variant="default" className="text-[10px] px-1.5 py-0">
                        {defaultExcludes.linux.length}
                      </Badge>
                    </div>
                    <pre
                      className="max-h-40 overflow-y-auto rounded bg-zinc-900/80 border border-zinc-800/80 p-2 font-mono text-[11px] text-zinc-300 whitespace-pre-wrap break-all"
                      data-testid="builtin-sbom-excludes-linux"
                    >
                      {defaultExcludes.linux.join('\n')}
                    </pre>
                    <p className="text-[11px] text-zinc-500">{defaultExcludes.dynamicMountsNote}</p>
                  </div>
                  <div className="space-y-1.5">
                    <div className="flex items-center gap-2">
                      <span className="text-xs font-semibold text-zinc-200">Windows defaults</span>
                      <Badge variant="default" className="text-[10px] px-1.5 py-0">
                        {defaultExcludes.windows.length}
                      </Badge>
                    </div>
                    <pre
                      className="max-h-40 overflow-y-auto rounded bg-zinc-900/80 border border-zinc-800/80 p-2 font-mono text-[11px] text-zinc-300 whitespace-pre-wrap break-all"
                      data-testid="builtin-sbom-excludes-windows"
                    >
                      {defaultExcludes.windows.join('\n')}
                    </pre>
                  </div>
                </>
              )}
            </div>
          )}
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
        {saveNotice && (
          <span
            className={`text-xs ${saveNotice.startsWith('Invalid SBOM') ? 'text-rose-300' : 'text-zinc-400'}`}
            data-testid="security-settings-notice"
          >
            {saveNotice}
          </span>
        )}
      </div>
    </div>
  )
}