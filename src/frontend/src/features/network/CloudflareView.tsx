import { useEffect, useMemo, useState } from 'react'
import {
  Cloud,
  CloudOff,
  Flame,
  Globe,
  History,
  KeyRound,
  Pencil,
  Plus,
  RefreshCw,
  ShieldCheck,
  Sliders,
  Trash2,
  Activity,
} from 'lucide-react'
import { Button } from '../../components/ui/button'
import { Badge } from '../../components/ui/badge'
import { Select } from '../../components/ui/select'
import { MetricStrip } from '../../components/ui/metric-strip'
import {
  TableToolbar,
  TableToolbarSearch,
  TableToolbarGroup,
} from '../../components/ui/table-toolbar'
import {
  useCloudflareConfig,
  useCloudflareDnsRecords,
  useCloudflareZones,
  useCloudflareZoneStatus,
  useSyncCloudflareZone,
  useUpdateCloudflareDnsRecord,
} from './useCloudflare'
import { useAuthUser } from '../auth/useAuthUser'
import { CLOUDFLARE_RECORD_TYPES, type CloudflareDnsRecordDto } from '../../api/cloudflare'
import { CloudflareConfigModal } from './CloudflareConfigModal'
import { CloudflareZoneSettingsModal } from './CloudflareZoneSettingsModal'
import { CloudflareDnsRecordModal } from './CloudflareDnsRecordModal'
import { CloudflareDeleteRecordModal } from './CloudflareDeleteRecordModal'
import { CloudflarePurgeCacheModal } from './CloudflarePurgeCacheModal'
import { CloudflareSnapshotsDrawer } from './CloudflareSnapshotsDrawer'

interface CloudflareViewProps {
  initialSearch?: string
}

export function CloudflareView({ initialSearch = '' }: CloudflareViewProps) {
  const auth = useAuthUser()
  const { data: config } = useCloudflareConfig()
  const { data: zones = [], isLoading: zonesLoading } = useCloudflareZones()

  const [selectedZoneId, setSelectedZoneId] = useState<string | null>(null)
  const [searchTerm, setSearchTerm] = useState(initialSearch)
  const [typeFilter, setTypeFilter] = useState('')
  const [proxyFilter, setProxyFilter] = useState<'all' | 'proxied' | 'dns-only'>('all')
  const [toast, setToast] = useState<{ message: string; variant: 'success' | 'error' } | null>(null)

  // Modals / Drawers
  const [configOpen, setConfigOpen] = useState(false)
  const [zoneSettingsOpen, setZoneSettingsOpen] = useState(false)
  const [recordModalOpen, setRecordModalOpen] = useState(false)
  const [editingRecord, setEditingRecord] = useState<CloudflareDnsRecordDto | null>(null)
  const [deletingRecord, setDeletingRecord] = useState<CloudflareDnsRecordDto | null>(null)
  const [purgeOpen, setPurgeOpen] = useState(false)
  const [historyOpen, setHistoryOpen] = useState(false)

  useEffect(() => {
    if (initialSearch) setSearchTerm(initialSearch)
  }, [initialSearch])

  const activeZoneId = selectedZoneId || zones[0]?.zoneId || null
  const activeZone = zones.find((z) => z.zoneId === activeZoneId) || null

  const { data: status } = useCloudflareZoneStatus(activeZoneId)
  const { data: records = [], isLoading: recordsLoading } = useCloudflareDnsRecords(activeZoneId)
  const syncMutation = useSyncCloudflareZone()
  const updateRecordMutation = useUpdateCloudflareDnsRecord()

  const showToast = (message: string, variant: 'success' | 'error' = 'success') => {
    setToast({ message, variant })
    setTimeout(() => setToast((prev) => (prev?.message === message ? null : prev)), 4000)
  }

  const filteredRecords = useMemo(() => {
    return records.filter((r) => {
      if (typeFilter && r.type.toUpperCase() !== typeFilter) return false
      if (proxyFilter === 'proxied' && !r.proxied) return false
      if (proxyFilter === 'dns-only' && r.proxied) return false
      if (searchTerm.trim()) {
        const q = searchTerm.toLowerCase()
        return (
          r.name.toLowerCase().includes(q) ||
          r.content.toLowerCase().includes(q) ||
          (r.comment?.toLowerCase().includes(q) ?? false)
        )
      }
      return true
    })
  }, [records, typeFilter, proxyFilter, searchTerm])

  const handleSync = async () => {
    if (!activeZoneId) return
    try {
      const res = await syncMutation.mutateAsync(activeZoneId)
      if (res.deduplicated) {
        showToast(`Synced ${res.zoneName}: ${res.recordCount} records (unchanged, snapshot deduplicated).`)
      } else if (res.snapshotCreated) {
        showToast(`Synced ${res.zoneName}: ${res.recordCount} records (new snapshot captured).`)
      } else {
        showToast(`Sync issue for ${res.zoneName}: ${res.message || res.sourceStatus}`, 'error')
      }
    } catch (err) {
      showToast(err instanceof Error ? err.message : 'Failed to sync zone.', 'error')
    }
  }

  const handleToggleProxy = async (rec: CloudflareDnsRecordDto) => {
    if (!activeZoneId || !rec.proxiable || !auth.isOperator) return
    try {
      await updateRecordMutation.mutateAsync({
        zoneId: activeZoneId,
        recordId: rec.id,
        request: {
          name: rec.name,
          type: rec.type,
          content: rec.content,
          ttl: rec.ttl,
          proxied: !rec.proxied,
          priority: rec.priority ?? null,
          comment: rec.comment ?? null,
        },
      })
      showToast(`${rec.name} switched to ${!rec.proxied ? 'Proxied' : 'DNS-only'}.`)
    } catch (err) {
      showToast(
        err instanceof Error ? err.message : `Failed to update proxy status for ${rec.name}.`,
        'error'
      )
    }
  }

  if (!config?.hasApiToken && zones.length === 0 && !zonesLoading) {
    return (
      <div className="border border-dashed border-zinc-800 rounded-2xl p-10 text-center max-w-xl mx-auto space-y-4 bg-zinc-900/40">
        <div className="p-3 bg-sky-500/10 text-sky-400 rounded-2xl w-fit mx-auto border border-sky-500/20">
          <Cloud className="h-8 w-8" />
        </div>
        <div className="space-y-1">
          <h3 className="text-base font-semibold text-zinc-100">Cloudflare Not Configured</h3>
          <p className="text-xs text-zinc-400">
            Add a single scoped Cloudflare API token to auto-discover zones, cache hourly DNS snapshots, run drift audits, and manage records safely.
          </p>
        </div>
        {auth.isAdmin && (
          <Button variant="primary" size="sm" className="min-h-[44px] md:min-h-0 gap-2" onClick={() => setConfigOpen(true)}>
            <KeyRound className="h-4 w-4" />
            Configure Token
          </Button>
        )}
        <CloudflareConfigModal open={configOpen} onClose={() => setConfigOpen(false)} config={config} onSaved={showToast} />
      </div>
    )
  }

  const totalRecords = status?.totalRecords ?? records.length
  const proxiedRecords = status?.proxiedRecords ?? records.filter((r) => r.proxied).length
  const sslSummary = status?.sslMode ? status.sslMode : 'Unknown'
  const certSubtext = status?.certDaysRemaining != null ? `${status.certDaysRemaining}d cert remaining` : 'Cert expiry unavailable'
  const analyticsOk = status?.edgeMetrics?.sourceStatus === 'ok'
  const requestsText = analyticsOk && status?.edgeMetrics?.requests24h != null
    ? status.edgeMetrics.requests24h.toLocaleString()
    : 'N/A'
  const cacheSubtext = analyticsOk && status?.edgeMetrics?.cacheHitPercent != null
    ? `${status.edgeMetrics.cacheHitPercent}% cached (24h)`
    : status?.edgeMetrics?.message || 'Analytics unavailable'

  return (
    <div className="space-y-4">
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

      {/* Header Control Bar */}
      <div className="flex flex-col lg:flex-row lg:items-center justify-between gap-3 bg-zinc-900/60 border border-zinc-800 rounded-xl p-3">
        <div className="flex items-center gap-2 min-w-0">
          <Globe className="h-4 w-4 text-sky-400 shrink-0" />
          <Select
            aria-label="Zone Switcher"
            value={activeZoneId || ''}
            onChange={(e) => setSelectedZoneId(e.target.value)}
            className="h-10 md:h-9 text-xs font-mono min-w-[200px]"
          >
            {zones.map((z) => (
              <option key={z.zoneId} value={z.zoneId}>
                {z.name} {!z.enabled ? '(paused)' : ''}
              </option>
            ))}
          </Select>
          {activeZone?.lastSyncedAt && (
            <span className="hidden xl:inline text-[11px] text-zinc-500">
              Synced {new Date(activeZone.lastSyncedAt).toLocaleString()}
            </span>
          )}
        </div>

        <div className="flex flex-wrap items-center gap-2">
          <Button variant="outline" size="sm" className="min-h-[44px] md:min-h-0 gap-1.5" onClick={() => setHistoryOpen(true)} disabled={!activeZone}>
            <History className="h-3.5 w-3.5" />
            History
          </Button>
          {auth.isOperator && activeZone && (
            <>
              <Button variant="outline" size="sm" className="min-h-[44px] md:min-h-0 gap-1.5" onClick={() => setZoneSettingsOpen(true)}>
                <Sliders className="h-3.5 w-3.5" />
                Zone Settings
              </Button>
              <Button variant="outline" size="sm" className="min-h-[44px] md:min-h-0 gap-1.5 text-amber-300" onClick={() => setPurgeOpen(true)}>
                <Flame className="h-3.5 w-3.5" />
                Purge Cache
              </Button>
              <Button
                variant="outline"
                size="sm"
                className="min-h-[44px] md:min-h-0 gap-1.5"
                onClick={handleSync}
                disabled={syncMutation.isPending}
              >
                <RefreshCw className={`h-3.5 w-3.5 ${syncMutation.isPending ? 'animate-spin' : ''}`} />
                Sync Now
              </Button>
              <Button
                variant="primary"
                size="sm"
                className="min-h-[44px] md:min-h-0 gap-1.5"
                onClick={() => {
                  setEditingRecord(null)
                  setRecordModalOpen(true)
                }}
              >
                <Plus className="h-3.5 w-3.5" />
                Add Record
              </Button>
            </>
          )}
          {auth.isAdmin && (
            <Button variant="outline" size="sm" className="min-h-[44px] md:min-h-0 gap-1.5" onClick={() => setConfigOpen(true)}>
              <KeyRound className="h-3.5 w-3.5" />
              Configure Token
            </Button>
          )}
        </div>
      </div>

      {/* KPI Strip */}
      <MetricStrip
        items={[
          {
            id: 'cf-total',
            label: 'Total Records',
            value: totalRecords,
            icon: Globe,
            iconColor: 'text-sky-400',
            subtext: activeZone?.name || 'Zone',
          },
          {
            id: 'cf-proxied',
            label: 'Proxied Ratio',
            value: `${proxiedRecords}/${totalRecords}`,
            icon: Cloud,
            iconColor: 'text-orange-400',
            subtext: `${Math.max(0, totalRecords - proxiedRecords)} DNS-only`,
          },
          {
            id: 'cf-ssl',
            label: 'SSL / TLS Mode',
            value: sslSummary,
            icon: ShieldCheck,
            iconColor: 'text-emerald-400',
            subtext: certSubtext,
          },
          {
            id: 'cf-analytics',
            label: '24h Requests',
            value: requestsText,
            icon: Activity,
            iconColor: analyticsOk ? 'text-sky-400' : 'text-zinc-500',
            subtext: cacheSubtext,
          },
        ]}
      />

      {/* Unified Filter Toolbar */}
      <TableToolbar>
        <TableToolbarSearch
          placeholder="Search DNS name, content, or comment..."
          value={searchTerm}
          onChange={setSearchTerm}
        />
        <TableToolbarGroup>
          <Select aria-label="Filter by record type" value={typeFilter} onChange={(e) => setTypeFilter(e.target.value)} className="h-9 text-xs w-28">
            <option value="">All Types</option>
            {CLOUDFLARE_RECORD_TYPES.map((t) => (
              <option key={t} value={t}>{t}</option>
            ))}
          </Select>
          <Select
            aria-label="Filter by proxy status"
            value={proxyFilter}
            onChange={(e) => setProxyFilter(e.target.value as 'all' | 'proxied' | 'dns-only')}
            className="h-9 text-xs w-32"
          >
            <option value="all">All Proxy</option>
            <option value="proxied">Proxied</option>
            <option value="dns-only">DNS-only</option>
          </Select>
        </TableToolbarGroup>
      </TableToolbar>

      {/* Desktop Dense DataTable */}
      <div className="hidden md:block border border-zinc-800 rounded-xl overflow-hidden bg-zinc-900/60">
        <table className="w-full text-left text-xs">
          <thead className="bg-zinc-950/60 border-b border-zinc-800 text-zinc-400">
            <tr>
              <th className="py-2.5 px-3 font-medium">Type</th>
              <th className="py-2.5 px-3 font-medium">Name</th>
              <th className="py-2.5 px-3 font-medium">Content</th>
              <th className="py-2.5 px-3 font-medium">Proxy</th>
              <th className="py-2.5 px-3 font-medium">TTL</th>
              <th className="py-2.5 px-3 font-medium text-right">Actions</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-zinc-800/60">
            {recordsLoading ? (
              <tr>
                <td colSpan={6} className="p-8 text-center text-zinc-500">Loading DNS records...</td>
              </tr>
            ) : filteredRecords.length === 0 ? (
              <tr>
                <td colSpan={6} className="p-8 text-center text-zinc-500">
                  {records.length === 0 ? 'No cached DNS records yet. Click Sync Now.' : 'No records match your filters.'}
                </td>
              </tr>
            ) : (
              filteredRecords.map((rec) => (
                <tr key={rec.id} className="hover:bg-zinc-800/40 transition-colors">
                  <td className="py-2 px-3">
                    <Badge variant="default" className="font-mono text-[10px]">{rec.type}</Badge>
                  </td>
                  <td className="py-2 px-3 font-mono text-zinc-100">{rec.name}</td>
                  <td className="py-2 px-3 font-mono text-zinc-300 max-w-[320px] truncate" title={rec.content}>{rec.content}</td>
                  <td className="py-2 px-3">
                    <ProxyPill record={rec} disabled={!auth.isOperator || !rec.proxiable || updateRecordMutation.isPending} onClick={() => handleToggleProxy(rec)} />
                  </td>
                  <td className="py-2 px-3 font-mono text-zinc-400">{rec.ttl === 1 ? 'Auto' : `${rec.ttl}s`}</td>
                  <td className="py-2 px-3 text-right">
                    {auth.isOperator && (
                      <div className="inline-flex items-center gap-1">
                        <Button
                          variant="outline"
                          size="sm"
                          aria-label={`Edit ${rec.name}`}
                          onClick={() => {
                            setEditingRecord(rec)
                            setRecordModalOpen(true)
                          }}
                        >
                          <Pencil className="h-3.5 w-3.5" />
                        </Button>
                        <Button
                          variant="outline"
                          size="sm"
                          aria-label={`Delete ${rec.name}`}
                          className="text-rose-400 hover:bg-rose-950/30"
                          onClick={() => setDeletingRecord(rec)}
                        >
                          <Trash2 className="h-3.5 w-3.5" />
                        </Button>
                      </div>
                    )}
                  </td>
                </tr>
              ))
            )}
          </tbody>
        </table>
      </div>

      {/* Mobile Stacked Cards */}
      <div className="md:hidden space-y-2">
        {recordsLoading ? (
          <div className="p-6 text-center text-xs text-zinc-500">Loading DNS records...</div>
        ) : filteredRecords.length === 0 ? (
          <div className="p-6 text-center text-xs text-zinc-500 border border-dashed border-zinc-800 rounded-xl">
            {records.length === 0 ? 'No cached DNS records yet. Tap Sync Now.' : 'No records match your filters.'}
          </div>
        ) : (
          filteredRecords.map((rec) => (
            <div key={rec.id} className="p-3 rounded-xl bg-zinc-900/70 border border-zinc-800 space-y-2">
              <div className="flex items-start justify-between gap-2">
                <div className="min-w-0">
                  <div className="flex items-center gap-2">
                    <Badge variant="default" className="font-mono text-[10px]">{rec.type}</Badge>
                    <span className="font-mono text-xs font-medium text-zinc-100 truncate">{rec.name}</span>
                  </div>
                  <div className="font-mono text-[11px] text-zinc-400 break-all mt-1">{rec.content}</div>
                </div>
                <ProxyPill record={rec} disabled={!auth.isOperator || !rec.proxiable || updateRecordMutation.isPending} onClick={() => handleToggleProxy(rec)} />
              </div>
              <div className="flex items-center justify-between pt-2 border-t border-zinc-800/70">
                <span className="text-[11px] font-mono text-zinc-500">TTL: {rec.ttl === 1 ? 'Auto' : `${rec.ttl}s`}</span>
                {auth.isOperator && (
                  <div className="flex items-center gap-2">
                    <Button
                      variant="outline"
                      size="sm"
                      className="min-h-[44px] min-w-[44px]"
                      aria-label={`Edit ${rec.name}`}
                      onClick={() => {
                        setEditingRecord(rec)
                        setRecordModalOpen(true)
                      }}
                    >
                      <Pencil className="h-4 w-4" />
                    </Button>
                    <Button
                      variant="outline"
                      size="sm"
                      className="min-h-[44px] min-w-[44px] text-rose-400"
                      aria-label={`Delete ${rec.name}`}
                      onClick={() => setDeletingRecord(rec)}
                    >
                      <Trash2 className="h-4 w-4" />
                    </Button>
                  </div>
                )}
              </div>
            </div>
          ))
        )}
      </div>

      {/* Modals & Drawers */}
      <CloudflareConfigModal open={configOpen} onClose={() => setConfigOpen(false)} config={config} onSaved={showToast} />
      {activeZone && (
        <>
          <CloudflareZoneSettingsModal open={zoneSettingsOpen} onClose={() => setZoneSettingsOpen(false)} zone={activeZone} onSaved={showToast} />
          <CloudflareDnsRecordModal
            open={recordModalOpen}
            onClose={() => setRecordModalOpen(false)}
            zoneId={activeZone.zoneId}
            zoneName={activeZone.name}
            record={editingRecord}
            onSaved={showToast}
          />
          <CloudflareDeleteRecordModal
            open={Boolean(deletingRecord)}
            onClose={() => setDeletingRecord(null)}
            zoneId={activeZone.zoneId}
            record={deletingRecord}
            onDeleted={showToast}
          />
          <CloudflarePurgeCacheModal
            open={purgeOpen}
            onClose={() => setPurgeOpen(false)}
            zoneId={activeZone.zoneId}
            zoneName={activeZone.name}
            onPurged={showToast}
          />
          <CloudflareSnapshotsDrawer
            open={historyOpen}
            onClose={() => setHistoryOpen(false)}
            zoneId={activeZone.zoneId}
            zoneName={activeZone.name}
            onRestored={showToast}
          />
        </>
      )}
    </div>
  )
}

function ProxyPill({
  record,
  disabled,
  onClick,
}: {
  record: CloudflareDnsRecordDto
  disabled: boolean
  onClick: () => void
}) {
  if (!record.proxiable) {
    return (
      <span className="inline-flex items-center gap-1 px-2 py-1 rounded-full text-[10px] font-medium bg-zinc-800/70 text-zinc-500 border border-zinc-700/60">
        <CloudOff className="h-3 w-3" />
        DNS-only
      </span>
    )
  }

  return (
    <button
      type="button"
      disabled={disabled}
      onClick={onClick}
      className={`inline-flex items-center gap-1 px-2.5 py-1 min-h-[32px] md:min-h-0 rounded-full text-[10px] font-semibold border transition-colors cursor-pointer disabled:opacity-60 disabled:cursor-not-allowed ${
        record.proxied
          ? 'bg-orange-500/15 text-orange-300 border-orange-500/40 hover:bg-orange-500/25'
          : 'bg-zinc-800/80 text-zinc-300 border-zinc-700 hover:bg-zinc-700/80'
      }`}
    >
      {record.proxied ? <Cloud className="h-3 w-3 text-orange-400" /> : <CloudOff className="h-3 w-3 text-zinc-400" />}
      {record.proxied ? 'Proxied' : 'DNS-only'}
    </button>
  )
}
