import { useState } from 'react'
import {
  Sheet,
  SheetHeader,
  SheetTitle,
  SheetDescription,
  SheetBody,
  SheetFooter,
} from '../../components/ui/sheet'
import { Badge } from '../../components/ui/badge'
import { Button } from '../../components/ui/button'
import { Input } from '../../components/ui/input'
import { Select } from '../../components/ui/select'
import { RoleGate } from '../auth/RoleGate'
import { useIsMobile } from '../../hooks/useMediaQuery'
import { useDebouncedValue } from '../../hooks/useDebouncedValue'
import { useCollectHostOsInventory, useHostOsInventory } from './useSecurityAudit'
import { formatDateTime, formatRelativeTime } from './sbomFormat'
import type { HostSbomStatusDto } from '../../api/security'
import {
  ChevronLeft,
  ChevronRight,
  Database,
  PackageCheck,
  RefreshCw,
  TriangleAlert,
  X,
} from 'lucide-react'

export interface HostOsInventoryDrawerProps {
  host: HostSbomStatusDto
  onClose: () => void
}

const PAGE_SIZE = 50

/**
 * Right-hand inspector drawer for one host's Tier 1 OS package inventory
 * (GET /api/v1/security/inventory/{hostId}). Shows the inventory summary
 * (last upload, sources, staleness, warnings), a debounced package search, a
 * source filter, and a paginated package table (>=768px) / compact cards
 * (<768px). "Refresh Inventory" dispatches POST
 * /api/v1/security/inventory/{hostId}/collect (Operator).
 */
export function HostOsInventoryDrawer({ host, onClose }: HostOsInventoryDrawerProps) {
  const isMobile = useIsMobile()
  const [search, setSearch] = useState('')
  const [sourceFilter, setSourceFilter] = useState('')
  const [page, setPage] = useState(1)
  const [notice, setNotice] = useState<{ message: string; isError: boolean } | null>(null)
  const debouncedSearch = useDebouncedValue(search)

  // Reset to the first page whenever the search/source filters change.
  const filterKey = `${debouncedSearch}|${sourceFilter}`
  const [prevFilterKey, setPrevFilterKey] = useState(filterKey)
  if (prevFilterKey !== filterKey) {
    setPrevFilterKey(filterKey)
    if (page !== 1) setPage(1)
  }

  const inventoryQuery = useHostOsInventory(host.hostId, {
    includePackages: true,
    search: debouncedSearch || undefined,
    source: sourceFilter || undefined,
    page,
    pageSize: PAGE_SIZE,
  })
  const collectMutation = useCollectHostOsInventory()

  const data = inventoryQuery.data
  const items = data?.items ?? []
  const totalCount = data?.totalCount ?? 0
  const totalPages = Math.max(1, Math.ceil(totalCount / PAGE_SIZE))
  const sources = data?.sources ?? []

  const handleRefresh = () => {
    setNotice(null)
    collectMutation.mutate(host.hostId, {
      onSuccess: (result) => {
        setNotice({
          message: result.message || `OS inventory refresh dispatched to ${host.hostname}.`,
          isError: false,
        })
      },
      onError: (err) => {
        setNotice({
          message:
            err instanceof Error ? err.message : 'Failed to dispatch OS inventory refresh.',
          isError: true,
        })
      },
    })
  }

  return (
    <Sheet open onClose={onClose} width="sm:w-[640px] lg:w-[820px]">
      <SheetHeader onClose={onClose}>
        <div className="flex items-center gap-2 min-w-0">
          <Database className="h-4 w-4 text-sky-400 shrink-0" />
          <SheetTitle className="truncate">OS Inventory (Tier 1)</SheetTitle>
          {data?.isStale && (
            <Badge
              variant="warning"
              className="text-[10px] px-1.5 py-0 shrink-0"
              title="No inventory upload received recently — refresh the inventory."
              data-testid="inventory-stale-badge"
            >
              Stale
            </Badge>
          )}
        </div>
        <SheetDescription>
          {host.friendlyName || host.hostname} ·{' '}
          {data
            ? `${data.packageCount} packages · ${data.osDistro || 'unknown distro'} ${data.osVersion || ''}`.trim()
            : 'loading…'}
        </SheetDescription>
      </SheetHeader>

      <SheetBody className="space-y-4">
        {notice && (
          <div
            className={`p-3 rounded-xl text-xs flex items-start justify-between gap-2 ${
              notice.isError
                ? 'bg-rose-950/40 border border-rose-800/60 text-rose-300'
                : 'bg-sky-950/60 border border-sky-800/80 text-sky-200'
            }`}
            data-testid="inventory-notice"
          >
            <span>{notice.message}</span>
            <button
              type="button"
              onClick={() => setNotice(null)}
              className="shrink-0 p-1 rounded hover:bg-zinc-800/60 min-w-[32px] min-h-[32px] flex items-center justify-center"
              aria-label="Dismiss notice"
            >
              <X className="h-3.5 w-3.5" />
            </button>
          </div>
        )}

        {/* Inventory summary */}
        <div className="p-3.5 bg-zinc-950/60 border border-zinc-800 rounded-xl space-y-2.5">
          <div className="flex items-center gap-2 flex-wrap">
            <span className="text-xs text-zinc-400">
              Last inventory:{' '}
              <span className="text-zinc-200" data-testid="inventory-last-at">
                {data ? `${formatDateTime(data.lastInventoryAt)} (${formatRelativeTime(data.lastInventoryAt)})` : '—'}
              </span>
            </span>
            {sources.map((source) => (
              <Badge
                key={source}
                variant="default"
                className="text-[10px] px-1.5 py-0 font-mono"
                data-testid={`inventory-source-${source}`}
              >
                {source}
              </Badge>
            ))}
          </div>
          {(data?.warnings?.length ?? 0) > 0 && (
            <div
              className="space-y-1 p-2.5 rounded-lg bg-amber-950/20 border border-amber-900/40"
              data-testid="inventory-warnings"
            >
              {data!.warnings.map((warning, index) => (
                <p
                  key={`${host.hostId}-inventory-warning-${index}`}
                  className="text-[11px] text-amber-200/90 flex items-start gap-1.5"
                >
                  <TriangleAlert className="h-3 w-3 mt-0.5 shrink-0" />
                  <span className="break-words">{warning}</span>
                </p>
              ))}
            </div>
          )}
        </div>

        {/* Search + source filter toolbar */}
        <div className="flex flex-col sm:flex-row items-stretch sm:items-center gap-2">
          <div className="flex-1 min-w-0">
            <Input
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="Search packages by name..."
              className="bg-zinc-950/80 border-zinc-800 text-xs text-zinc-100 h-9"
              aria-label="Search installed packages"
              data-testid="inventory-search-input"
            />
          </div>
          <div className="sm:w-48">
            <Select
              value={sourceFilter}
              onChange={(e) => setSourceFilter(e.target.value)}
              className="bg-zinc-950/80 border-zinc-800 text-xs h-9"
              aria-label="Filter by inventory source"
              data-testid="inventory-source-filter"
            >
              <option value="">All Sources</option>
              {sources.map((source) => (
                <option key={source} value={source}>
                  {source}
                </option>
              ))}
            </Select>
          </div>
        </div>

        {inventoryQuery.isLoading ? (
          <div className="p-6 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-zinc-800 rounded-xl">
            Loading installed packages...
          </div>
        ) : inventoryQuery.isError ? (
          <div className="p-6 text-center text-xs text-rose-300 bg-rose-950/20 border border-rose-800/60 rounded-xl">
            Failed to load OS inventory:{' '}
            {inventoryQuery.error instanceof Error ? inventoryQuery.error.message : 'network error'}
          </div>
        ) : items.length === 0 ? (
          <div className="p-6 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-dashed border-zinc-800 rounded-xl">
            No installed packages recorded for this host yet — refresh the inventory to collect
            them.
          </div>
        ) : isMobile ? (
          /* Mobile compact cards (<768px) */
          <div className="space-y-2.5 md:hidden" data-testid="inventory-mobile-cards">
            {items.map((pkg) => (
              <div
                key={`${pkg.source}-${pkg.name}-${pkg.version ?? ''}`}
                className="p-3.5 rounded-xl border bg-zinc-900/60 border-zinc-800/80 space-y-1.5 shadow-xs"
                data-testid="inventory-package-card"
              >
                <div className="flex items-center justify-between gap-2">
                  <span className="text-xs font-semibold text-zinc-100 font-mono truncate">
                    {pkg.name}
                  </span>
                  <Badge variant="default" className="text-[10px] px-1.5 py-0 font-mono shrink-0">
                    {pkg.version || '?'}
                  </Badge>
                </div>
                <div className="grid grid-cols-2 gap-x-3 text-[11px] text-zinc-400">
                  <span className="truncate" title={pkg.publisher ?? undefined}>
                    publisher: {pkg.publisher || '—'}
                  </span>
                  <span>arch: {pkg.architecture || '—'}</span>
                  <span className="font-mono truncate" title={pkg.source}>
                    {pkg.source}
                  </span>
                  <span>installed: {formatRelativeTime(pkg.installDate)}</span>
                </div>
              </div>
            ))}
          </div>
        ) : (
          /* Desktop dense table (>=768px) */
          <div className="hidden md:block rounded-xl border border-zinc-800 bg-zinc-900/40 overflow-x-auto">
            <table className="w-full caption-bottom text-sm text-left border-collapse">
              <thead className="border-b border-zinc-800 bg-zinc-950/60 text-xs font-semibold text-zinc-400 uppercase tracking-wider">
                <tr>
                  <th className="px-3 py-2">Name</th>
                  <th className="px-3 py-2 w-32">Version</th>
                  <th className="px-3 py-2">Publisher</th>
                  <th className="px-3 py-2 w-24">Arch</th>
                  <th className="px-3 py-2 w-32">Source</th>
                  <th className="px-3 py-2 w-28">Installed</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-zinc-800/60 text-zinc-200">
                {items.map((pkg) => (
                  <tr key={`${pkg.source}-${pkg.name}-${pkg.version ?? ''}`} data-testid="inventory-package-row">
                    <td className="px-3 py-2 text-xs font-mono text-zinc-100 truncate max-w-[220px]" title={pkg.name}>
                      {pkg.name}
                    </td>
                    <td className="px-3 py-2 text-xs font-mono text-zinc-300">{pkg.version || '—'}</td>
                    <td className="px-3 py-2 text-xs text-zinc-400 truncate max-w-[180px]" title={pkg.publisher ?? undefined}>
                      {pkg.publisher || '—'}
                    </td>
                    <td className="px-3 py-2 text-xs text-zinc-400">{pkg.architecture || '—'}</td>
                    <td className="px-3 py-2 text-xs font-mono text-zinc-400">{pkg.source}</td>
                    <td className="px-3 py-2 text-xs text-zinc-400 whitespace-nowrap">
                      {formatRelativeTime(pkg.installDate)}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}

        {/* Pagination */}
        {totalCount > 0 && (
          <div className="flex items-center justify-between gap-3 text-xs text-zinc-400">
            <span>
              Showing{' '}
              <strong className="text-zinc-200 font-mono">
                {(page - 1) * PAGE_SIZE + 1}
              </strong>{' '}
              to{' '}
              <strong className="text-zinc-200 font-mono">
                {Math.min(page * PAGE_SIZE, totalCount)}
              </strong>{' '}
              of <strong className="text-zinc-200 font-mono">{totalCount}</strong> packages
            </span>
            <div className="flex items-center gap-1.5">
              <Button
                variant="outline"
                size="sm"
                className="h-8 min-h-[44px] md:min-h-0 px-2.5 text-xs"
                onClick={() => setPage((p) => Math.max(1, p - 1))}
                disabled={page <= 1}
                title="Previous page"
                data-testid="inventory-prev-page"
              >
                <ChevronLeft className="h-3.5 w-3.5" />
              </Button>
              <span className="px-2 font-mono text-zinc-300" data-testid="inventory-page-label">
                Page {page} of {totalPages}
              </span>
              <Button
                variant="outline"
                size="sm"
                className="h-8 min-h-[44px] md:min-h-0 px-2.5 text-xs"
                onClick={() => setPage((p) => Math.min(totalPages, p + 1))}
                disabled={page >= totalPages}
                title="Next page"
                data-testid="inventory-next-page"
              >
                <ChevronRight className="h-3.5 w-3.5" />
              </Button>
            </div>
          </div>
        )}
      </SheetBody>

      <SheetFooter>
        <RoleGate requiredRole="Operator" mode="hide">
          <Button
            variant="outline"
            size="sm"
            className="h-8 min-h-[44px] md:min-h-0 gap-1.5"
            disabled={collectMutation.isPending}
            onClick={handleRefresh}
            title={`Dispatch a Tier 1 OS inventory collection on ${host.hostname}`}
            data-testid="inventory-refresh"
          >
            {collectMutation.isPending ? (
              <RefreshCw className="h-3 w-3 animate-spin" />
            ) : (
              <PackageCheck className="h-3 w-3" />
            )}
            {collectMutation.isPending ? 'Refreshing…' : 'Refresh Inventory'}
          </Button>
        </RoleGate>
        <Button variant="ghost" size="sm" className="min-h-[44px] md:min-h-0" onClick={onClose}>
          Close
        </Button>
      </SheetFooter>
    </Sheet>
  )
}