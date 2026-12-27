import { useMemo, useState } from 'react'
import {
  ArrowDown,
  ArrowRight,
  Cloud,
  RefreshCw,
  Shield,
  Network,
  AlertTriangle,
  Info,
  ShieldAlert,
  Search,
  Tags,
  EyeOff,
} from 'lucide-react'
import { Badge } from '../../components/ui/badge'
import { Button } from '../../components/ui/button'
import {
  Dialog,
  DialogHeader,
  DialogTitle,
  DialogDescription,
  DialogBody,
  DialogFooter,
} from '../../components/ui/dialog'
import { Select } from '../../components/ui/select'
import { useAuthUser } from '../auth/useAuthUser'
import { useCloudflareZones, useNetworkOverview, useUpdateCloudflareZone } from './useCloudflare'
import { CLOUDFLARE_EXPOSURE_MODES } from '../../api/cloudflare'
import type { CloudflareZoneDto, DriftFindingDto, NetworkOverviewLayerCardDto } from '../../api/cloudflare'

interface NetworkOverviewViewProps {
  onSelectFindingHostname?: (hostname: string) => void
}

type CategoryFilter = 'all' | 'target_mismatch' | 'unexpected_exposure' | 'proxy_warning'

export function NetworkOverviewView({ onSelectFindingHostname }: NetworkOverviewViewProps) {
  const { data: overview, isLoading, isFetching, refetch } = useNetworkOverview()
  const { data: zones } = useCloudflareZones()
  const updateZoneMutation = useUpdateCloudflareZone()
  const auth = useAuthUser()
  const [categoryFilter, setCategoryFilter] = useState<CategoryFilter>('all')
  const [toast, setToast] = useState<{ message: string; variant: 'success' | 'error' } | null>(null)
  const [classifyTarget, setClassifyTarget] = useState<DriftFindingDto | null>(null)
  const [classifyMode, setClassifyMode] = useState<string>('ignored')

  const findings = useMemo(() => overview?.driftAudit?.findings ?? [], [overview])
  const filteredFindings = useMemo(() => {
    if (categoryFilter === 'all') return findings
    return findings.filter((f) => f.category === categoryFilter)
  }, [findings, categoryFilter])

  const categories: { id: CategoryFilter; label: string; count: number }[] = [
    { id: 'all', label: 'All', count: findings.length },
    { id: 'target_mismatch', label: 'Target Mismatch', count: findings.filter((f) => f.category === 'target_mismatch').length },
    { id: 'unexpected_exposure', label: 'Exposure', count: findings.filter((f) => f.category === 'unexpected_exposure').length },
    { id: 'proxy_warning', label: 'Proxy Warning', count: findings.filter((f) => f.category === 'proxy_warning').length },
  ]

  const zoneByCloudflareId = useMemo(() => {
    const map = new Map<string, CloudflareZoneDto>()
    // Defensive: tolerate non-array payloads (e.g. proxy/error responses) so triage never crashes the overview.
    const list = Array.isArray(zones) ? zones : []
    for (const z of list) map.set(z.zoneId, z)
    return map
  }, [zones])

  const findZone = (finding: DriftFindingDto): CloudflareZoneDto | null =>
    zoneByCloudflareId.get(finding.zoneId) ?? null

  const zonesReady = Boolean(zones)
  const triageBusy = updateZoneMutation.isPending

  const applyOverride = async (finding: DriftFindingDto, mode: string): Promise<boolean> => {
    const zone = findZone(finding)
    if (!zone) {
      setToast({
        message: `Zone ${finding.zoneName} is still loading — try again in a moment.`,
        variant: 'error',
      })
      return false
    }
    try {
      await updateZoneMutation.mutateAsync({
        zoneId: zone.zoneId,
        request: {
          expectedExposureOverrides: {
            ...(zone.expectedExposureOverrides ?? {}),
            [finding.hostname.toLowerCase()]: mode,
          },
        },
      })
      setToast({
        message:
          mode === 'ignored'
            ? `Ignoring ${finding.hostname} — drift checks suppressed for this record.`
            : `Classified ${finding.hostname} as "${mode}".`,
        variant: 'success',
      })
      return true
    } catch (err) {
      setToast({
        message: err instanceof Error ? err.message : 'Failed to update zone exposure overrides.',
        variant: 'error',
      })
      return false
    }
  }

  const handleIgnore = (finding: DriftFindingDto) => void applyOverride(finding, 'ignored')

  const openClassify = (finding: DriftFindingDto) => {
    const zone = findZone(finding)
    const current = zone?.expectedExposureOverrides?.[finding.hostname.toLowerCase()]
    setClassifyMode(
      CLOUDFLARE_EXPOSURE_MODES.some((m) => m.value === current) ? (current as string) : 'ignored'
    )
    setClassifyTarget(finding)
  }

  const handleClassifySave = async () => {
    if (!classifyTarget) return
    const ok = await applyOverride(classifyTarget, classifyMode)
    if (ok) setClassifyTarget(null)
  }

  if (isLoading) {
    return (
      <div className="p-10 text-center text-xs text-zinc-500">
        Loading unified network overview...
      </div>
    )
  }

  return (
    <div className="space-y-6">
      {toast && (
        <div
          role={toast.variant === 'error' ? 'alert' : 'status'}
          className={`p-3 rounded-xl border text-xs ${
            toast.variant === 'error'
              ? 'bg-rose-950/30 border-rose-800/50 text-rose-300'
              : 'bg-emerald-950/30 border-emerald-800/50 text-emerald-300'
          }`}
        >
          {toast.message}
        </div>
      )}

      {/* Option A: Unified Traffic Path Overview */}
      <div className="space-y-3">
        <div className="flex items-center justify-between">
          <div>
            <h3 className="text-sm font-semibold text-zinc-100">Unified Traffic Path</h3>
            <p className="text-xs text-zinc-400">Cloudflare Edge → OPNsense Firewall → UniFi &amp; Kubernetes Ingress</p>
          </div>
          <Button
            variant="outline"
            size="sm"
            className="min-h-[44px] md:min-h-0 gap-1.5"
            onClick={() => refetch()}
            disabled={isFetching}
          >
            <RefreshCw className={`h-3.5 w-3.5 ${isFetching ? 'animate-spin' : ''}`} />
            Refresh Audit
          </Button>
        </div>

        <div className="flex flex-col md:flex-row items-stretch gap-3">
          {overview?.cloudflare && overview?.opnsense && overview?.clusterAndUniFi && (
            <>
              <LayerCard card={overview.cloudflare} icon={Cloud} />
              <TrafficConnector label="WAN" />
              <LayerCard card={overview.opnsense} icon={Shield} />
              <TrafficConnector label="LAN" />
              <LayerCard card={overview.clusterAndUniFi} icon={Network} />
            </>
          )}
        </div>
      </div>

      {/* Drift & Exposure Audit Panel */}
      <div className="bg-zinc-900/60 border border-zinc-800 rounded-xl p-4 space-y-4">
        <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-2">
          <div>
            <h3 className="text-sm font-semibold text-zinc-100">Drift &amp; Exposure Audit</h3>
            <p className="text-xs text-zinc-400">
              Actionable misconfiguration &amp; exposure checks across Cloudflare DNS, OPNsense firewall/NAT/WireGuard, and Kubernetes Ingresses.
              CNAME chains, external SaaS targets, and originless proxy placeholders are excluded automatically.
            </p>
          </div>
          {overview?.driftAudit?.detectedWanIp && (
            <Badge variant="default" className="font-mono text-[11px] w-fit">
              WAN IP: {overview.driftAudit.detectedWanIp}
            </Badge>
          )}
        </div>

        {/* Layer Source Status Chips */}
        {overview?.driftAudit?.sourceStatuses && (
          <div className="flex flex-wrap gap-2">
            <SourceStatusChip label="Cloudflare" status={overview.driftAudit.sourceStatuses.cloudflare.status} message={overview.driftAudit.sourceStatuses.cloudflare.message} />
            <SourceStatusChip label="OPNsense WAN" status={overview.driftAudit.sourceStatuses.opnsenseWan.status} message={overview.driftAudit.sourceStatuses.opnsenseWan.message} />
            <SourceStatusChip label="Filter Rules" status={overview.driftAudit.sourceStatuses.opnsenseFilterRules.status} message={overview.driftAudit.sourceStatuses.opnsenseFilterRules.message} />
            <SourceStatusChip label="NAT / DNAT" status={overview.driftAudit.sourceStatuses.opnsenseNat.status} message={overview.driftAudit.sourceStatuses.opnsenseNat.message} />
            <SourceStatusChip label="WireGuard" status={overview.driftAudit.sourceStatuses.opnsenseWireGuard.status} message={overview.driftAudit.sourceStatuses.opnsenseWireGuard.message} />
            <SourceStatusChip label="Kubernetes" status={overview.driftAudit.sourceStatuses.kubernetes.status} message={overview.driftAudit.sourceStatuses.kubernetes.message} />
          </div>
        )}

        {/* Category Filter Chips */}
        <div className="flex flex-wrap gap-2">
          {categories.map((cat) => (
            <button
              key={cat.id}
              type="button"
              onClick={() => setCategoryFilter(cat.id)}
              className={`px-3 py-1.5 min-h-[36px] md:min-h-0 rounded-full text-xs font-medium border transition-colors cursor-pointer ${
                categoryFilter === cat.id
                  ? 'bg-sky-500/20 border-sky-500/60 text-sky-200'
                  : 'bg-zinc-950/60 border-zinc-800 text-zinc-400 hover:text-zinc-200'
              }`}
            >
              {cat.label} ({cat.count})
            </button>
          ))}
        </div>

        {/* Desktop Table */}
        <div className="hidden md:block border border-zinc-800 rounded-lg overflow-hidden bg-zinc-950/40">
          <table className="w-full text-left text-xs">
            <thead className="bg-zinc-950/80 border-b border-zinc-800 text-zinc-400">
              <tr>
                <th className="py-2.5 px-3 font-medium">Severity</th>
                <th className="py-2.5 px-3 font-medium">Category</th>
                <th className="py-2.5 px-3 font-medium">Hostname</th>
                <th className="py-2.5 px-3 font-medium">Target</th>
                <th className="py-2.5 px-3 font-medium">Evidence &amp; Recommendation</th>
                <th className="py-2.5 px-3 font-medium">Actions</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-zinc-800/60">
              {filteredFindings.length === 0 ? (
                <tr>
                  <td colSpan={6} className="p-8 text-center text-zinc-500">
                    No actionable misconfiguration findings in this category.
                  </td>
                </tr>
              ) : (
                filteredFindings.map((f) => {
                  const zone = findZone(f)
                  const triageDisabled = !zonesReady || !zone || triageBusy
                  return (
                    <tr key={f.id} className="hover:bg-zinc-800/40 transition-colors">
                      <td className="py-2.5 px-3"><SeverityBadge severity={f.severity} /></td>
                      <td className="py-2.5 px-3 font-mono text-[11px] text-zinc-300">{f.category}</td>
                      <td className="py-2.5 px-3 font-mono text-zinc-100">{f.hostname}</td>
                      <td className="py-2.5 px-3 font-mono text-zinc-400">
                        {f.currentTarget || '—'}
                        {f.expectedTarget ? ` → ${f.expectedTarget}` : ''}
                      </td>
                      <td className="py-2.5 px-3 text-zinc-300">
                        <div>{f.evidence}</div>
                        <div className="text-[11px] text-zinc-500 mt-0.5">{f.recommendation}</div>
                      </td>
                      <td className="py-2.5 px-3">
                        <div className="flex items-center gap-1.5">
                          <Button
                            variant="outline"
                            size="sm"
                            className="min-h-[36px] md:min-h-0 px-2"
                            title={`View DNS record for ${f.hostname}`}
                            aria-label={`View DNS for ${f.hostname}`}
                            onClick={() => onSelectFindingHostname?.(f.hostname)}
                          >
                            <Search className="h-3.5 w-3.5" />
                          </Button>
                          {auth.isOperator && (
                            <>
                              <Button
                                variant="outline"
                                size="sm"
                                className="min-h-[36px] md:min-h-0 px-2"
                                title={`Classify ${f.hostname}`}
                                aria-label={`Classify ${f.hostname}`}
                                disabled={triageDisabled}
                                onClick={() => openClassify(f)}
                              >
                                <Tags className="h-3.5 w-3.5" />
                              </Button>
                              <Button
                                variant="outline"
                                size="sm"
                                className="min-h-[36px] md:min-h-0 px-2 text-rose-400"
                                title={`Ignore ${f.hostname}`}
                                aria-label={`Ignore ${f.hostname}`}
                                disabled={triageDisabled}
                                onClick={() => handleIgnore(f)}
                              >
                                <EyeOff className="h-3.5 w-3.5" />
                              </Button>
                            </>
                          )}
                        </div>
                      </td>
                    </tr>
                  )
                })
              )}
            </tbody>
          </table>
        </div>

        {/* Mobile Stacked Cards */}
        <div className="md:hidden space-y-2">
          {filteredFindings.length === 0 ? (
            <div className="p-6 text-center text-xs text-zinc-500 border border-dashed border-zinc-800 rounded-xl">
              No actionable misconfiguration findings in this category.
            </div>
          ) : (
            filteredFindings.map((f) => {
              const zone = findZone(f)
              const triageDisabled = !zonesReady || !zone || triageBusy
              return (
                <MobileFindingCard
                  key={f.id}
                  finding={f}
                  canTriage={auth.isOperator}
                  triageDisabled={triageDisabled}
                  onViewDns={() => onSelectFindingHostname?.(f.hostname)}
                  onClassify={() => openClassify(f)}
                  onIgnore={() => handleIgnore(f)}
                />
              )
            })
          )}
        </div>
      </div>

      {/* Inline Classify Dialog */}
      <Dialog open={classifyTarget !== null} onClose={() => setClassifyTarget(null)} maxWidth="md">
        <DialogHeader onClose={() => setClassifyTarget(null)}>
          <div className="flex items-center gap-2">
            <Tags className="h-4 w-4 text-sky-400" />
            <DialogTitle>Classify Finding</DialogTitle>
          </div>
          <DialogDescription>
            Assign an exposure classification to suppress or re-tune drift checks for this hostname.
          </DialogDescription>
        </DialogHeader>
        <DialogBody className="space-y-4">
          {classifyTarget && (
            <>
              <div className="p-3 rounded-lg bg-zinc-950/60 border border-zinc-800 space-y-1">
                <div className="font-mono text-xs text-zinc-100 break-all">
                  {classifyTarget.hostname}
                  <span className="text-zinc-500"> · {classifyTarget.zoneName}</span>
                </div>
                <div className="text-[11px] text-zinc-400">
                  <Badge variant={classifyTarget.severity === 'critical' ? 'destructive' : 'warning'} className="text-[10px] mr-1.5">
                    {classifyTarget.category}
                  </Badge>
                  {classifyTarget.evidence}
                </div>
              </div>
              <Select
                label="Exposure Classification"
                value={classifyMode}
                onChange={(e) => setClassifyMode(e.target.value)}
                helperText="'Ignored' and 'External / Third-party' records are excluded from all drift checks."
              >
                {CLOUDFLARE_EXPOSURE_MODES.map((mode) => (
                  <option key={mode.value} value={mode.value}>
                    {mode.label}
                  </option>
                ))}
              </Select>
            </>
          )}
        </DialogBody>
        <DialogFooter>
          <Button type="button" variant="outline" size="sm" className="min-h-[44px] md:min-h-0" onClick={() => setClassifyTarget(null)}>
            Cancel
          </Button>
          <Button
            type="button"
            variant="primary"
            size="sm"
            className="min-h-[44px] md:min-h-0"
            disabled={triageBusy}
            onClick={() => void handleClassifySave()}
          >
            {triageBusy ? 'Saving...' : 'Save Classification'}
          </Button>
        </DialogFooter>
      </Dialog>
    </div>
  )
}

function LayerCard({ card, icon: Icon }: { card: NetworkOverviewLayerCardDto; icon: typeof Cloud }) {
  const badgeVariant = card.status === 'ok' ? 'success' : card.status === 'unsupported' ? 'warning' : 'default'
  return (
    <div className="flex-1 bg-zinc-900/80 border border-zinc-800 rounded-xl p-4 space-y-3">
      <div className="flex items-center justify-between gap-2">
        <div className="flex items-center gap-2">
          <Icon className="h-5 w-5 text-sky-400" />
          <span className="text-xs font-semibold text-zinc-100">{card.layer}</span>
        </div>
        <Badge variant={badgeVariant} className="text-[10px] capitalize">{card.status}</Badge>
      </div>
      <div className="text-sm font-medium text-zinc-200">{card.headline}</div>
      <div className="grid grid-cols-2 gap-2 pt-2 border-t border-zinc-800/80 text-[11px]">
        {Object.entries(card.metrics).map(([k, v]) => (
          <div key={k} className="space-y-0.5">
            <div className="text-zinc-500">{k}</div>
            <div className="font-mono text-zinc-200">{v}</div>
          </div>
        ))}
      </div>
    </div>
  )
}

function TrafficConnector({ label }: { label: string }) {
  return (
    <div className="flex md:flex-col items-center justify-center gap-1 py-1 md:py-0 md:px-1 text-zinc-500">
      <ArrowDown className="h-4 w-4 md:hidden" />
      <ArrowRight className="h-4 w-4 hidden md:block" />
      <span className="text-[10px] font-mono uppercase">{label}</span>
    </div>
  )
}

function SourceStatusChip({ label, status, message }: { label: string; status: string; message?: string | null }) {
  const variant = status === 'ok' ? 'success' : status === 'unsupported' ? 'warning' : 'default'
  return (
    <span title={message || status}>
      <Badge variant={variant} className="text-[10px] font-mono">
        {label}: {status}
      </Badge>
    </span>
  )
}

function SeverityBadge({ severity }: { severity: string }) {
  if (severity === 'critical') {
    return (
      <Badge variant="destructive" className="gap-1 text-[10px]">
        <ShieldAlert className="h-3 w-3" />
        Critical
      </Badge>
    )
  }
  if (severity === 'warning') {
    return (
      <Badge variant="warning" className="gap-1 text-[10px]">
        <AlertTriangle className="h-3 w-3" />
        Warning
      </Badge>
    )
  }
  return (
    <Badge variant="default" className="gap-1 text-[10px]">
      <Info className="h-3 w-3" />
      Info
    </Badge>
  )
}

interface MobileFindingCardProps {
  finding: DriftFindingDto
  canTriage: boolean
  triageDisabled: boolean
  onViewDns: () => void
  onClassify: () => void
  onIgnore: () => void
}

function MobileFindingCard({ finding, canTriage, triageDisabled, onViewDns, onClassify, onIgnore }: MobileFindingCardProps) {
  return (
    <div className="w-full text-left p-3 rounded-xl bg-zinc-950/60 border border-zinc-800 space-y-1.5">
      <div className="flex items-center justify-between gap-2">
        <SeverityBadge severity={finding.severity} />
        <span className="font-mono text-[10px] text-zinc-400">{finding.category}</span>
      </div>
      <div className="font-mono text-xs font-medium text-zinc-100 break-all">{finding.hostname}</div>
      <div className="text-[11px] text-zinc-400">{finding.evidence}</div>
      <div className="text-[11px] text-sky-400/90">{finding.recommendation}</div>
      <div className="flex flex-wrap items-center gap-2 pt-1.5 border-t border-zinc-800/60">
        <Button
          variant="outline"
          size="sm"
          className="min-h-[44px] gap-1.5"
          aria-label={`View DNS for ${finding.hostname}`}
          onClick={onViewDns}
        >
          <Search className="h-3.5 w-3.5" />
          View DNS
        </Button>
        {canTriage && (
          <>
            <Button
              variant="outline"
              size="sm"
              className="min-h-[44px] gap-1.5"
              aria-label={`Classify ${finding.hostname}`}
              disabled={triageDisabled}
              onClick={onClassify}
            >
              <Tags className="h-3.5 w-3.5" />
              Classify
            </Button>
            <Button
              variant="outline"
              size="sm"
              className="min-h-[44px] gap-1.5 text-rose-400"
              aria-label={`Ignore ${finding.hostname}`}
              disabled={triageDisabled}
              onClick={onIgnore}
            >
              <EyeOff className="h-3.5 w-3.5" />
              Ignore
            </Button>
          </>
        )}
      </div>
    </div>
  )
}