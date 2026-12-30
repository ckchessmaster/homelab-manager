import { useEffect, useMemo, useState } from 'react'
import {
  AlertTriangle,
  ArrowLeft,
  ArrowRight,
  Check,
  Copy,
  KeyRound,
  Rocket,
  Search,
  ShieldAlert,
  ShieldCheck,
} from 'lucide-react'
import {
  Dialog,
  DialogBody,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '../../components/ui/dialog'
import { Button } from '../../components/ui/button'
import { Input } from '../../components/ui/input'
import { Select } from '../../components/ui/select'
import { Badge } from '../../components/ui/badge'
import { ApiError } from '../../api/client'
import type {
  OidcAppCreateResult,
  OidcAppPreviewRequest,
  OidcAppPreviewResponse,
} from '../../api/authentik'
import { useAuthentikGroups, useCreateOidcApp, usePreviewOidcApp } from './useAuthentik'

type WizardStep = 'form' | 'preview' | 'result'

export interface AuthentikOidcAppWizardProps {
  open: boolean
  onClose: () => void
}

interface WizardFormState {
  name: string
  slug: string
  launchUrl: string
  description: string
  iconUrl: string
  redirectUris: string
  clientType: 'confidential' | 'public'
  includeGroupsScope: boolean
}

const EMPTY_FORM: WizardFormState = {
  name: '',
  slug: '',
  launchUrl: '',
  description: '',
  iconUrl: '',
  redirectUris: '',
  clientType: 'confidential',
  includeGroupsScope: false,
}

function parseUris(text: string): string[] {
  return text
    .split('\n')
    .map((l) => l.trim())
    .filter(Boolean)
}

function CopyButton({ value, label }: { value: string; label: string }) {
  const [copied, setCopied] = useState(false)

  const handleCopy = async () => {
    try {
      if (navigator.clipboard?.writeText) {
        await navigator.clipboard.writeText(value)
        setCopied(true)
        setTimeout(() => setCopied(false), 2000)
      }
    } catch {
      // Clipboard unavailable (e.g. insecure context); the value stays selectable.
    }
  }

  return (
    <Button
      type="button"
      variant="outline"
      size="sm"
      onClick={handleCopy}
      className="h-8 gap-1.5 shrink-0"
      aria-label={label}
    >
      {copied ? <Check className="h-3.5 w-3.5 text-emerald-400" /> : <Copy className="h-3.5 w-3.5" />}
      {copied ? 'Copied' : 'Copy'}
    </Button>
  )
}

/**
 * Multi-step wizard that provisions a new OIDC application + provider +
 * policy bindings in Authentik: form -> preview (server-validated payloads,
 * duplicate-slug 409 conflict handling) -> create with ONE-TIME client secret
 * handoff for confidential clients.
 */
export function AuthentikOidcAppWizard({ open, onClose }: AuthentikOidcAppWizardProps) {
  const [step, setStep] = useState<WizardStep>('form')
  const [form, setForm] = useState<WizardFormState>(EMPTY_FORM)
  const [selectedGroupIds, setSelectedGroupIds] = useState<string[]>([])
  const [groupFilter, setGroupFilter] = useState('')
  const [preview, setPreview] = useState<OidcAppPreviewResponse | null>(null)
  const [previewConflict, setPreviewConflict] = useState(false)
  const [previewError, setPreviewError] = useState<string | null>(null)
  const [createResult, setCreateResult] = useState<OidcAppCreateResult | null>(null)
  const [createError, setCreateError] = useState<string | null>(null)

  const groupsQuery = useAuthentikGroups(open)
  const previewMutation = usePreviewOidcApp()
  const createMutation = useCreateOidcApp()

  useEffect(() => {
    if (open) {
      setStep('form')
      setForm(EMPTY_FORM)
      setSelectedGroupIds([])
      setGroupFilter('')
      setPreview(null)
      setPreviewConflict(false)
      setPreviewError(null)
      setCreateResult(null)
      setCreateError(null)
    }
  }, [open])

  const filteredGroups = useMemo(() => {
    const list = groupsQuery.data ?? []
    const q = groupFilter.trim().toLowerCase()
    const filtered = q ? list.filter((g) => g.name.toLowerCase().includes(q)) : list
    return [...filtered].sort((a, b) => a.name.localeCompare(b.name))
  }, [groupsQuery.data, groupFilter])

  const buildRequest = (): OidcAppPreviewRequest => ({
    name: form.name.trim(),
    slug: form.slug.trim() || undefined,
    launchUrl: form.launchUrl.trim() || undefined,
    description: form.description.trim() || undefined,
    iconUrl: form.iconUrl.trim() || undefined,
    redirectUris: parseUris(form.redirectUris),
    allowedGroupIds: selectedGroupIds,
    clientType: form.clientType,
    includeGroupsScope: form.includeGroupsScope,
  })

  const handlePreview = () => {
    setPreviewError(null)
    setPreviewConflict(false)
    previewMutation.mutate(buildRequest(), {
      onSuccess: (result) => {
        setPreview(result)
        setStep('preview')
      },
      onError: (err) => {
        if (err instanceof ApiError && err.status === 409) {
          const conflictBody = err.responseBody as OidcAppPreviewResponse | undefined
          if (conflictBody) {
            setPreview(conflictBody)
            setPreviewConflict(true)
            setStep('preview')
            return
          }
        }
        setPreviewError(err instanceof Error ? err.message : 'Preview failed.')
      },
    })
  }

  const handleCreate = () => {
    setCreateError(null)
    createMutation.mutate(buildRequest(), {
      onSuccess: (result) => {
        setCreateResult(result)
        setStep('result')
      },
      onError: (err) => {
        if (err instanceof ApiError && err.status === 400) {
          const failure = err.responseBody as OidcAppCreateResult | undefined
          if (failure) {
            setCreateResult(failure)
            setStep('result')
            return
          }
        }
        setCreateError(err instanceof Error ? err.message : 'Application creation failed.')
      },
    })
  }

  const formValid = form.name.trim().length > 0 && parseUris(form.redirectUris).length > 0

  return (
    <Dialog open={open} onClose={onClose} maxWidth="xl">
      <DialogHeader onClose={onClose}>
        <div className="flex items-center gap-2">
          <KeyRound className="h-4 w-4 text-sky-400" />
          <DialogTitle>
            {step === 'form' && 'New OIDC Application'}
            {step === 'preview' && 'Preview — New OIDC Application'}
            {step === 'result' && (createResult?.success ? 'Application Created' : 'Creation Failed')}
          </DialogTitle>
        </div>
        <div className="flex items-center gap-1.5 mt-2 text-[10px] uppercase tracking-wider">
          {(['form', 'preview', 'result'] as WizardStep[]).map((s, i) => (
            <span key={s} className="flex items-center gap-1.5">
              {i > 0 && <span className="text-zinc-700">→</span>}
              <span className={step === s ? 'text-sky-300 font-semibold' : 'text-zinc-600'}>
                {s === 'form' ? '1. Configure' : s === 'preview' ? '2. Preview' : '3. Provision'}
              </span>
            </span>
          ))}
        </div>
      </DialogHeader>

      <DialogBody className="space-y-4">
        {/* ------------------------------------------------ step 1: form */}
        {step === 'form' && (
          <>
            <div className="grid grid-cols-1 sm:grid-cols-2 gap-3">
              <Input
                label="Application name"
                required
                value={form.name}
                onChange={(e) => setForm((f) => ({ ...f, name: e.target.value }))}
                placeholder="e.g. Grafana"
                data-testid="wizard-name"
              />
              <Input
                label="Slug (optional)"
                value={form.slug}
                onChange={(e) => setForm((f) => ({ ...f, slug: e.target.value }))}
                placeholder="Derived from name when blank"
                className="font-mono"
                data-testid="wizard-slug"
              />
              <Input
                label="Launch URL"
                value={form.launchUrl}
                onChange={(e) => setForm((f) => ({ ...f, launchUrl: e.target.value }))}
                placeholder="https://grafana.example.com"
                data-testid="wizard-launch-url"
              />
              <Input
                label="Icon URL"
                value={form.iconUrl}
                onChange={(e) => setForm((f) => ({ ...f, iconUrl: e.target.value }))}
                placeholder="https://.../icon.png"
                data-testid="wizard-icon-url"
              />
            </div>

            <Input
              label="Description"
              value={form.description}
              onChange={(e) => setForm((f) => ({ ...f, description: e.target.value }))}
              placeholder="What this application is for..."
              data-testid="wizard-description"
            />

            <div className="space-y-1.5">
              <label htmlFor="wizard-redirect-uris" className="block text-xs font-medium text-zinc-300">
                Redirect URIs <span className="text-rose-400">*</span>
              </label>
              <textarea
                id="wizard-redirect-uris"
                value={form.redirectUris}
                onChange={(e) => setForm((f) => ({ ...f, redirectUris: e.target.value }))}
                rows={3}
                spellCheck={false}
                placeholder={'https://grafana.example.com/login/generic_oauth\nhttps://grafana.example.com/oidc/callback'}
                className="w-full rounded-lg border border-zinc-800 bg-zinc-950/60 px-3 py-2 text-xs font-mono text-zinc-100 placeholder:text-zinc-600 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sky-500/50 focus-visible:border-sky-500 transition-colors"
                data-testid="wizard-redirect-uris"
              />
              <p className="text-[11px] text-zinc-500">
                One absolute https:// URI per line. Validated server-side on preview.
              </p>
            </div>

            <div className="grid grid-cols-1 sm:grid-cols-2 gap-3">
              <Select
                label="Client type"
                value={form.clientType}
                onChange={(e) =>
                  setForm((f) => ({ ...f, clientType: e.target.value as 'confidential' | 'public' }))
                }
                className="bg-zinc-950/80 border-zinc-800 text-xs"
                data-testid="wizard-client-type"
              >
                <option value="confidential">Confidential (server-side, gets a secret)</option>
                <option value="public">Public (SPA / native, no secret)</option>
              </Select>
              <label className="flex items-center gap-2 text-xs text-zinc-300 cursor-pointer select-none min-h-[44px] sm:min-h-0 sm:pt-5">
                <input
                  type="checkbox"
                  checked={form.includeGroupsScope}
                  onChange={(e) => setForm((f) => ({ ...f, includeGroupsScope: e.target.checked }))}
                  className="accent-sky-500 h-4 w-4"
                  data-testid="wizard-include-groups-scope"
                />
                Request groups scope (openid + groups claims)
              </label>
            </div>

            {/* Allowed groups multi-select */}
            <div className="space-y-1.5">
              <div className="flex items-center justify-between gap-2">
                <span className="block text-xs font-medium text-zinc-300">
                  Allowed groups{' '}
                  <span className="text-zinc-500 font-normal">
                    ({selectedGroupIds.length} selected — policy bindings restrict app access)
                  </span>
                </span>
              </div>

              {groupsQuery.isLoading ? (
                <div className="p-4 text-center text-xs text-zinc-500 bg-zinc-950/60 border border-zinc-800 rounded-lg">
                  Loading Authentik groups...
                </div>
              ) : groupsQuery.isError ? (
                <div className="p-3 text-xs text-amber-300 bg-amber-950/30 border border-amber-800/50 rounded-lg">
                  Failed to load groups:{' '}
                  {groupsQuery.error instanceof Error ? groupsQuery.error.message : 'network error'}
                </div>
              ) : (
                <>
                  <div className="relative">
                    <Search className="absolute left-2.5 top-1/2 -translate-y-1/2 h-3.5 w-3.5 text-zinc-500 pointer-events-none" />
                    <Input
                      value={groupFilter}
                      onChange={(e) => setGroupFilter(e.target.value)}
                      placeholder="Filter groups..."
                      className="h-8 pl-8 bg-zinc-950/80 border-zinc-800 text-xs"
                      aria-label="Filter groups"
                      data-testid="wizard-group-filter"
                    />
                  </div>
                  <div
                    className="max-h-44 overflow-y-auto rounded-lg border border-zinc-800 bg-zinc-950/60 divide-y divide-zinc-800/60"
                    data-testid="wizard-groups-list"
                  >
                    {filteredGroups.length === 0 ? (
                      <div className="p-3 text-xs text-zinc-500">No groups found.</div>
                    ) : (
                      filteredGroups.map((group) => (
                        <label
                          key={group.pk}
                          className="flex items-center gap-2.5 px-3 py-2 text-xs text-zinc-300 cursor-pointer hover:bg-zinc-900/70 min-h-[44px] sm:min-h-0"
                        >
                          <input
                            type="checkbox"
                            checked={selectedGroupIds.includes(group.pk)}
                            onChange={(e) =>
                              setSelectedGroupIds((prev) =>
                                e.target.checked
                                  ? [...prev, group.pk]
                                  : prev.filter((id) => id !== group.pk)
                              )
                            }
                            className="accent-sky-500 h-4 w-4 shrink-0"
                            data-testid={`wizard-group-${group.pk}`}
                          />
                          <span className="truncate">{group.name}</span>
                          {group.is_superuser && (
                            <Badge variant="warning" className="text-[9px] px-1.5 py-0 shrink-0">
                              superuser
                            </Badge>
                          )}
                        </label>
                      ))
                    )}
                  </div>
                </>
              )}
            </div>

            {previewError && (
              <div
                className="p-3 rounded-lg bg-rose-950/30 border border-rose-800/50 text-xs text-rose-300"
                role="alert"
              >
                {previewError}
              </div>
            )}
          </>
        )}

        {/* ------------------------------------------------ step 2: preview */}
        {step === 'preview' && preview && (
          <>
            {previewConflict && (
              <div
                className="p-3 rounded-lg bg-rose-950/40 border border-rose-800/60 text-xs text-rose-300 flex items-start gap-2"
                data-testid="wizard-conflict-banner"
                role="alert"
              >
                <ShieldAlert className="h-4 w-4 shrink-0 mt-0.5" />
                <span>
                  <strong>Duplicate slug.</strong> An Authentik application with this slug already
                  exists. Go back and choose a different name or slug.
                </span>
              </div>
            )}

            {preview.errors.length > 0 && (
              <div
                className="p-3 rounded-lg bg-rose-950/30 border border-rose-800/50 text-xs text-rose-300 space-y-1"
                data-testid="wizard-preview-errors"
              >
                {preview.errors.map((e) => (
                  <div key={e} className="flex items-start gap-2">
                    <AlertTriangle className="h-3.5 w-3.5 shrink-0 mt-0.5" />
                    <span>{e}</span>
                  </div>
                ))}
              </div>
            )}

            {preview.warnings.length > 0 && (
              <div className="p-3 rounded-lg bg-amber-950/30 border border-amber-800/50 text-xs text-amber-300 space-y-1">
                {preview.warnings.map((w) => (
                  <div key={w} className="flex items-start gap-2">
                    <AlertTriangle className="h-3.5 w-3.5 shrink-0 mt-0.5" />
                    <span>{w}</span>
                  </div>
                ))}
              </div>
            )}

            <div className="grid grid-cols-1 sm:grid-cols-3 gap-3 text-xs">
              <div className="p-3 rounded-lg bg-zinc-950/60 border border-zinc-800 space-y-1">
                <div className="text-[10px] uppercase tracking-wider text-zinc-500">Slug</div>
                <div className="font-mono text-zinc-100" data-testid="wizard-preview-slug">
                  {preview.slug}
                </div>
              </div>
              <div className="p-3 rounded-lg bg-zinc-950/60 border border-zinc-800 space-y-1">
                <div className="text-[10px] uppercase tracking-wider text-zinc-500">Provider</div>
                <div className="text-zinc-100 truncate" title={preview.providerName}>
                  {preview.providerName}
                </div>
              </div>
              <div className="p-3 rounded-lg bg-zinc-950/60 border border-zinc-800 space-y-1">
                <div className="text-[10px] uppercase tracking-wider text-zinc-500">Issuer URL</div>
                <div className="font-mono text-zinc-100 break-all" data-testid="wizard-preview-issuer">
                  {preview.issuerUrl}
                </div>
              </div>
            </div>

            <details className="rounded-lg border border-zinc-800 bg-zinc-950/40 px-3 py-2">
              <summary className="text-xs text-zinc-400 cursor-pointer select-none min-h-[32px] flex items-center">
                Provider payload ({preview.providerPayload ? 'ready' : 'empty'})
              </summary>
              <pre className="mt-2 p-2 rounded bg-zinc-950 border border-zinc-800 text-[11px] font-mono text-zinc-300 overflow-x-auto">
                {JSON.stringify(preview.providerPayload, null, 2)}
              </pre>
            </details>
            <details className="rounded-lg border border-zinc-800 bg-zinc-950/40 px-3 py-2">
              <summary className="text-xs text-zinc-400 cursor-pointer select-none min-h-[32px] flex items-center">
                Application payload
              </summary>
              <pre className="mt-2 p-2 rounded bg-zinc-950 border border-zinc-800 text-[11px] font-mono text-zinc-300 overflow-x-auto">
                {JSON.stringify(preview.applicationPayload, null, 2)}
              </pre>
            </details>
            {preview.policyBindingPayloads.length > 0 && (
              <details className="rounded-lg border border-zinc-800 bg-zinc-950/40 px-3 py-2">
                <summary className="text-xs text-zinc-400 cursor-pointer select-none min-h-[32px] flex items-center">
                  Policy bindings ({preview.policyBindingPayloads.length})
                </summary>
                <pre className="mt-2 p-2 rounded bg-zinc-950 border border-zinc-800 text-[11px] font-mono text-zinc-300 overflow-x-auto">
                  {JSON.stringify(preview.policyBindingPayloads, null, 2)}
                </pre>
              </details>
            )}

            {preview.valid && (
              <p className="text-[11px] text-zinc-500 flex items-center gap-1.5">
                <ShieldCheck className="h-3.5 w-3.5 text-emerald-400" />
                Preview validated. Creating will provision the provider, application, and policy
                bindings in Authentik.
              </p>
            )}
          </>
        )}

        {/* ------------------------------------------------ step 3: result */}
        {step === 'result' && createResult && createResult.success && (
          <>
            {createResult.clientSecret ? (
              <div
                className="p-4 rounded-xl bg-amber-950/30 border border-amber-700/60 space-y-3"
                data-testid="oidc-secret-panel"
              >
                <div className="flex items-start gap-2 text-xs text-amber-200">
                  <ShieldAlert className="h-4 w-4 shrink-0 mt-0.5 text-amber-400" />
                  <span>
                    <strong>This client secret is shown once and never stored by ControlPlane.</strong>{' '}
                    Copy it now — it cannot be retrieved later.
                  </span>
                </div>
                <div className="flex items-center gap-2">
                  <code
                    className="flex-1 min-w-0 p-2.5 rounded-lg bg-zinc-950 border border-zinc-800 text-xs font-mono text-emerald-300 break-all select-all"
                    data-testid="oidc-client-secret"
                  >
                    {createResult.clientSecret}
                  </code>
                  <CopyButton value={createResult.clientSecret} label="Copy client secret" />
                </div>
                {createResult.secretHandoffNote && (
                  <p className="text-[11px] text-amber-300/80">{createResult.secretHandoffNote}</p>
                )}
              </div>
            ) : (
              <div
                className="p-4 rounded-xl bg-emerald-950/30 border border-emerald-800/50 text-xs text-emerald-300 flex items-start gap-2"
                data-testid="oidc-success-panel"
              >
                <ShieldCheck className="h-4 w-4 shrink-0 mt-0.5" />
                <span>
                  Application created. Public clients do not receive a secret — authentication uses
                  PKCE.
                </span>
              </div>
            )}

            <div className="grid grid-cols-1 gap-2 text-xs">
              {createResult.issuerUrl && (
                <div className="flex items-center gap-2 p-2.5 rounded-lg bg-zinc-950/60 border border-zinc-800">
                  <span className="text-[10px] uppercase tracking-wider text-zinc-500 w-20 shrink-0">
                    Issuer
                  </span>
                  <code className="flex-1 min-w-0 font-mono text-zinc-200 break-all select-all">
                    {createResult.issuerUrl}
                  </code>
                  <CopyButton value={createResult.issuerUrl} label="Copy issuer URL" />
                </div>
              )}
              {createResult.clientId && (
                <div className="flex items-center gap-2 p-2.5 rounded-lg bg-zinc-950/60 border border-zinc-800">
                  <span className="text-[10px] uppercase tracking-wider text-zinc-500 w-20 shrink-0">
                    Client ID
                  </span>
                  <code className="flex-1 min-w-0 font-mono text-zinc-200 break-all select-all">
                    {createResult.clientId}
                  </code>
                  <CopyButton value={createResult.clientId} label="Copy client ID" />
                </div>
              )}
              {createResult.appSlug && (
                <div className="flex items-center gap-2 p-2.5 rounded-lg bg-zinc-950/60 border border-zinc-800">
                  <span className="text-[10px] uppercase tracking-wider text-zinc-500 w-20 shrink-0">
                    App slug
                  </span>
                  <code className="flex-1 min-w-0 font-mono text-zinc-200">{createResult.appSlug}</code>
                  <Badge variant="success" className="text-[9px] px-1.5 py-0 shrink-0">
                    created
                  </Badge>
                </div>
              )}
            </div>

            {createResult.orphanedResources.length > 0 && (
              <div className="p-3 rounded-lg bg-amber-950/30 border border-amber-800/50 text-xs text-amber-300 space-y-1">
                <div className="font-medium">Partial resources were created and may need cleanup:</div>
                {createResult.orphanedResources.map((r) => (
                  <div key={r} className="font-mono text-[11px]">
                    {r}
                  </div>
                ))}
              </div>
            )}
          </>
        )}

        {step === 'result' && createResult && !createResult.success && (
          <div
            className="p-4 rounded-xl bg-rose-950/30 border border-rose-800/60 space-y-3"
            data-testid="oidc-failure-panel"
          >
            <div className="flex items-start gap-2 text-xs text-rose-300">
              <AlertTriangle className="h-4 w-4 shrink-0 mt-0.5" />
              <div className="space-y-1">
                <div className="font-medium">Application creation failed.</div>
                {createResult.error && <div>{createResult.error}</div>}
              </div>
            </div>
            <div className="grid grid-cols-1 sm:grid-cols-2 gap-2 text-[11px]">
              {createResult.failedStep && (
                <div className="p-2.5 rounded-lg bg-zinc-950/60 border border-zinc-800">
                  <span className="text-zinc-500 uppercase tracking-wider text-[10px] block">
                    Failed step
                  </span>
                  <span className="font-mono text-rose-300">{createResult.failedStep}</span>
                </div>
              )}
              {createResult.rollbackStatus && (
                <div className="p-2.5 rounded-lg bg-zinc-950/60 border border-zinc-800">
                  <span className="text-zinc-500 uppercase tracking-wider text-[10px] block">
                    Rollback
                  </span>
                  <span className="font-mono text-zinc-300">{createResult.rollbackStatus}</span>
                </div>
              )}
            </div>
            {createResult.orphanedResources.length > 0 && (
              <div className="p-2.5 rounded-lg bg-amber-950/30 border border-amber-800/50 text-[11px] text-amber-300 space-y-1">
                <div className="font-medium">
                  Orphaned resources requiring manual cleanup:
                </div>
                {createResult.orphanedResources.map((r) => (
                  <div key={r} className="font-mono">
                    {r}
                  </div>
                ))}
              </div>
            )}
          </div>
        )}

        {step === 'result' && !createResult && createError && (
          <div
            className="p-3 rounded-lg bg-rose-950/30 border border-rose-800/50 text-xs text-rose-300"
            role="alert"
          >
            {createError}
          </div>
        )}
      </DialogBody>

      <DialogFooter>
        {step === 'form' && (
          <>
            <Button
              type="button"
              variant="outline"
              size="sm"
              className="min-h-[44px] sm:min-h-0"
              onClick={onClose}
            >
              Cancel
            </Button>
            <Button
              type="button"
              variant="primary"
              size="sm"
              disabled={!formValid || previewMutation.isPending}
              onClick={handlePreview}
              className="min-h-[44px] sm:min-h-0 gap-1.5"
              data-testid="wizard-preview-button"
            >
              {previewMutation.isPending ? 'Previewing...' : 'Preview'}
              <ArrowRight className="h-3.5 w-3.5" />
            </Button>
          </>
        )}

        {step === 'preview' && (
          <>
            <Button
              type="button"
              variant="outline"
              size="sm"
              className="min-h-[44px] sm:min-h-0 gap-1.5"
              onClick={() => setStep('form')}
              data-testid="wizard-back-button"
            >
              <ArrowLeft className="h-3.5 w-3.5" />
              Back
            </Button>
            <Button
              type="button"
              variant="primary"
              size="sm"
              disabled={!preview?.valid || createMutation.isPending}
              onClick={handleCreate}
              className="min-h-[44px] sm:min-h-0 gap-1.5"
              data-testid="wizard-create-button"
            >
              {createMutation.isPending ? 'Creating...' : 'Create Application'}
              <Rocket className="h-3.5 w-3.5" />
            </Button>
          </>
        )}

        {step === 'result' && (
          <Button
            type="button"
            variant={createResult?.success ? 'primary' : 'outline'}
            size="sm"
            className="min-h-[44px] sm:min-h-0"
            onClick={onClose}
            data-testid="wizard-done-button"
          >
            Done
          </Button>
        )}
      </DialogFooter>
    </Dialog>
  )
}