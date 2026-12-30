import { useEffect, useMemo, useState } from 'react'
import { AlertTriangle, Link2, ShieldAlert } from 'lucide-react'
import {
  Dialog,
  DialogBody,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '../../components/ui/dialog'
import { Button } from '../../components/ui/button'
import { Badge } from '../../components/ui/badge'
import { ApiError } from '../../api/client'
import type { AuthentikProviderDto, UpdateRedirectUrisResult } from '../../api/authentik'
import { useUpdateProviderRedirectUris } from './useAuthentik'

export interface AuthentikRedirectUrisModalProps {
  provider: AuthentikProviderDto | null
  open: boolean
  onClose: () => void
  /** When true, wildcard ('*') redirect URIs are permitted by policy. */
  allowWildcardRedirectUris?: boolean
  onSaved?: (message: string) => void
}

interface ValidationResult {
  uris: string[]
  errors: string[]
  warnings: string[]
}

/** Client-side mirror of the backend redirect URI policy (https-only, no fragments). */
function validateRedirectUris(lines: string[], allowWildcards: boolean): ValidationResult {
  const uris = lines.map((l) => l.trim()).filter(Boolean)
  const errors: string[] = []
  const warnings: string[] = []

  if (uris.length === 0) {
    errors.push('At least one redirect URI is required.')
  }

  for (const uri of uris) {
    if (!/^https:\/\/\S+$/i.test(uri)) {
      errors.push(`"${uri}" must be an absolute https:// URI.`)
    }
    if (uri.includes('#')) {
      errors.push(`"${uri}" must not contain a fragment ('#').`)
    }
    if (uri.includes('*') && !allowWildcards) {
      errors.push(`"${uri}" contains a wildcard ('*'), which is disabled by policy.`)
    }
    if (uri.endsWith('/')) {
      warnings.push(`"${uri}" has a trailing slash; verify the client does not expect "${uri.slice(0, -1)}".`)
    }
  }

  return { uris, errors: [...new Set(errors)], warnings: [...new Set(warnings)] }
}

/**
 * Edits the redirect URIs of an OAuth2/OIDC provider (PATCH
 * /providers/{pk}/redirect-uris). Protected applications trigger a soft
 * 409 (requiresProtectedConfirmation) — the operator must acknowledge the
 * lock-out warning and re-submit with confirmProtectedApp=true.
 */
export function AuthentikRedirectUrisModal({
  provider,
  open,
  onClose,
  allowWildcardRedirectUris = false,
  onSaved,
}: AuthentikRedirectUrisModalProps) {
  const updateMutation = useUpdateProviderRedirectUris()
  const [text, setText] = useState('')
  const [clientErrors, setClientErrors] = useState<string[]>([])
  const [protectedWarning, setProtectedWarning] = useState<{
    appSlug: string
    warning: string | null
  } | null>(null)
  const [confirmChecked, setConfirmChecked] = useState(false)

  useEffect(() => {
    if (open && provider) {
      setText(provider.redirectUris.map((u) => u.url).join('\n'))
      setClientErrors([])
      setProtectedWarning(null)
      setConfirmChecked(false)
    }
  }, [open, provider])

  const validation = useMemo(
    () => validateRedirectUris(text.split('\n'), allowWildcardRedirectUris),
    [text, allowWildcardRedirectUris]
  )

  if (!provider) return null

  const providerLabel = provider.appName || provider.appSlug || `provider ${provider.providerPk}`

  const submit = (confirmProtectedApp: boolean) => {
    const { uris, errors } = validateRedirectUris(text.split('\n'), allowWildcardRedirectUris)
    setClientErrors(errors)
    if (errors.length > 0) return

    updateMutation.mutate(
      { providerPk: provider.providerPk, redirectUris: uris, confirmProtectedApp },
      {
        onSuccess: (result: UpdateRedirectUrisResult) => {
          if (result.success) {
            onSaved?.(
              `Redirect URIs updated for ${result.appSlug || providerLabel}.`
            )
            onClose()
          } else {
            setClientErrors(result.errors.length > 0 ? result.errors : ['Update failed.'])
          }
        },
        onError: (err) => {
          if (err instanceof ApiError && err.status === 409) {
            const body = err.responseBody as UpdateRedirectUrisResult | undefined
            if (body?.requiresProtectedConfirmation) {
              setProtectedWarning({
                appSlug: body.appSlug || providerLabel,
                warning: body.warning ?? null,
              })
              setConfirmChecked(false)
              return
            }
          }
          setClientErrors([err instanceof Error ? err.message : 'Failed to update redirect URIs.'])
        },
      }
    )
  }

  const busy = updateMutation.isPending

  return (
    <Dialog open={open} onClose={onClose} maxWidth="lg">
      <DialogHeader onClose={onClose}>
        <div className="flex items-center gap-2">
          <Link2 className="h-4 w-4 text-sky-400" />
          <DialogTitle>Edit Redirect URIs</DialogTitle>
        </div>
        <p className="text-xs text-zinc-400 mt-1.5">
          Provider <span className="font-mono text-zinc-300">{provider.providerPk}</span>
          {provider.clientId && (
            <>
              {' · '}client <span className="font-mono text-zinc-300">{provider.clientId}</span>
            </>
          )}
          {provider.isProtected && (
            <Badge variant="destructive" className="ml-2 text-[9px] px-1.5 py-0 align-middle">
              PROTECTED
            </Badge>
          )}
        </p>
      </DialogHeader>

      <DialogBody className="space-y-4">
        <div className="space-y-1.5">
          <label htmlFor="authentik-redirect-uris" className="block text-xs font-medium text-zinc-300">
            Redirect URIs <span className="text-rose-400">*</span>
          </label>
          <textarea
            id="authentik-redirect-uris"
            value={text}
            onChange={(e) => setText(e.target.value)}
            rows={6}
            spellCheck={false}
            placeholder={'https://app.example.com/oauth/callback\nhttps://app.example.com/sso/oidc'}
            className="w-full rounded-lg border border-zinc-800 bg-zinc-950/60 px-3 py-2 text-xs font-mono text-zinc-100 placeholder:text-zinc-600 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sky-500/50 focus-visible:border-sky-500 transition-colors"
            data-testid="authentik-redirect-uris-textarea"
          />
          <p className="text-[11px] text-zinc-500">
            One URI per line. URIs must be absolute <span className="font-mono">https://</span> addresses;
            fragments and wildcards are rejected.
          </p>
        </div>

        {validation.warnings.length > 0 && (
          <div className="p-3 rounded-lg bg-amber-950/30 border border-amber-800/50 text-xs text-amber-300 space-y-1">
            {validation.warnings.map((w) => (
              <div key={w} className="flex items-start gap-2">
                <AlertTriangle className="h-3.5 w-3.5 shrink-0 mt-0.5" />
                <span>{w}</span>
              </div>
            ))}
          </div>
        )}

        {clientErrors.length > 0 && (
          <div
            className="p-3 rounded-lg bg-rose-950/30 border border-rose-800/50 text-xs text-rose-300 space-y-1"
            data-testid="authentik-redirect-uris-errors"
            role="alert"
          >
            {clientErrors.map((e) => (
              <div key={e}>{e}</div>
            ))}
          </div>
        )}

        {protectedWarning && (
          <div
            className="p-3 rounded-lg bg-amber-950/40 border border-amber-700/60 text-xs text-amber-200 space-y-2"
            data-testid="authentik-protected-app-warning"
            role="alert"
          >
            <div className="flex items-start gap-2">
              <ShieldAlert className="h-4 w-4 shrink-0 mt-0.5 text-amber-400" />
              <span>
                <strong>Application {protectedWarning.appSlug} is protected</strong> — modifying
                redirect URIs may lock you out of the application if the new URIs do not match what
                the client actually sends.
                {protectedWarning.warning && (
                  <span className="block mt-1 text-amber-300/80">{protectedWarning.warning}</span>
                )}
              </span>
            </div>
            <label className="flex items-center gap-2 cursor-pointer select-none min-h-[44px] text-amber-100">
              <input
                type="checkbox"
                checked={confirmChecked}
                onChange={(e) => setConfirmChecked(e.target.checked)}
                className="accent-amber-500 h-4 w-4"
                data-testid="authentik-confirm-protected-app"
              />
              I understand the risk and want to update this protected application
            </label>
          </div>
        )}
      </DialogBody>

      <DialogFooter>
        <Button
          type="button"
          variant="outline"
          size="sm"
          className="min-h-[44px] sm:min-h-0"
          onClick={onClose}
        >
          Cancel
        </Button>
        {protectedWarning ? (
          <Button
            type="button"
            variant="destructive"
            size="sm"
            disabled={busy || !confirmChecked}
            onClick={() => submit(true)}
            className="min-h-[44px] sm:min-h-0"
            data-testid="authentik-confirm-protected-submit"
          >
            {busy ? 'Updating...' : 'Confirm & Update Anyway'}
          </Button>
        ) : (
          <Button
            type="button"
            variant="primary"
            size="sm"
            disabled={busy || validation.errors.length > 0}
            onClick={() => submit(false)}
            className="min-h-[44px] sm:min-h-0"
            data-testid="authentik-save-redirect-uris"
          >
            {busy ? 'Updating...' : 'Update Redirect URIs'}
          </Button>
        )}
      </DialogFooter>
    </Dialog>
  )
}