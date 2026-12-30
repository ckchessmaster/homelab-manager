import { useMemo, useState } from 'react'
import {
  AppWindow,
  ExternalLink,
  FileKey,
  FingerprintPattern,
  KeyRound,
  Link2,
  Plus,
  Radar,
  RefreshCw,
  ServerCog,
  ShieldAlert,
  ShieldCheck,
  Siren,
  TriangleAlert,
  Users,
  X,
} from 'lucide-react'
import { MetricStrip } from '../../components/ui/metric-strip'
import {
  TableToolbar,
  TableToolbarSearch,
  TableToolbarGroup,
  TableToolbarActions,
} from '../../components/ui/table-toolbar'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../../components/ui/table'
import { Sheet, SheetBody, SheetFooter, SheetHeader, SheetTitle } from '../../components/ui/sheet'
import { Button } from '../../components/ui/button'
import { Badge } from '../../components/ui/badge'
import { RoleGate } from '../auth/RoleGate'
import { useIsMobile } from '../../hooks/useMediaQuery'
import {
  isSyncStarted,
  type AuthentikAppDto,
  type AuthentikCertSummary,
  type AuthentikProviderDto,
  type NetworkDriftFindingDto,
} from '../../api/authentik'
import {
  useAuthentikApps,
  useAuthentikConfig,
  useAuthentikDriftFindings,
  useAuthentikHealth,
  useAuthentikProviders,
  useSyncAuthentik,
} from './useAuthentik'
import { AuthentikDriftRulesPanel } from './AuthentikDriftRulesPanel'
import { AuthentikConnectionSettingsCard } from './AuthentikConnectionSettingsCard'
import { AuthentikRedirectUrisModal } from './AuthentikRedirectUrisModal'
import { AuthentikOidcAppWizard } from './AuthentikOidcAppWizard'

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

function formatRelativeTime(iso?: string | null): string {
  if (!iso) return 'Never'
  try {
    const diffMs = Date.now() - new Date(iso).getTime()
    const minutes = Math.round(diffMs / 60000)
    if (minutes < 1) return 'Just now'
    if (minutes < 60) return `${minutes}m ago`
    const hours = Math.round(minutes / 60)
    if (hours < 24) return `${hours}h ago`
    const days = Math.round(hours / 24)
    return `${days}d ago`
  } catch {
    return 'Unknown'
  }
}

function formatDateTime(iso?: string | null): string {
  if (!iso) return '—'
  try {
    return new Date(iso).toLocaleString()
  } catch {
    return iso
  }
}

function certSeverityBadge(severity: string) {
  switch (severity) {
    case 'critical':
      return <Badge variant="destructive" className="text-[9px] px-1.5 py-0 shrink-0">CRITICAL</Badge>
    case 'warning':
      return <Badge variant="warning" className="text-[9px] px-1.5 py-0 shrink-0">WARNING</Badge>
    case 'ok':
      return <Badge variant="success" className="text-[9px] px-1.5 py-0 shrink-0">OK</Badge>
    default:
      return <Badge variant="default" className="text-[9px] px-1.5 py-0 shrink-0">INFO</Badge>
  }
}

const FINDING_SEVERITY_VARIANT: Record<string, 'destructive' | 'warning' | 'info'> = {
  critical: 'destructive',
  warning: 'warning',
  info: 'info',
}

// ---------------------------------------------------------------------------
// Sub-sections
// ---------------------------------------------------------------------------

function CertificateList({ certificates }: { certificates: AuthentikCertSummary[] }) {
  if (certificates.length === 0) {
    return (
      <div className="p-4 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-dashed border-zinc-800 rounded-xl">
        No Authentik certificate keypairs discovered yet.
      </div>
    )
  }

  return (
    <div className="rounded-xl border border-zinc-800 bg-zinc-900/40 divide-y divide-zinc-800/60 overflow-hidden">
      {certificates.map((cert) => (
        <div
          key={cert.pk}
          className="flex items-center justify-between gap-3 px-4 py-2.5 text-xs"
          data-testid={`authentik-cert-${cert.pk}`}
        >
          <div className="flex items-center gap-2 min-w-0">
            <FileKey className="h-3.5 w-3.5 text-zinc-500 shrink-0" />
            <span className="text-zinc-200 truncate" title={cert.name}>
              {cert.name}
            </span>
          </div>
          <div className="flex items-center gap-2 shrink-0">
            {cert.daysRemaining !== null && (
              <span
                className={`font-mono ${
                  cert.severity === 'critical'
                    ? 'text-rose-400'
                    : cert.severity === 'warning'
                      ? 'text-amber-400'
                      : 'text-zinc-400'
                }`}
                title={`Expires ${formatDateTime(cert.certExpiry)}`}
              >
                {cert.daysRemaining}d
              </span>
            )}
            {certSeverityBadge(cert.severity)}
          </div>
        </div>
      ))}
    </div>
  )
}

function OutpostList({ outposts }: { outposts: { pk: string; name: string; type: string | null; status: string }[] }) {
  if (outposts.length === 0) {
    return (
      <div className="p-4 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-dashed border-zinc-800 rounded-xl">
        No outpost instances reported.
      </div>
    )
  }

  return (
    <div className="rounded-xl border border-zinc-800 bg-zinc-900/40 divide-y divide-zinc-800/60 overflow-hidden">
      {outposts.map((outpost) => (
        <div key={outpost.pk} className="flex items-center justify-between gap-3 px-4 py-2.5 text-xs">
          <div className="flex items-center gap-2 min-w-0">
            <ServerCog className="h-3.5 w-3.5 text-zinc-500 shrink-0" />
            <span className="text-zinc-200 truncate" title={outpost.name}>
              {outpost.name}
            </span>
            {outpost.type && (
              <span className="text-[10px] text-zinc-500 font-mono shrink-0">{outpost.type}</span>
            )}
          </div>
          <Badge
            variant={outpost.status === 'healthy' ? 'success' : 'destructive'}
            className="text-[9px] px-1.5 py-0 shrink-0"
          >
            {outpost.status}
          </Badge>
        </div>
      ))}
    </div>
  )
}

function DriftFindingsList({ findings }: { findings: NetworkDriftFindingDto[] }) {
  if (findings.length === 0) {
    return (
      <div
        className="p-6 text-center border border-zinc-800 rounded-xl bg-zinc-900/30"
        data-testid="authentik-drift-empty"
      >
        <ShieldCheck className="h-8 w-8 mx-auto text-emerald-500/70 mb-2" />
        <p className="text-sm text-zinc-300">No Authentik drift findings</p>
        <p className="text-xs text-zinc-500 mt-1">
          The synced snapshot matches the expected policy. Findings appear when redirect URIs,
          provider bindings, or exposure drift from allowlisted rules.
        </p>
      </div>
    )
  }

  return (
    <div
      className="rounded-xl border border-zinc-800 bg-zinc-900/40 divide-y divide-zinc-800/60 overflow-hidden"
      data-testid="authentik-drift-findings-list"
    >
      {findings.map((finding) => (
        <div key={finding.id} className="px-4 py-3 text-xs space-y-1.5">
          <div className="flex items-center gap-2 flex-wrap">
            <Badge
              variant={FINDING_SEVERITY_VARIANT[finding.severity] ?? 'default'}
              className="text-[9px] px-1.5 py-0 uppercase"
            >
              {finding.severity}
            </Badge>
            <span className="text-zinc-200 font-medium">{finding.category}</span>
            {finding.appSlug && (
              <span className="font-mono text-[10px] text-sky-300 bg-sky-950/40 border border-sky-800/50 rounded px-1.5 py-0.5">
                {finding.appSlug}
              </span>
            )}
            {finding.providerPk && (
              <span className="font-mono text-[10px] text-zinc-400">
                provider {finding.providerPk}
              </span>
            )}
            <span className="ml-auto text-[10px] text-zinc-500 shrink-0">
              seen {formatRelativeTime(finding.lastSeenAt)}
            </span>
          </div>
          {finding.currentTarget && (
            <div className="font-mono text-[11px] text-zinc-300 break-all">
              target: {finding.currentTarget}
            </div>
          )}
          <p className="text-zinc-400">{finding.evidence}</p>
          <p className="text-emerald-300/90 flex items-start gap-1.5">
            <ShieldCheck className="h-3.5 w-3.5 shrink-0 mt-0.5" />
            {finding.recommendation}
          </p>
        </div>
      ))}
    </div>
  )
}

function AppInspectorSheet({
  app,
  onClose,
}: {
  app: AuthentikAppDto | null
  onClose: () => void
}) {
  return (
    <Sheet open={Boolean(app)} onClose={onClose}>
      {app && (
        <>
          <SheetHeader onClose={onClose}>
            <div className="flex items-center gap-2 min-w-0">
              <AppWindow className="h-4 w-4 text-sky-400 shrink-0" />
              <SheetTitle className="truncate">{app.name}</SheetTitle>
              {app.isProtected && (
                <Badge variant="destructive" className="text-[9px] px-1.5 py-0 shrink-0">
                  PROTECTED
                </Badge>
              )}
            </div>
          </SheetHeader>
          <SheetBody className="space-y-4 text-xs">
            <div className="grid grid-cols-1 gap-2">
              <div className="flex items-center gap-2 p-2.5 rounded-lg bg-zinc-950/60 border border-zinc-800">
                <span className="text-[10px] uppercase tracking-wider text-zinc-500 w-20 shrink-0">
                  Slug
                </span>
                <code className="font-mono text-zinc-200 break-all">{app.appSlug}</code>
              </div>
              {app.launchUrl && (
                <div className="flex items-center gap-2 p-2.5 rounded-lg bg-zinc-950/60 border border-zinc-800">
                  <span className="text-[10px] uppercase tracking-wider text-zinc-500 w-20 shrink-0">
                    Launch
                  </span>
                  <a
                    href={app.launchUrl}
                    target="_blank"
                    rel="noreferrer"
                    className="flex-1 min-w-0 font-mono text-sky-300 hover:text-sky-200 break-all inline-flex items-center gap-1"
                  >
                    {app.launchUrl}
                    <ExternalLink className="h-3 w-3 shrink-0" />
                  </a>
                </div>
              )}
              {app.description && (
                <div className="p-2.5 rounded-lg bg-zinc-950/60 border border-zinc-800 text-zinc-300">
                  {app.description}
                </div>
              )}
            </div>

            <div className="space-y-1.5">
              <h4 className="text-[10px] uppercase tracking-wider text-zinc-500 flex items-center gap-1.5">
                <KeyRound className="h-3 w-3" />
                Provider
              </h4>
              <div className="grid grid-cols-2 gap-2">
                <div className="p-2.5 rounded-lg bg-zinc-950/60 border border-zinc-800">
                  <div className="text-[10px] text-zinc-500">PK</div>
                  <div className="font-mono text-zinc-200">{app.providerPk ?? '—'}</div>
                </div>
                <div className="p-2.5 rounded-lg bg-zinc-950/60 border border-zinc-800">
                  <div className="text-[10px] text-zinc-500">Type</div>
                  <div className="text-zinc-200">{app.providerType ?? '—'}</div>
                </div>
                {app.clientId && (
                  <div className="p-2.5 rounded-lg bg-zinc-950/60 border border-zinc-800 col-span-2">
                    <div className="text-[10px] text-zinc-500">
                      Client ID {app.clientType && `(${app.clientType})`}
                    </div>
                    <div className="font-mono text-zinc-200 break-all">{app.clientId}</div>
                  </div>
                )}
                {app.signingKeyName && (
                  <div className="p-2.5 rounded-lg bg-zinc-950/60 border border-zinc-800 col-span-2">
                    <div className="text-[10px] text-zinc-500">Signing key</div>
                    <div className="text-zinc-200">{app.signingKeyName}</div>
                  </div>
                )}
              </div>
            </div>

            <div className="space-y-1.5">
              <h4 className="text-[10px] uppercase tracking-wider text-zinc-500 flex items-center gap-1.5">
                <Link2 className="h-3 w-3" />
                Redirect URIs ({app.redirectUris.length})
              </h4>
              {app.redirectUris.length === 0 ? (
                <p className="text-zinc-500">None configured.</p>
              ) : (
                <div className="space-y-1">
                  {app.redirectUris.map((uri) => (
                    <div
                      key={uri.url}
                      className="font-mono text-[11px] text-zinc-300 bg-zinc-950/60 border border-zinc-800 rounded px-2.5 py-1.5 break-all"
                    >
                      {uri.url}
                      <span className="text-zinc-600 ml-2">{uri.matching_mode}</span>
                    </div>
                  ))}
                </div>
              )}
            </div>

            {app.scopeNames.length > 0 && (
              <div className="space-y-1.5">
                <h4 className="text-[10px] uppercase tracking-wider text-zinc-500">Scopes</h4>
                <div className="flex flex-wrap gap-1.5">
                  {app.scopeNames.map((scope) => (
                    <Badge key={scope} variant="outline" className="text-[10px] px-1.5 py-0 font-mono">
                      {scope}
                    </Badge>
                  ))}
                </div>
              </div>
            )}

            <div className="space-y-1.5">
              <h4 className="text-[10px] uppercase tracking-wider text-zinc-500 flex items-center gap-1.5">
                <Users className="h-3 w-3" />
                Bound Groups ({app.boundGroups.length})
              </h4>
              {app.boundGroups.length === 0 ? (
                <p className="text-zinc-500">No policy bindings — accessible to all authenticated users.</p>
              ) : (
                <div className="flex flex-wrap gap-1.5">
                  {app.boundGroups.map((group) => (
                    <Badge key={group} variant="info" className="text-[10px] px-1.5 py-0">
                      {group}
                    </Badge>
                  ))}
                </div>
              )}
            </div>

            <p className="text-[10px] text-zinc-600">
              Synced {formatDateTime(app.syncedAt)}
            </p>
          </SheetBody>
          <SheetFooter>
            <Button variant="outline" size="sm" onClick={onClose} className="min-h-[44px] sm:min-h-0">
              Close
            </Button>
          </SheetFooter>
        </>
      )}
    </Sheet>
  )
}

// ---------------------------------------------------------------------------
// Main panel
// ---------------------------------------------------------------------------

export function AuthentikIdentityPanel() {
  const healthQuery = useAuthentikHealth()
  const appsQuery = useAuthentikApps()
  const providersQuery = useAuthentikProviders()
  const findingsQuery = useAuthentikDriftFindings()
  const configQuery = useAuthentikConfig()
  const syncMutation = useSyncAuthentik()

  const [appSearch, setAppSearch] = useState('')
  const [inspectedApp, setInspectedApp] = useState<AuthentikAppDto | null>(null)
  const [redirectProvider, setRedirectProvider] = useState<AuthentikProviderDto | null>(null)
  const [wizardOpen, setWizardOpen] = useState(false)
  const [syncNotice, setSyncNotice] = useState<string | null>(null)
  const [saveNotice, setSaveNotice] = useState<string | null>(null)
  const isMobile = useIsMobile()

  const health = healthQuery.data
  const configured = health?.configured ?? false
  const allowWildcards = configQuery.data?.allowWildcardRedirectUris ?? false

  const providers = providersQuery.data ?? []
  const findings = findingsQuery.data ?? []

  const filteredApps = useMemo(() => {
    const q = appSearch.trim().toLowerCase()
    const list = appsQuery.data ?? []
    if (!q) return list
    return list.filter(
      (a) =>
        a.name.toLowerCase().includes(q) ||
        a.appSlug.toLowerCase().includes(q) ||
        (a.launchUrl ?? '').toLowerCase().includes(q) ||
        (a.clientId ?? '').toLowerCase().includes(q)
    )
  }, [appsQuery.data, appSearch])

  const handleSyncNow = () => {
    setSyncNotice(null)
    syncMutation.mutate(undefined, {
      onSuccess: (result) => {
        if (isSyncStarted(result)) {
          setSyncNotice(
            `Sync workflow started (${result.workflowId}). The snapshot appears when the workflow completes.`
          )
        } else if (result.status === 'ok') {
          setSyncNotice(
            `Sync complete — ${result.appCount} app(s), ${result.providerCount} provider(s) captured.`
          )
        } else {
          setSyncNotice(
            `Sync finished with errors: ${result.errorMessage ?? 'unknown error'}`
          )
        }
        setTimeout(() => setSyncNotice(null), 10000)
      },
      onError: (err) => {
        setSyncNotice(err instanceof Error ? err.message : 'Failed to start Authentik sync.')
        setTimeout(() => setSyncNotice(null), 10000)
      },
    })
  }

  const refreshAll = () => {
    void healthQuery.refetch()
    void appsQuery.refetch()
    void providersQuery.refetch()
    void findingsQuery.refetch()
  }

  const events = health?.events
  const failedLogins = events?.failedLogins24h ?? 0
  const spikeDetected = events?.spikeDetected ?? false

  return (
    <div className="space-y-4" data-testid="authentik-identity-panel">
      {/* ------------------------------------------------ health header */}
      <div className="flex flex-col md:flex-row md:items-center justify-between gap-2">
        <div className="flex items-center gap-2">
          <FingerprintPattern className="h-4 w-4 text-sky-400" />
          <h3 className="text-xs font-semibold uppercase tracking-wider text-zinc-400">
            Authentik Identity
          </h3>
          {configured ? (
            <Badge variant="success" dot className="text-[9px] px-1.5 py-0">
              Connected
            </Badge>
          ) : (
            <Badge variant="default" className="text-[9px] px-1.5 py-0">
              Not configured
            </Badge>
          )}
        </div>

        <div className="flex items-center gap-2">
          <Button
            variant="outline"
            size="sm"
            onClick={refreshAll}
            disabled={healthQuery.isFetching || appsQuery.isFetching}
            title="Refresh Authentik data"
            className="h-8 min-w-[32px]"
          >
            <RefreshCw
              className={`h-3.5 w-3.5 ${
                healthQuery.isFetching || appsQuery.isFetching ? 'animate-spin' : ''
              }`}
            />
          </Button>
          {/* POST /sync is Operator-only server-side. */}
          <RoleGate requiredRole="Operator" mode="disable">
            <Button
              variant="primary"
              size="sm"
              onClick={handleSyncNow}
              disabled={!configured || syncMutation.isPending}
              title={configured ? 'Capture a fresh Authentik snapshot now' : 'Configure Authentik first'}
              className="gap-1.5 min-h-[44px] sm:min-h-0"
              data-testid="authentik-sync-now"
            >
              {syncMutation.isPending ? (
                <RefreshCw className="h-3.5 w-3.5 animate-spin" />
              ) : (
                <RefreshCw className="h-3.5 w-3.5" />
              )}
              <span>{syncMutation.isPending ? 'Syncing...' : 'Sync Now'}</span>
            </Button>
          </RoleGate>
        </div>
      </div>

      {!configured && (
        <div
          className="p-3 bg-amber-950/40 border border-amber-800/60 rounded-xl text-xs text-amber-200 flex items-start gap-2"
          data-testid="authentik-not-configured-banner"
        >
          <TriangleAlert className="h-4 w-4 shrink-0 mt-0.5 text-amber-400" />
          <span>
            Authentik is not configured yet. Add the base URL and a read-only API token in{' '}
            <strong>Connection Settings</strong> below to start syncing applications, providers,
            and drift findings.
          </span>
        </div>
      )}

      {syncNotice && (
        <div
          className="p-3 bg-sky-950/60 border border-sky-800/80 rounded-xl text-xs text-sky-200 flex items-center justify-between gap-2"
          data-testid="authentik-sync-notice"
          role="status"
        >
          <span>{syncNotice}</span>
          <button
            type="button"
            onClick={() => setSyncNotice(null)}
            className="text-sky-400 hover:text-sky-200 p-1 rounded min-w-[32px] min-h-[32px] flex items-center justify-center cursor-pointer"
            aria-label="Dismiss notice"
          >
            <X className="h-3.5 w-3.5" />
          </button>
        </div>
      )}

      {saveNotice && (
        <div
          className="p-3 bg-emerald-950/40 border border-emerald-800/60 rounded-xl text-xs text-emerald-200 flex items-center justify-between gap-2"
          data-testid="authentik-save-notice"
          role="status"
        >
          <span>{saveNotice}</span>
          <button
            type="button"
            onClick={() => setSaveNotice(null)}
            className="text-emerald-400 hover:text-emerald-200 p-1 rounded min-w-[32px] min-h-[32px] flex items-center justify-center cursor-pointer"
            aria-label="Dismiss notice"
          >
            <X className="h-3.5 w-3.5" />
          </button>
        </div>
      )}

      {/* Metric strip */}
      <MetricStrip
        items={[
          {
            id: 'apps',
            label: 'Apps',
            value: health?.appCount ?? 0,
            icon: AppWindow,
            iconColor: 'text-sky-400',
            subtext: 'Applications synced from Authentik',
          },
          {
            id: 'providers',
            label: 'Providers',
            value: health?.providerCount ?? 0,
            icon: KeyRound,
            iconColor: 'text-purple-400',
            subtext: 'OAuth2 / proxy providers',
          },
          {
            id: 'drift',
            label: 'Drift Findings',
            value: health?.driftCount ?? 0,
            icon: Radar,
            iconColor: (health?.driftCount ?? 0) > 0 ? 'text-rose-400' : 'text-zinc-500',
            badge: (health?.driftCount ?? 0) > 0 ? 'Review' : undefined,
            badgeVariant: 'destructive',
            badgeDot: (health?.driftCount ?? 0) > 0,
            subtext: 'Open drift findings from the last sync',
          },
          {
            id: 'failed-logins',
            label: 'Failed Logins 24h',
            value: failedLogins,
            icon: Siren,
            iconColor: spikeDetected ? 'text-rose-400' : 'text-zinc-400',
            badge: spikeDetected ? 'Spike' : undefined,
            badgeVariant: 'destructive',
            badgeDot: spikeDetected,
            subtext: events
              ? `Threshold ${events.threshold} · window since ${formatDateTime(events.windowStart)}`
              : 'No event metrics yet',
          },
          {
            id: 'last-sync',
            label: 'Last Sync',
            value: formatRelativeTime(health?.lastSyncAt),
            icon: RefreshCw,
            iconColor: health?.lastSyncStatus === 'error' ? 'text-rose-400' : 'text-emerald-400',
            badge: health?.lastSyncAt
              ? health.lastSyncStatus === 'error'
                ? 'Failed'
                : 'OK'
              : 'Never',
            badgeVariant: health?.lastSyncAt
              ? health.lastSyncStatus === 'error'
                ? 'destructive'
                : 'success'
              : 'default',
            subtext: health?.lastError ?? 'Most recent snapshot capture',
          },
        ]}
      />

      {health?.lastError && (
        <div
          className="p-3 bg-rose-950/30 border border-rose-800/60 rounded-xl text-xs text-rose-300 flex items-start gap-2"
          data-testid="authentik-last-error"
          role="alert"
        >
          <ShieldAlert className="h-4 w-4 shrink-0 mt-0.5" />
          <span>Last sync error: {health.lastError}</span>
        </div>
      )}

      {/* Certificates + outposts */}
      <div className="grid grid-cols-1 lg:grid-cols-2 gap-4">
        <div className="space-y-2">
          <h4 className="text-[11px] font-semibold uppercase tracking-wider text-zinc-500 flex items-center gap-1.5">
            <FileKey className="h-3.5 w-3.5" />
            Certificate Expiry
          </h4>
          {healthQuery.isLoading ? (
            <div className="p-4 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-zinc-800 rounded-xl">
              Loading certificates...
            </div>
          ) : (
            <CertificateList certificates={health?.certificates ?? []} />
          )}
        </div>
        <div className="space-y-2">
          <h4 className="text-[11px] font-semibold uppercase tracking-wider text-zinc-500 flex items-center gap-1.5">
            <ServerCog className="h-3.5 w-3.5" />
            Outposts
          </h4>
          {healthQuery.isLoading ? (
            <div className="p-4 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-zinc-800 rounded-xl">
              Loading outposts...
            </div>
          ) : (
            <OutpostList outposts={health?.outposts ?? []} />
          )}
        </div>
      </div>

      {/* ------------------------------------------------ applications */}
      <div className="space-y-2.5">
        <TableToolbar>
          <TableToolbarGroup className="flex-1">
            <TableToolbarSearch
              placeholder="Search apps by name, slug, URL, client id..."
              value={appSearch}
              onChange={setAppSearch}
            />
          </TableToolbarGroup>
          <TableToolbarActions>
            {/* POST /oidc-apps (and its preview) is Operator-only server-side. */}
            <RoleGate requiredRole="Operator" mode="disable">
              <Button
                variant="primary"
                size="sm"
                onClick={() => setWizardOpen(true)}
                disabled={!configured}
                title={configured ? 'Provision a new OIDC application' : 'Configure Authentik first'}
                className="gap-1.5 min-h-[44px] sm:min-h-0"
                data-testid="authentik-new-oidc-app"
              >
                <Plus className="h-4 w-4" />
                New OIDC App
              </Button>
            </RoleGate>
          </TableToolbarActions>
        </TableToolbar>

        {appsQuery.isLoading ? (
          <div className="p-8 text-center border border-zinc-800 rounded-xl bg-zinc-900/30">
            <RefreshCw className="h-6 w-6 animate-spin mx-auto text-sky-400 mb-2" />
            <p className="text-sm text-zinc-400">Loading Authentik applications...</p>
          </div>
        ) : appsQuery.isError ? (
          <div className="p-6 text-center text-xs text-rose-300 bg-rose-950/20 border border-rose-800/60 rounded-xl">
            Failed to load applications:{' '}
            {appsQuery.error instanceof Error ? appsQuery.error.message : 'network error'}
          </div>
        ) : filteredApps.length === 0 ? (
          <div className="p-8 text-center border border-zinc-800 rounded-xl bg-zinc-900/30">
            <AppWindow className="h-8 w-8 mx-auto text-zinc-600 mb-2" />
            <p className="text-sm text-zinc-300">
              {appSearch ? 'No applications match your search.' : 'No applications synced yet.'}
            </p>
            {!appSearch && configured && (
              <p className="text-xs text-zinc-500 mt-1">
                Run <strong>Sync Now</strong> to capture the current Authentik inventory.
              </p>
            )}
          </div>
        ) : isMobile ? (
          <div className="space-y-2.5 md:hidden" data-testid="authentik-app-cards">
            {filteredApps.map((app) => (
              <button
                key={app.appPk}
                type="button"
                onClick={() => setInspectedApp(app)}
                className="w-full text-left p-3.5 rounded-xl border bg-zinc-900/60 border-zinc-800/80 hover:border-zinc-700/80 active:bg-zinc-800/60 transition-all cursor-pointer space-y-2 shadow-xs min-h-[44px]"
                data-testid={`authentik-app-card-${app.appSlug}`}
              >
                <div className="flex items-center justify-between gap-2">
                  <div className="flex items-center gap-2 min-w-0">
                    <AppWindow className="h-3.5 w-3.5 text-sky-400 shrink-0" />
                    <span className="text-xs font-semibold text-zinc-100 truncate">{app.name}</span>
                  </div>
                  {app.isProtected && (
                    <Badge variant="destructive" className="text-[9px] px-1.5 py-0 shrink-0">
                      PROTECTED
                    </Badge>
                  )}
                </div>
                <div className="flex items-center gap-2 text-[10px] text-zinc-500 flex-wrap">
                  <span className="font-mono">{app.appSlug}</span>
                  {app.providerType && (
                    <span className="text-purple-400">{app.providerType}</span>
                  )}
                  {app.clientType && <span>{app.clientType}</span>}
                </div>
                {app.clientId && (
                  <div className="font-mono text-[10px] text-zinc-400 truncate">{app.clientId}</div>
                )}
                <div className="flex items-center justify-between text-[10px] text-zinc-500">
                  <span className="inline-flex items-center gap-1">
                    <Users className="h-3 w-3" />
                    {app.boundGroups.length} group(s)
                  </span>
                  <span>{formatRelativeTime(app.syncedAt)}</span>
                </div>
              </button>
            ))}
          </div>
        ) : (
          <div className="hidden md:block">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Application</TableHead>
                  <TableHead className="w-40">Provider</TableHead>
                  <TableHead className="w-48">Client</TableHead>
                  <TableHead className="w-28">Groups</TableHead>
                  <TableHead className="w-24">URIs</TableHead>
                  <TableHead className="w-28">Synced</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {filteredApps.map((app) => (
                  <TableRow
                    key={app.appPk}
                    className="cursor-pointer"
                    onClick={() => setInspectedApp(app)}
                    data-testid={`authentik-app-row-${app.appSlug}`}
                  >
                    <TableCell>
                      <div className="flex items-center gap-2 min-w-0">
                        <AppWindow className="h-3.5 w-3.5 text-sky-400 shrink-0" />
                        <div className="min-w-0">
                          <div className="text-xs text-zinc-100 truncate max-w-[240px]" title={app.name}>
                            {app.name}
                          </div>
                          <div className="font-mono text-[10px] text-zinc-500 truncate max-w-[240px]">
                            {app.appSlug}
                          </div>
                        </div>
                        {app.isProtected && (
                          <Badge variant="destructive" className="text-[9px] px-1.5 py-0 shrink-0">
                            PROTECTED
                          </Badge>
                        )}
                      </div>
                    </TableCell>
                    <TableCell className="text-xs text-zinc-300">
                      {app.providerType ?? '—'}
                      {app.providerPk && (
                        <span className="block font-mono text-[10px] text-zinc-500">
                          pk {app.providerPk}
                        </span>
                      )}
                    </TableCell>
                    <TableCell>
                      {app.clientId ? (
                        <div className="min-w-0">
                          <div className="font-mono text-[10px] text-zinc-300 truncate max-w-[180px]" title={app.clientId}>
                            {app.clientId}
                          </div>
                          {app.clientType && (
                            <div className="text-[10px] text-zinc-500">{app.clientType}</div>
                          )}
                        </div>
                      ) : (
                        <span className="text-xs text-zinc-600">—</span>
                      )}
                    </TableCell>
                    <TableCell className="text-xs text-zinc-300">
                      {app.boundGroups.length > 0 ? (
                        <span className="inline-flex items-center gap-1">
                          <Users className="h-3 w-3 text-zinc-500" />
                          {app.boundGroups.length}
                        </span>
                      ) : (
                        <span className="text-zinc-600">—</span>
                      )}
                    </TableCell>
                    <TableCell className="text-xs text-zinc-300 font-mono">
                      {app.redirectUris.length}
                    </TableCell>
                    <TableCell className="text-xs text-zinc-400 whitespace-nowrap">
                      {formatRelativeTime(app.syncedAt)}
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </div>
        )}
      </div>

      {/* ------------------------------------------------ providers */}
      <div className="space-y-2.5">
        <h4 className="text-[11px] font-semibold uppercase tracking-wider text-zinc-500 flex items-center gap-1.5">
          <Link2 className="h-3.5 w-3.5" />
          Providers ({providers.length})
        </h4>

        {providersQuery.isLoading ? (
          <div className="p-4 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-zinc-800 rounded-xl">
            Loading providers...
          </div>
        ) : providersQuery.isError ? (
          <div className="p-4 text-center text-xs text-rose-300 bg-rose-950/20 border border-rose-800/60 rounded-xl">
            Failed to load providers:{' '}
            {providersQuery.error instanceof Error ? providersQuery.error.message : 'network error'}
          </div>
        ) : providers.length === 0 ? (
          <div className="p-4 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-dashed border-zinc-800 rounded-xl">
            No OAuth2 / proxy providers captured yet.
          </div>
        ) : isMobile ? (
          <div className="space-y-2.5 md:hidden" data-testid="authentik-provider-cards">
            {providers.map((provider) => (
              <div
                key={provider.providerPk}
                className="p-3.5 rounded-xl border bg-zinc-900/60 border-zinc-800/80 space-y-2 shadow-xs"
                data-testid={`authentik-provider-card-${provider.providerPk}`}
              >
                <div className="flex items-center justify-between gap-2">
                  <span className="text-xs font-semibold text-zinc-100 truncate">
                    {provider.appName || provider.appSlug || `Provider ${provider.providerPk}`}
                  </span>
                  {provider.isProtected && (
                    <Badge variant="destructive" className="text-[9px] px-1.5 py-0 shrink-0">
                      PROTECTED
                    </Badge>
                  )}
                </div>
                <div className="flex items-center gap-2 text-[10px] text-zinc-500 flex-wrap">
                  <span className="font-mono">pk {provider.providerPk}</span>
                  {provider.providerType && <span className="text-purple-400">{provider.providerType}</span>}
                  {provider.clientType && <span>{provider.clientType}</span>}
                </div>
                {provider.clientId && (
                  <div className="font-mono text-[10px] text-zinc-400 truncate">{provider.clientId}</div>
                )}
                <div className="text-[10px] text-zinc-500">
                  {provider.redirectUris.length} redirect URI(s)
                  {provider.signingKeyName && ` · key: ${provider.signingKeyName}`}
                </div>
                {/* Redirect-URI editing only applies to OAuth2/OIDC providers (the backend
                    patches /api/v3/providers/oauth2/{pk}/), and is Operator-only server-side. */}
                {provider.providerType === 'oauth2' && (
                  <RoleGate requiredRole="Operator" mode="hide">
                    <Button
                      variant="outline"
                      size="sm"
                      className="min-h-[44px] w-full gap-1.5"
                      onClick={() => setRedirectProvider(provider)}
                      data-testid={`authentik-edit-redirect-uris-${provider.providerPk}`}
                    >
                      <Link2 className="h-3 w-3" />
                      Edit Redirect URIs
                    </Button>
                  </RoleGate>
                )}
              </div>
            ))}
          </div>
        ) : (
          <div className="hidden md:block rounded-xl border border-zinc-800 bg-zinc-900/40 overflow-x-auto">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Provider</TableHead>
                  <TableHead className="w-32">Type</TableHead>
                  <TableHead className="w-48">Client ID</TableHead>
                  <TableHead className="w-16">URIs</TableHead>
                  <TableHead className="w-36">Signing Key</TableHead>
                  <TableHead className="w-40 text-right">Actions</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {providers.map((provider) => (
                  <TableRow key={provider.providerPk} data-testid={`authentik-provider-row-${provider.providerPk}`}>
                    <TableCell>
                      <div className="min-w-0">
                        <div className="text-xs text-zinc-100 truncate max-w-[200px]" title={provider.appName ?? undefined}>
                          {provider.appName || provider.appSlug || '—'}
                        </div>
                        <div className="font-mono text-[10px] text-zinc-500">pk {provider.providerPk}</div>
                      </div>
                    </TableCell>
                    <TableCell className="text-xs text-purple-300">{provider.providerType ?? '—'}</TableCell>
                    <TableCell>
                      {provider.clientId ? (
                        <div className="min-w-0">
                          <div className="font-mono text-[10px] text-zinc-300 truncate max-w-[180px]" title={provider.clientId}>
                            {provider.clientId}
                          </div>
                          {provider.clientType && (
                            <div className="text-[10px] text-zinc-500">{provider.clientType}</div>
                          )}
                        </div>
                      ) : (
                        <span className="text-xs text-zinc-600">—</span>
                      )}
                    </TableCell>
                    <TableCell className="text-xs text-zinc-300 font-mono">
                      {provider.redirectUris.length}
                    </TableCell>
                    <TableCell className="text-xs text-zinc-400 truncate max-w-[140px]" title={provider.signingKeyName ?? undefined}>
                      {provider.signingKeyName ?? '—'}
                    </TableCell>
                    <TableCell className="text-right">
                      <div className="flex items-center justify-end gap-1.5">
                        {provider.isProtected && (
                          <Badge variant="destructive" className="text-[9px] px-1.5 py-0">
                            PROTECTED
                          </Badge>
                        )}
                        {/* Redirect-URI editing only applies to OAuth2/OIDC providers (the backend
                            patches /api/v3/providers/oauth2/{pk}/), and is Operator-only server-side. */}
                        {provider.providerType === 'oauth2' && (
                          <RoleGate requiredRole="Operator" mode="hide">
                            <Button
                              variant="ghost"
                              size="sm"
                              className="h-8 gap-1.5"
                              onClick={() => setRedirectProvider(provider)}
                              title="Edit redirect URIs"
                              data-testid={`authentik-edit-redirect-uris-${provider.providerPk}`}
                            >
                              <Link2 className="h-3.5 w-3.5" />
                              Edit URIs
                            </Button>
                          </RoleGate>
                        )}
                      </div>
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </div>
        )}
      </div>

      {/* ------------------------------------------------ drift findings */}
      <div className="space-y-2.5">
        <h4 className="text-[11px] font-semibold uppercase tracking-wider text-zinc-500 flex items-center gap-1.5">
          <Radar className="h-3.5 w-3.5" />
          Drift Findings ({findings.length})
        </h4>
        {findingsQuery.isLoading ? (
          <div className="p-4 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-zinc-800 rounded-xl">
            Loading drift findings...
          </div>
        ) : findingsQuery.isError ? (
          <div className="p-4 text-center text-xs text-rose-300 bg-rose-950/20 border border-rose-800/60 rounded-xl">
            Failed to load drift findings:{' '}
            {findingsQuery.error instanceof Error ? findingsQuery.error.message : 'network error'}
          </div>
        ) : (
          <DriftFindingsList findings={findings} />
        )}
      </div>

      {/* ------------------------------------------------ drift rules */}
      <AuthentikDriftRulesPanel />

      {/* ------------------------------------------------ connection settings */}
      <AuthentikConnectionSettingsCard />

      {/* ------------------------------------------------ modals & sheets */}
      <AppInspectorSheet app={inspectedApp} onClose={() => setInspectedApp(null)} />

      <AuthentikRedirectUrisModal
        provider={redirectProvider}
        open={Boolean(redirectProvider)}
        onClose={() => setRedirectProvider(null)}
        allowWildcardRedirectUris={allowWildcards}
        onSaved={(message) => setSaveNotice(message)}
      />

      <AuthentikOidcAppWizard open={wizardOpen} onClose={() => setWizardOpen(false)} />
    </div>
  )
}

