import { useEffect, useMemo, useState } from 'react'
import {
  AlertTriangle,
  CheckCircle2,
  KeyRound,
  PlugZap,
  Settings2,
  Trash2,
  TriangleAlert,
  X,
} from 'lucide-react'
import { Badge } from '../../components/ui/badge'
import { Button } from '../../components/ui/button'
import { Input } from '../../components/ui/input'
import {
  AUTHENTIK_MASKED_PLACEHOLDER,
  type AuthentikConfigDto,
  type AuthentikTestConnectionResult,
} from '../../api/authentik'
import {
  useAuthentikConfig,
  useAuthentikDefaultsOptions,
  useDeleteAuthentikConfig,
  usePatchAuthentikDefaults,
  useSaveAuthentikConfig,
  useTestAuthentikReadToken,
  useTestAuthentikWriteToken,
} from './useAuthentik'
import { RoleGate } from '../auth/RoleGate'
import { useAuthUser } from '../auth/useAuthUser'

interface ConnectionFormState {
  baseUrl: string
  issuerUrlTemplate: string
  allowSelfSignedCert: boolean
  readToken: string
  syncIntervalMinutes: string
  certWarnDays: string
  certCriticalDays: string
  failedLoginThreshold: string
}

interface DefaultsFormState {
  writeToken: string
  defaultAuthFlowId: string
  defaultInvalFlowId: string
  defaultSigningKeyId: string
  /** Authentik provider-scope-mapping PKs (UUIDs) — never display names. */
  scopeMappings: string[]
  allowWildcardRedirectUris: boolean
}

function configToForm(config: AuthentikConfigDto | undefined): ConnectionFormState {
  return {
    baseUrl: config?.baseUrl ?? '',
    issuerUrlTemplate: config?.issuerUrlTemplate ?? '',
    allowSelfSignedCert: config?.allowSelfSignedCert ?? false,
    // Prefill the masked placeholder when a token is stored: leaving it as-is
    // tells the backend to keep the existing encrypted token.
    readToken: config?.hasReadToken ? AUTHENTIK_MASKED_PLACEHOLDER : '',
    syncIntervalMinutes: String(config?.syncIntervalMinutes ?? 60),
    certWarnDays: String(config?.certWarnDays ?? 30),
    certCriticalDays: String(config?.certCriticalDays ?? 7),
    failedLoginThreshold: String(config?.failedLoginThreshold ?? 25),
  }
}

function configToDefaultsForm(config: AuthentikConfigDto | undefined): DefaultsFormState {
  return {
    writeToken: config?.hasWriteToken ? AUTHENTIK_MASKED_PLACEHOLDER : '',
    defaultAuthFlowId: config?.defaultAuthFlowId ?? '',
    defaultInvalFlowId: config?.defaultInvalFlowId ?? '',
    defaultSigningKeyId: config?.defaultSigningKeyId ?? '',
    scopeMappings: config?.defaultScopeMappings ?? [],
    allowWildcardRedirectUris: config?.allowWildcardRedirectUris ?? false,
  }
}

function numberOr(value: string, fallback: number): number {
  const n = Number(value)
  return Number.isFinite(n) ? n : fallback
}

function TestResultBanner({ result }: { result: AuthentikTestConnectionResult }) {
  return (
    <div
      className={`p-3 rounded-lg border text-xs flex items-start gap-2 ${
        result.ok
          ? 'bg-emerald-950/30 border-emerald-800/50 text-emerald-300'
          : 'bg-rose-950/30 border-rose-800/50 text-rose-300'
      }`}
      data-testid="authentik-test-result"
      role="status"
    >
      {result.ok ? (
        <CheckCircle2 className="h-4 w-4 shrink-0 mt-0.5" />
      ) : (
        <AlertTriangle className="h-4 w-4 shrink-0 mt-0.5" />
      )}
      <div className="space-y-0.5">
        <div className="font-medium">{result.message}</div>
        {result.appCount !== undefined && result.appCount !== null && (
          <div className="text-[11px] font-mono text-zinc-400">
            Discovered {result.appCount} application(s) with the current token.
          </div>
        )}
      </div>
    </div>
  )
}

/**
 * Connection & saved-defaults management for the Authentik identity adapter.
 * All mutating operations are Admin-only server-side, so the settings body is
 * gated behind a RoleGate (Admin) and the Admin-only defaults/options query
 * is disabled for everyone else — non-Admins must never see enabled Admin
 * controls or trigger Admin-only fetches (which would 403).
 */
export function AuthentikConnectionSettingsCard() {
  const { hasRole } = useAuthUser()
  const configQuery = useAuthentikConfig()
  const config = configQuery.data

  const [form, setForm] = useState<ConnectionFormState>(() => configToForm(config))
  const [defaultsForm, setDefaultsForm] = useState<DefaultsFormState>(() =>
    configToDefaultsForm(config)
  )
  const [notice, setNotice] = useState<{ kind: 'info' | 'error'; text: string } | null>(null)
  const [readTestResult, setReadTestResult] = useState<AuthentikTestConnectionResult | null>(null)
  const [writeTestResult, setWriteTestResult] = useState<AuthentikTestConnectionResult | null>(null)
  const [confirmRemove, setConfirmRemove] = useState(false)

  // Re-seed the forms whenever the persisted config changes (initial load,
  // after save, or after removal) — but never clobber in-flight edits caused
  // by query invalidations triggered by our own saves.
  const configUpdatedAt = config?.updatedAt ?? null
  useEffect(() => {
    setForm(configToForm(config))
    setDefaultsForm(configToDefaultsForm(config))
    setReadTestResult(null)
    setWriteTestResult(null)
    setConfirmRemove(false)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [configUpdatedAt, config?.configured])

  const saveMutation = useSaveAuthentikConfig()
  const defaultsMutation = usePatchAuthentikDefaults()
  const deleteMutation = useDeleteAuthentikConfig()
  const testReadMutation = useTestAuthentikReadToken()
  const testWriteMutation = useTestAuthentikWriteToken()

  // GET /defaults/options is Admin-only server-side: never fire it for
  // Viewer/Operator sessions (would 403 and surface a broken error banner).
  const optionsQuery = useAuthentikDefaultsOptions(
    Boolean(config?.configured) && hasRole('Admin')
  )
  const options = optionsQuery.data

  const readTokenReady =
    form.baseUrl.trim().length > 0 &&
    form.readToken.trim().length > 0 &&
    form.readToken.trim() !== AUTHENTIK_MASKED_PLACEHOLDER
  const writeTokenReady =
    form.baseUrl.trim().length > 0 &&
    defaultsForm.writeToken.trim().length > 0 &&
    defaultsForm.writeToken.trim() !== AUTHENTIK_MASKED_PLACEHOLDER

  const scopeMappingOptions = useMemo(() => options?.scopeMappings ?? [], [options])

  const handleSaveConnection = () => {
    setNotice(null)
    saveMutation.mutate(
      {
        baseUrl: form.baseUrl.trim(),
        issuerUrlTemplate: form.issuerUrlTemplate.trim() || undefined,
        allowSelfSignedCert: form.allowSelfSignedCert,
        readToken: form.readToken.trim() || undefined,
        syncIntervalMinutes: numberOr(form.syncIntervalMinutes, 60),
        certWarnDays: numberOr(form.certWarnDays, 30),
        certCriticalDays: numberOr(form.certCriticalDays, 7),
        failedLoginThreshold: numberOr(form.failedLoginThreshold, 25),
      },
      {
        onSuccess: () =>
          setNotice({ kind: 'info', text: 'Authentik connection saved. Sync schedule updated.' }),
        onError: (err) =>
          setNotice({
            kind: 'error',
            text: err instanceof Error ? err.message : 'Failed to save Authentik connection.',
          }),
      }
    )
  }

  const handleTestRead = () => {
    setReadTestResult(null)
    testReadMutation.mutate(
      {
        baseUrl: form.baseUrl.trim(),
        token: form.readToken.trim(),
        allowSelfSignedCert: form.allowSelfSignedCert,
      },
      {
        onSuccess: (result) => setReadTestResult(result),
        onError: (err) =>
          setReadTestResult({
            ok: false,
            message: err instanceof Error ? err.message : 'Read token test failed.',
          }),
      }
    )
  }

  const handleTestWrite = () => {
    setWriteTestResult(null)
    testWriteMutation.mutate(
      {
        baseUrl: form.baseUrl.trim(),
        token: defaultsForm.writeToken.trim(),
        allowSelfSignedCert: form.allowSelfSignedCert,
      },
      {
        onSuccess: (result) => setWriteTestResult(result),
        onError: (err) =>
          setWriteTestResult({
            ok: false,
            message: err instanceof Error ? err.message : 'Write token test failed.',
          }),
      }
    )
  }

  const handleSaveDefaults = () => {
    setNotice(null)
    defaultsMutation.mutate(
      {
        writeToken: defaultsForm.writeToken.trim() || undefined,
        // Send '' verbatim for cleared selects ("Not set"): the backend normalizes
        // empty/whitespace to null so the saved default is actually cleared. Omitting
        // the field (undefined) would mean "keep existing" and make defaults sticky.
        defaultAuthFlowId: defaultsForm.defaultAuthFlowId.trim(),
        defaultInvalFlowId: defaultsForm.defaultInvalFlowId.trim(),
        defaultSigningKeyId: defaultsForm.defaultSigningKeyId.trim(),
        defaultScopeMappings: defaultsForm.scopeMappings,
        allowWildcardRedirectUris: defaultsForm.allowWildcardRedirectUris,
      },
      {
        onSuccess: () =>
          setNotice({ kind: 'info', text: 'Provisioning defaults saved.' }),
        onError: (err) =>
          setNotice({
            kind: 'error',
            text: err instanceof Error ? err.message : 'Failed to save defaults.',
          }),
      }
    )
  }

  const handleRemove = () => {
    setNotice(null)
    deleteMutation.mutate(undefined, {
      onSuccess: () => {
        setConfirmRemove(false)
        setNotice({
          kind: 'info',
          text: 'Authentik configuration removed. Cached apps, snapshots, Authentik drift findings, and the sync schedule were cleared.',
        })
      },
      onError: (err) =>
        setNotice({
          kind: 'error',
          text: err instanceof Error ? err.message : 'Failed to remove Authentik configuration.',
        }),
    })
  }

  const pending =
    saveMutation.isPending ||
    defaultsMutation.isPending ||
    deleteMutation.isPending ||
    testReadMutation.isPending ||
    testWriteMutation.isPending

  return (
    <div className="space-y-3" data-testid="authentik-settings-card">
      <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-2">
        <h3 className="text-xs font-semibold uppercase tracking-wider text-zinc-400 flex items-center gap-1.5">
          <Settings2 className="h-3.5 w-3.5 text-sky-400" />
          Connection Settings
          {config?.configured ? (
            <Badge variant="success" className="text-[9px] px-1.5 py-0">
              Configured
            </Badge>
          ) : (
            <Badge variant="default" className="text-[9px] px-1.5 py-0">
              Not configured
            </Badge>
          )}
        </h3>
        {config?.updatedAt && (
          <span className="text-[10px] text-zinc-500">
            Updated {new Date(config.updatedAt).toLocaleString()}
          </span>
        )}
      </div>

      {notice && (
        <div
          className={`p-3 border rounded-xl text-xs flex items-center justify-between gap-2 ${
            notice.kind === 'info'
              ? 'bg-sky-950/60 border-sky-800/80 text-sky-200'
              : 'bg-rose-950/40 border-rose-800/60 text-rose-300'
          }`}
          data-testid="authentik-settings-notice"
          role={notice.kind === 'error' ? 'alert' : 'status'}
        >
          <span>{notice.text}</span>
          <button
            type="button"
            onClick={() => setNotice(null)}
            className="p-1 rounded min-w-[32px] min-h-[32px] flex items-center justify-center opacity-80 hover:opacity-100 cursor-pointer"
            aria-label="Dismiss notice"
          >
            <X className="h-3.5 w-3.5" />
          </button>
        </div>
      )}

      {/* Every control below issues an Admin-only request (POST/PATCH/DELETE
          /config, token tests, defaults options) — hide the body entirely for
          Viewer/Operator instead of rendering dead controls or 403 banners. */}
      <RoleGate
        requiredRole="Admin"
        mode="hide"
        fallback={
          <div
            className="p-4 bg-zinc-900/60 border border-zinc-800 rounded-xl text-xs text-zinc-500"
            data-testid="authentik-settings-admin-only"
          >
            Connection settings can only be managed by an Admin. Ask an administrator to
            configure the Authentik adapter.
          </div>
        }
      >
        {configQuery.isLoading ? (
          <div className="p-6 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-zinc-800 rounded-xl">
            Loading Authentik connection settings...
          </div>
        ) : (
          <div className="p-4 bg-zinc-900/60 border border-zinc-800 rounded-xl space-y-4">
            {/* ------------------------------------------- base connection */}
            <div className="space-y-3">
              <h4 className="text-[11px] font-semibold uppercase tracking-wider text-zinc-500 flex items-center gap-1.5">
                <PlugZap className="h-3.5 w-3.5" />
                Base Connection
              </h4>

              <div className="grid grid-cols-1 md:grid-cols-2 gap-3">
                <Input
                  label="Base URL"
                  required
                  value={form.baseUrl}
                  onChange={(e) => setForm((f) => ({ ...f, baseUrl: e.target.value }))}
                  placeholder="https://auth.example.com"
                  autoComplete="off"
                  data-testid="authentik-base-url"
                />
                <Input
                  label="Issuer URL template"
                  value={form.issuerUrlTemplate}
                  onChange={(e) => setForm((f) => ({ ...f, issuerUrlTemplate: e.target.value }))}
                  placeholder="{baseUrl}/application/o/{slug}/"
                  className="font-mono text-xs"
                  helperText="Supports {baseUrl} and {slug} placeholders."
                  data-testid="authentik-issuer-template"
                />
              </div>

              <label className="flex items-center gap-2 text-xs text-zinc-300 cursor-pointer select-none min-h-[44px]">
                <input
                  type="checkbox"
                  checked={form.allowSelfSignedCert}
                  onChange={(e) =>
                    setForm((f) => ({ ...f, allowSelfSignedCert: e.target.checked }))
                  }
                  className="accent-sky-500 h-4 w-4"
                  data-testid="authentik-self-signed"
                />
                Allow self-signed certificates (homelab TLS)
              </label>

              <div className="space-y-1.5">
                <Input
                  label="Read-only API token"
                  type="password"
                  value={form.readToken}
                  onChange={(e) => setForm((f) => ({ ...f, readToken: e.target.value }))}
                  placeholder={
                    config?.hasReadToken
                      ? `${AUTHENTIK_MASKED_PLACEHOLDER} (stored — leave as-is to keep)`
                      : 'Paste Authentik read-only API token'
                  }
                  required={!config?.hasReadToken}
                  autoComplete="new-password"
                  data-testid="authentik-read-token"
                />
                {config?.hasReadToken && (
                  <p className="text-[11px] text-zinc-500">
                    Stored token is encrypted (AES-256-GCM). Keeping the masked placeholder preserves
                    it; paste a new token to rotate.
                  </p>
                )}
                <div className="flex flex-wrap items-center gap-2">
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    disabled={!readTokenReady || testReadMutation.isPending}
                    onClick={handleTestRead}
                    className="min-h-[44px] sm:min-h-0 gap-1.5"
                    title={
                      readTokenReady
                        ? 'Test the read token against Authentik'
                        : 'Enter a base URL and an unsaved (non-masked) token to test'
                    }
                    data-testid="authentik-test-read"
                  >
                    {testReadMutation.isPending ? 'Testing...' : 'Test Read Token'}
                  </Button>
                  {config?.lastReadTokenCheckAt && (
                    <span className="text-[10px] text-zinc-500">
                      Last checked {new Date(config.lastReadTokenCheckAt).toLocaleString()}
                    </span>
                  )}
                </div>
                {readTestResult && <TestResultBanner result={readTestResult} />}
              </div>

              <div className="grid grid-cols-2 md:grid-cols-4 gap-3">
                <Input
                  label="Sync interval (min)"
                  type="number"
                  min={15}
                  max={1440}
                  value={form.syncIntervalMinutes}
                  onChange={(e) => setForm((f) => ({ ...f, syncIntervalMinutes: e.target.value }))}
                  data-testid="authentik-sync-interval"
                />
                <Input
                  label="Cert warn (days)"
                  type="number"
                  min={1}
                  max={365}
                  value={form.certWarnDays}
                  onChange={(e) => setForm((f) => ({ ...f, certWarnDays: e.target.value }))}
                  data-testid="authentik-cert-warn"
                />
                <Input
                  label="Cert critical (days)"
                  type="number"
                  min={1}
                  max={365}
                  value={form.certCriticalDays}
                  onChange={(e) => setForm((f) => ({ ...f, certCriticalDays: e.target.value }))}
                  data-testid="authentik-cert-critical"
                />
                <Input
                  label="Failed-login threshold"
                  type="number"
                  min={1}
                  max={10000}
                  value={form.failedLoginThreshold}
                  onChange={(e) =>
                    setForm((f) => ({ ...f, failedLoginThreshold: e.target.value }))
                  }
                  data-testid="authentik-login-threshold"
                />
              </div>

              <div className="flex items-center gap-2">
                <Button
                  type="button"
                  variant="primary"
                  size="sm"
                  disabled={pending || form.baseUrl.trim().length === 0}
                  onClick={handleSaveConnection}
                  className="min-h-[44px] sm:min-h-0"
                  data-testid="authentik-save-connection"
                >
                  {saveMutation.isPending ? 'Saving...' : 'Save Connection'}
                </Button>
              </div>
            </div>

            {/* ------------------------------------------- saved defaults */}
            <div className="pt-4 border-t border-zinc-800 space-y-3">
              <h4 className="text-[11px] font-semibold uppercase tracking-wider text-zinc-500 flex items-center gap-1.5">
                <KeyRound className="h-3.5 w-3.5" />
                Provisioning Defaults
                <span className="text-zinc-600 font-normal normal-case">
                  used by the OIDC app wizard
                </span>
              </h4>

              {!config?.configured && (
                <p className="text-[11px] text-zinc-500">
                  Save the base connection first — defaults are persisted against the stored config.
                </p>
              )}

              <div className="space-y-1.5">
                <Input
                  label="Write API token"
                  type="password"
                  value={defaultsForm.writeToken}
                  onChange={(e) =>
                    setDefaultsForm((f) => ({ ...f, writeToken: e.target.value }))
                  }
                  placeholder={
                    config?.hasWriteToken
                      ? `${AUTHENTIK_MASKED_PLACEHOLDER} (stored — leave as-is to keep)`
                      : 'Paste Authentik write API token (optional)'
                  }
                  autoComplete="new-password"
                  data-testid="authentik-write-token"
                />
                <div className="flex flex-wrap items-center gap-2">
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    disabled={!writeTokenReady || testWriteMutation.isPending}
                    onClick={handleTestWrite}
                    className="min-h-[44px] sm:min-h-0 gap-1.5"
                    title={
                      writeTokenReady
                        ? 'Test the write token against Authentik'
                        : 'Enter a base URL and an unsaved (non-masked) write token to test'
                    }
                    data-testid="authentik-test-write"
                  >
                    {testWriteMutation.isPending ? 'Testing...' : 'Test Write Token'}
                  </Button>
                  {config?.lastWriteTokenCheckAt && (
                    <span className="text-[10px] text-zinc-500">
                      Last checked {new Date(config.lastWriteTokenCheckAt).toLocaleString()}
                    </span>
                  )}
                </div>
                {writeTestResult && <TestResultBanner result={writeTestResult} />}
              </div>

              {optionsQuery.isLoading && config?.configured && (
                <p className="text-[11px] text-zinc-500">Loading flows, signing keys, and scope mappings from Authentik...</p>
              )}
              {optionsQuery.isError && (
                <p className="text-[11px] text-amber-300 flex items-start gap-1.5">
                  <TriangleAlert className="h-3.5 w-3.5 shrink-0 mt-0.5" />
                  Could not load Authentik options:{' '}
                  {optionsQuery.error instanceof Error ? optionsQuery.error.message : 'error'} — using
                  manual entry below.
                </p>
              )}

              <div className="grid grid-cols-1 md:grid-cols-3 gap-3">
                {options ? (
                  <>
                    <label className="space-y-1.5 block">
                      <span className="block text-xs font-medium text-zinc-300">Default authorization flow</span>
                      <select
                        value={defaultsForm.defaultAuthFlowId}
                        onChange={(e) =>
                          setDefaultsForm((f) => ({ ...f, defaultAuthFlowId: e.target.value }))
                        }
                        className="flex h-9 w-full rounded-lg border border-zinc-800 bg-zinc-950/60 px-3 py-1 text-sm text-zinc-100 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sky-500/50"
                        data-testid="authentik-default-auth-flow"
                      >
                        <option value="">Not set</option>
                        {options.flows.map((flow) => (
                          <option key={flow.pk} value={flow.pk}>
                            {flow.name} ({flow.slug})
                          </option>
                        ))}
                      </select>
                    </label>
                    <label className="space-y-1.5 block">
                      <span className="block text-xs font-medium text-zinc-300">Default invalidation flow</span>
                      <select
                        value={defaultsForm.defaultInvalFlowId}
                        onChange={(e) =>
                          setDefaultsForm((f) => ({ ...f, defaultInvalFlowId: e.target.value }))
                        }
                        className="flex h-9 w-full rounded-lg border border-zinc-800 bg-zinc-950/60 px-3 py-1 text-sm text-zinc-100 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sky-500/50"
                        data-testid="authentik-default-inval-flow"
                      >
                        <option value="">Not set</option>
                        {options.flows.map((flow) => (
                          <option key={flow.pk} value={flow.pk}>
                            {flow.name} ({flow.slug})
                          </option>
                        ))}
                      </select>
                    </label>
                    <label className="space-y-1.5 block">
                      <span className="block text-xs font-medium text-zinc-300">Default signing key</span>
                      <select
                        value={defaultsForm.defaultSigningKeyId}
                        onChange={(e) =>
                          setDefaultsForm((f) => ({ ...f, defaultSigningKeyId: e.target.value }))
                        }
                        className="flex h-9 w-full rounded-lg border border-zinc-800 bg-zinc-950/60 px-3 py-1 text-sm text-zinc-100 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sky-500/50"
                        data-testid="authentik-default-signing-key"
                      >
                        <option value="">Not set</option>
                        {options.signingKeys.map((key) => (
                          <option key={key.pk} value={key.pk}>
                            {key.name}
                          </option>
                        ))}
                      </select>
                    </label>
                  </>
                ) : (
                  <>
                    <Input
                      label="Default authorization flow ID"
                      value={defaultsForm.defaultAuthFlowId}
                      onChange={(e) =>
                        setDefaultsForm((f) => ({ ...f, defaultAuthFlowId: e.target.value }))
                      }
                      className="font-mono text-xs"
                      placeholder="Authentik flow UUID"
                      data-testid="authentik-default-auth-flow-manual"
                    />
                    <Input
                      label="Default invalidation flow ID"
                      value={defaultsForm.defaultInvalFlowId}
                      onChange={(e) =>
                        setDefaultsForm((f) => ({ ...f, defaultInvalFlowId: e.target.value }))
                      }
                      className="font-mono text-xs"
                      placeholder="Authentik flow UUID"
                      data-testid="authentik-default-inval-flow-manual"
                    />
                    <Input
                      label="Default signing key ID"
                      value={defaultsForm.defaultSigningKeyId}
                      onChange={(e) =>
                        setDefaultsForm((f) => ({ ...f, defaultSigningKeyId: e.target.value }))
                      }
                      className="font-mono text-xs"
                      placeholder="Authentik key UUID"
                      data-testid="authentik-default-signing-key-manual"
                    />
                  </>
                )}
              </div>

              <div className="space-y-1.5">
                <span className="block text-xs font-medium text-zinc-300">Default scope mappings</span>
                {scopeMappingOptions.length > 0 ? (
                  <div
                    className="max-h-40 overflow-y-auto rounded-lg border border-zinc-800 bg-zinc-950/60 divide-y divide-zinc-800/60"
                    data-testid="authentik-scope-mappings-list"
                  >
                    {scopeMappingOptions.map((mapping) => (
                      <label
                        key={mapping.pk}
                        className="flex items-center gap-2.5 px-3 py-2 text-xs text-zinc-300 cursor-pointer hover:bg-zinc-900/70 min-h-[44px] sm:min-h-0"
                      >
                        <input
                          type="checkbox"
                          // Persist the Authentik provider-scope-mapping PK (UUID),
                          // not the display name: the backend forwards these
                          // verbatim as `property_mappings` to
                          // POST /api/v3/providers/oauth2/, which only accepts PKs.
                          checked={defaultsForm.scopeMappings.includes(mapping.pk)}
                          onChange={(e) =>
                            setDefaultsForm((f) => ({
                              ...f,
                              scopeMappings: e.target.checked
                                ? [...f.scopeMappings, mapping.pk]
                                : f.scopeMappings.filter((m) => m !== mapping.pk),
                            }))
                          }
                          className="accent-sky-500 h-4 w-4 shrink-0"
                          data-testid={`authentik-scope-mapping-${mapping.pk}`}
                        />
                        <span className="truncate">{mapping.name}</span>
                        {mapping.scope_name && (
                          <span className="text-[10px] text-zinc-500 font-mono shrink-0">
                            {mapping.scope_name}
                          </span>
                        )}
                      </label>
                    ))}
                  </div>
                ) : (
                  <Input
                    value={defaultsForm.scopeMappings.join(', ')}
                    onChange={(e) =>
                      setDefaultsForm((f) => ({
                        ...f,
                        scopeMappings: e.target.value
                          .split(',')
                          .map((s) => s.trim())
                          .filter(Boolean),
                      }))
                    }
                    placeholder="Comma-separated scope mapping PKs (UUIDs)"
                    className="font-mono text-xs"
                    data-testid="authentik-scope-mappings-manual"
                  />
                )}
                <p className="text-[11px] text-zinc-500">
                  Stored as Authentik scope-mapping PKs and applied as{' '}
                  <span className="font-mono">property_mappings</span> on providers created by the
                  wizard.
                </p>
              </div>

              <label className="flex items-center gap-2 text-xs text-zinc-300 cursor-pointer select-none min-h-[44px]">
                <input
                  type="checkbox"
                  checked={defaultsForm.allowWildcardRedirectUris}
                  onChange={(e) =>
                    setDefaultsForm((f) => ({ ...f, allowWildcardRedirectUris: e.target.checked }))
                  }
                  className="accent-sky-500 h-4 w-4"
                  data-testid="authentik-allow-wildcards"
                />
                Allow wildcard redirect URIs (<span className="font-mono">*</span>) — not recommended
              </label>

              <div className="flex items-center gap-2">
                <Button
                  type="button"
                  variant="primary"
                  size="sm"
                  disabled={pending || !config?.configured}
                  onClick={handleSaveDefaults}
                  className="min-h-[44px] sm:min-h-0"
                  data-testid="authentik-save-defaults"
                >
                  {defaultsMutation.isPending ? 'Saving...' : 'Save Defaults'}
                </Button>
              </div>
            </div>

            {/* ------------------------------------------- danger zone */}
            {config?.configured && (
              <div className="pt-4 border-t border-rose-900/40 space-y-2">
                <h4 className="text-[11px] font-semibold uppercase tracking-wider text-rose-400/80 flex items-center gap-1.5">
                  <TriangleAlert className="h-3.5 w-3.5" />
                  Danger Zone
                </h4>
                {!confirmRemove ? (
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    className="text-rose-400 border-rose-900/60 hover:bg-rose-950/30 min-h-[44px] sm:min-h-0 gap-1.5"
                    onClick={() => setConfirmRemove(true)}
                    data-testid="authentik-remove-config"
                  >
                    <Trash2 className="h-3.5 w-3.5" />
                    Remove Configuration
                  </Button>
                ) : (
                  <div className="flex flex-wrap items-center gap-2 p-2.5 rounded-lg bg-rose-950/30 border border-rose-800/60">
                    <span className="text-xs text-rose-300">
                      Remove Authentik config, cached apps, snapshots, Authentik drift findings, and
                      the sync schedule?
                    </span>
                    <Button
                      type="button"
                      variant="outline"
                      size="sm"
                      className="min-h-[44px] sm:min-h-0"
                      onClick={() => setConfirmRemove(false)}
                    >
                      Cancel
                    </Button>
                    <Button
                      type="button"
                      variant="destructive"
                      size="sm"
                      disabled={deleteMutation.isPending}
                      onClick={handleRemove}
                      className="min-h-[44px] sm:min-h-0"
                      data-testid="authentik-confirm-remove"
                    >
                      {deleteMutation.isPending ? 'Removing...' : 'Confirm Remove'}
                    </Button>
                  </div>
                )}
              </div>
            )}
          </div>
        )}
      </RoleGate>
    </div>
  )
}

