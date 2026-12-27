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
} from 'lucide-react'
import { Badge } from '../../components/ui/badge'
import { Button } from '../../components/ui/button'
import { useNetworkOverview } from './useCloudflare'
import type { DriftFindingDto, NetworkOverviewLayerCardDto } from '../../api/cloudflare'

interface NetworkOverviewViewProps {
  onSelectFindingHostname?: (hostname: string) => void
}

type CategoryFilter = 'all' | 'orphaned_dns' | 'target_mismatch' | 'unexpected_exposure' | 'proxy_warning'

export function NetworkOverviewView({ onSelectFindingHostname }: NetworkOverviewViewProps) {
  const { data: overview, isLoading, isFetching, refetch } = useNetworkOverview()
  const [categoryFilter, setCategoryFilter] = useState<CategoryFilter>('all')

  const findings = useMemo(() => overview?.driftAudit?.findings ?? [], [overview])
  const filteredFindings = useMemo(() => {
    if (categoryFilter === 'all') return findings
    return findings.filter((f) => f.category === categoryFilter)
  }, [findings, categoryFilter])

  const categories: { id: CategoryFilter; label: string; count: number }[] = [
    { id: 'all', label: 'All', count: findings.length },
    { id: 'orphaned_dns', label: 'Orphaned', count: findings.filter((f) => f.category === 'orphaned_dns').length },
    { id: 'target_mismatch', label: 'Target Mismatch', count: findings.filter((f) => f.category === 'target_mismatch').length },
    { id: 'unexpected_exposure', label: 'Exposure', count: findings.filter((f) => f.category === 'unexpected_exposure').length },
    { id: 'proxy_warning', label: 'Proxy Warning', count: findings.filter((f) => f.category === 'proxy_warning').length },
  ]

  if (isLoading) {
    return (
      <div className="p-10 text-center text-xs text-zinc-500">
        Loading unified network overview...
      </div>
    )
  }

  return (
    <div className="space-y-6">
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
              Cross-layer correlation across Cloudflare DNS, OPNsense firewall/NAT/WireGuard, and all Kubernetes Ingresses.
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
              </tr>
            </thead>
            <tbody className="divide-y divide-zinc-800/60">
              {filteredFindings.length === 0 ? (
                <tr>
                  <td colSpan={5} className="p-8 text-center text-zinc-500">
                    No drift or exposure findings in this category.
                  </td>
                </tr>
              ) : (
                filteredFindings.map((f) => (
                  <tr
                    key={f.id}
                    onClick={() => onSelectFindingHostname?.(f.hostname)}
                    className="hover:bg-zinc-800/40 transition-colors cursor-pointer"
                  >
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
                  </tr>
                ))
              )}
            </tbody>
          </table>
        </div>

        {/* Mobile Stacked Cards */}
        <div className="md:hidden space-y-2">
          {filteredFindings.length === 0 ? (
            <div className="p-6 text-center text-xs text-zinc-500 border border-dashed border-zinc-800 rounded-xl">
              No drift or exposure findings in this category.
            </div>
          ) : (
            filteredFindings.map((f) => (
              <MobileFindingCard key={f.id} finding={f} onClick={() => onSelectFindingHostname?.(f.hostname)} />
            ))
          )}
        </div>
      </div>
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

function MobileFindingCard({ finding, onClick }: { finding: DriftFindingDto; onClick: () => void }) {
  return (
    <button
      type="button"
      onClick={onClick}
      className="w-full text-left p-3 rounded-xl bg-zinc-950/60 border border-zinc-800 space-y-1.5 min-h-[44px] cursor-pointer"
    >
      <div className="flex items-center justify-between gap-2">
        <SeverityBadge severity={finding.severity} />
        <span className="font-mono text-[10px] text-zinc-400">{finding.category}</span>
      </div>
      <div className="font-mono text-xs font-medium text-zinc-100 break-all">{finding.hostname}</div>
      <div className="text-[11px] text-zinc-400">{finding.evidence}</div>
      <div className="text-[11px] text-sky-400/90">{finding.recommendation}</div>
    </button>
  )
}
