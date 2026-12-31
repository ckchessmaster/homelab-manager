import { useState } from 'react'
import {
  Dialog,
  DialogBody,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '../../components/ui/dialog'
import { Badge } from '../../components/ui/badge'
import { Button } from '../../components/ui/button'
import { RoleGate } from '../auth/RoleGate'
import {
  useHostAuthHealth,
  useReAdoptHost,
  useRevokeHostAuthToken,
  useRotateHostAuthToken,
} from './useSecurityAudit'
import { formatDateTime, formatRelativeTime } from './sbomFormat'
import type { HostSbomStatusDto } from '../../api/security'
import type { RotateHostAuthTokenResponse } from '../../api/hosts'
import { Check, Copy, KeyRound, RefreshCcw, ShieldAlert, TriangleAlert, X } from 'lucide-react'

export interface HostAuthRotationDialogProps {
  host: HostSbomStatusDto
  onClose: () => void
}

type DialogPhase = 'idle' | 'confirm-rotate' | 'rotated'

function copyToClipboard(text: string): void {
  try {
    void navigator.clipboard?.writeText(text)
  } catch {
    // Clipboard unavailable (e.g. insecure context) — the block stays selectable.
  }
}

function CommandBlock({
  label,
  command,
  testId,
}: {
  label: string
  command: string
  testId: string
}) {
  const [copied, setCopied] = useState(false)

  const handleCopy = () => {
    copyToClipboard(command)
    setCopied(true)
    setTimeout(() => setCopied(false), 2000)
  }

  return (
    <div className="space-y-1" data-testid={testId}>
      <div className="flex items-center justify-between gap-2">
        <span className="text-[11px] font-semibold uppercase tracking-wider text-zinc-400">
          {label}
        </span>
        <Button
          variant="ghost"
          size="sm"
          className="h-7 min-h-[32px] gap-1 text-[11px]"
          onClick={handleCopy}
          aria-label={`Copy ${label}`}
        >
          {copied ? <Check className="h-3 w-3 text-emerald-400" /> : <Copy className="h-3 w-3" />}
          {copied ? 'Copied' : 'Copy'}
        </Button>
      </div>
      <pre className="max-h-28 overflow-auto rounded-lg bg-zinc-950/80 border border-zinc-800 p-2.5 font-mono text-[11px] text-zinc-200 whitespace-pre-wrap break-all select-all">
        {command}
      </pre>
    </div>
  )
}

function DetailRow({ label, children }: { label: string; children: React.ReactNode }) {
  return (
    <div className="grid grid-cols-[150px_1fr] gap-2 text-xs py-1.5">
      <span className="text-zinc-500">{label}</span>
      <span className="text-zinc-200 min-w-0 break-words">{children}</span>
    </div>
  )
}

/** Semantic color for the last HTTP upload status code. */
function uploadStatusColor(status: number | null): string {
  if (status === null || status === undefined) return 'text-zinc-500'
  if (status >= 200 && status < 300) return 'text-emerald-300'
  if (status === 401 || status === 403) return 'text-rose-300'
  return 'text-amber-300'
}

/**
 * Admin-only agent auth token lifecycle dialog: displays the WS/HTTP auth
 * modes, token prefix/issuance, and last upload diagnostics from
 * GET /api/v1/hosts/{hostId}/auth-health, then offers:
 *  - Token rotation (one-time confirmation + optional "revoke previous
 *    token"), revealing the ONE-TIME Windows/Linux installer commands;
 *  - "Re-adopt Host Now" (confirm -> POST re-adopt -> step-by-step result);
 *  - Destructive "Revoke Token" with an explicit confirmation guard.
 * The raw token never persists past the dialog's lifetime: closing it clears
 * the rotation result from component state.
 */
export function HostAuthRotationDialog({ host, onClose }: HostAuthRotationDialogProps) {
  const healthQuery = useHostAuthHealth(host.hostId)
  const rotateMutation = useRotateHostAuthToken()
  const revokeMutation = useRevokeHostAuthToken()
  const reAdoptMutation = useReAdoptHost()

  const [phase, setPhase] = useState<DialogPhase>('idle')
  const [revokeExisting, setRevokeExisting] = useState(false)
  const [rotationResult, setRotationResult] = useState<RotateHostAuthTokenResponse | null>(null)
  const [reAdoptResult, setReAdoptResult] = useState<{
    reAdopted: boolean
    steps: string[]
    message: string
  } | null>(null)
  const [confirmingRevoke, setConfirmingRevoke] = useState(false)
  const [confirmingReAdopt, setConfirmingReAdopt] = useState(false)
  const [actionError, setActionError] = useState<string | null>(null)
  const [revokeMessage, setRevokeMessage] = useState<string | null>(null)

  const health = healthQuery.data

  /** Clears the one-time secret (and all transient flow state) before closing. */
  const handleClose = () => {
    setRotationResult(null)
    setReAdoptResult(null)
    setPhase('idle')
    setConfirmingRevoke(false)
    setConfirmingReAdopt(false)
    setActionError(null)
    onClose()
  }

  const handleRotate = () => {
    setActionError(null)
    rotateMutation.mutate(
      { hostId: host.hostId, revokeExisting },
      {
        onSuccess: (result) => {
          setRotationResult(result)
          setPhase('rotated')
        },
        onError: (err) => {
          setActionError(
            err instanceof Error ? err.message : 'Failed to rotate the host token.'
          )
        },
      }
    )
  }

  const handleRevoke = () => {
    setActionError(null)
    revokeMutation.mutate(host.hostId, {
      onSuccess: (result) => {
        setConfirmingRevoke(false)
        setActionError(null)
        // Surface the API message inline; the health query invalidation refreshes
        // the token rows underneath.
        setRotationResult(null)
        setPhase('idle')
        setRevokeMessage(result.message)
      },
      onError: (err) => {
        setActionError(
          err instanceof Error ? err.message : 'Failed to revoke the host token.'
        )
      },
    })
  }

  const handleReAdopt = () => {
    setActionError(null)
    reAdoptMutation.mutate(host.hostId, {
      onSuccess: (result) => {
        setReAdoptResult(result)
        setConfirmingReAdopt(false)
      },
      onError: (err) => {
        setActionError(
          err instanceof Error ? err.message : 'Failed to re-adopt the host.'
        )
      },
    })
  }

  return (
    <Dialog open onClose={handleClose} maxWidth="lg">
      <DialogHeader onClose={handleClose}>
        <div>
          <DialogTitle className="flex items-center gap-2">
            <KeyRound className="h-4 w-4 text-sky-400" />
            Agent Auth Token
          </DialogTitle>
          <DialogDescription>
            {host.friendlyName || host.hostname} ({host.hostname}) — WS/HTTP channel identity,
            token lifecycle, and remediation.
          </DialogDescription>
        </div>
      </DialogHeader>

      <DialogBody className="space-y-4">
        {healthQuery.isLoading && (
          <p className="text-xs text-zinc-500">Loading auth health...</p>
        )}
        {healthQuery.isError && (
          <div
            className="p-3 bg-rose-950/40 border border-rose-800/60 rounded-lg text-xs text-rose-300"
            data-testid="auth-health-error"
          >
            Failed to load auth health:{' '}
            {healthQuery.error instanceof Error ? healthQuery.error.message : 'network error'}
          </div>
        )}

        {health && (
          <>
            {health.authMismatchDetected && (
              <div
                className="p-3 bg-amber-950/30 border border-amber-800/60 rounded-lg text-xs text-amber-200 flex items-start gap-2"
                data-testid="auth-mismatch-banner"
              >
                <TriangleAlert className="h-3.5 w-3.5 mt-0.5 shrink-0" />
                <span>
                  Auth mismatch detected: the WebSocket and HTTP channels authenticated with
                  different identities (HTTP uploads are being rejected). Rotate the token or
                  re-adopt the host to repair it.
                </span>
              </div>
            )}
            {health.remediation && (
              <div
                className="p-3 bg-sky-950/60 border border-sky-800/80 rounded-lg text-xs text-sky-200"
                data-testid="auth-remediation"
              >
                {health.remediation}
              </div>
            )}

            <div className="p-3.5 bg-zinc-950/60 border border-zinc-800 rounded-xl divide-y divide-zinc-800/60">
              <DetailRow label="WS Auth Mode">
                {health.wsAuthMode ? (
                  <Badge variant="default" className="text-[10px] px-1.5 py-0 font-mono">
                    {health.wsAuthMode}
                  </Badge>
                ) : (
                  <span className="text-zinc-500">Unknown</span>
                )}
              </DetailRow>
              <DetailRow label="HTTP Auth Mode">
                {health.httpAuthMode ? (
                  <Badge
                    variant={
                      health.httpAuthMode === 'Rejected' ? 'destructive' : 'default'
                    }
                    className="text-[10px] px-1.5 py-0 font-mono"
                    data-testid="auth-http-mode"
                  >
                    {health.httpAuthMode}
                  </Badge>
                ) : (
                  <span className="text-zinc-500">Unknown</span>
                )}
              </DetailRow>
              <DetailRow label="Token Prefix">
                <span className="font-mono" data-testid="auth-token-prefix">
                  {health.tokenPrefix || '—'}
                </span>
              </DetailRow>
              <DetailRow label="Token Issued">
                <span data-testid="auth-token-issued">
                  {health.tokenIssuedAt
                    ? `${formatDateTime(health.tokenIssuedAt)} (${formatRelativeTime(health.tokenIssuedAt)})`
                    : 'Never'}
                </span>
              </DetailRow>
              {health.tokenRevokedAt && (
                <DetailRow label="Token Revoked">
                  {formatDateTime(health.tokenRevokedAt)}
                </DetailRow>
              )}
              <DetailRow label="Last HTTP Upload">
                <span className={uploadStatusColor(health.lastHttpUploadStatus)} data-testid="auth-last-upload">
                  {health.lastHttpUploadStatus !== null && health.lastHttpUploadStatus !== undefined
                    ? `HTTP ${health.lastHttpUploadStatus}`
                    : '—'}
                  {health.lastHttpUploadAt && (
                    <span className="text-zinc-500"> · {formatRelativeTime(health.lastHttpUploadAt)}</span>
                  )}
                </span>
              </DetailRow>
              {health.lastHttpUploadError && (
                <DetailRow label="Last Upload Error">
                  <span className="text-rose-300" data-testid="auth-last-upload-error">
                    {health.lastHttpUploadError}
                  </span>
                </DetailRow>
              )}
            </div>
          </>
        )}

        {actionError && (
          <div
            className="p-3 bg-rose-950/40 border border-rose-800/60 rounded-lg text-xs text-rose-300"
            data-testid="auth-action-error"
          >
            {actionError}
          </div>
        )}
        {revokeMessage && (
          <div
            className="p-3 bg-emerald-950/40 border border-emerald-800/60 rounded-lg text-xs text-emerald-300"
            data-testid="auth-revoke-message"
          >
            {revokeMessage}
          </div>
        )}

        {/* One-time rotation result */}
        {phase === 'rotated' && rotationResult && (
          <div
            className="p-3.5 bg-zinc-950/70 border border-sky-800/60 rounded-xl space-y-3"
            data-testid="rotation-result"
          >
            <div className="flex items-center gap-2">
              <ShieldAlert className="h-4 w-4 text-amber-400 shrink-0" />
              <h4 className="text-xs font-semibold uppercase tracking-wider text-amber-300">
                New token issued — copy the command now
              </h4>
            </div>
            <p className="text-[11px] text-zinc-400">
              Token prefix{' '}
              <span className="font-mono text-zinc-200" data-testid="rotated-token-prefix">
                {rotationResult.tokenPrefix}
              </span>{' '}
              issued {formatDateTime(rotationResult.issuedAt)}. The raw token is shown once and
              is never stored by ControlPlane — it is cleared when this dialog closes.
            </p>
            <CommandBlock
              label="Windows command"
              command={rotationResult.windowsCommand}
              testId="rotation-windows-command"
            />
            <CommandBlock
              label="Linux command"
              command={rotationResult.linuxCommand}
              testId="rotation-linux-command"
            />
          </div>
        )}

        {/* Re-adopt step-by-step result */}
        {reAdoptResult && (
          <div
            className="p-3.5 bg-zinc-950/70 border border-zinc-800 rounded-xl space-y-2"
            data-testid="readopt-result"
          >
            <h4 className="text-xs font-semibold uppercase tracking-wider text-zinc-300">
              Re-adoption {reAdoptResult.reAdopted ? 'succeeded' : 'failed'}
            </h4>
            <p className="text-[11px] text-zinc-400">{reAdoptResult.message}</p>
            <ol className="space-y-1 list-decimal list-inside" data-testid="readopt-steps">
              {reAdoptResult.steps.map((step, index) => (
                <li key={`${host.hostId}-readopt-step-${index}`} className="text-[11px] text-zinc-300">
                  {step}
                </li>
              ))}
            </ol>
          </div>
        )}
      </DialogBody>

      <DialogFooter className="flex-wrap">
        <RoleGate requiredRole="Admin" mode="hide">
          {phase === 'confirm-rotate' ? (
            <div className="flex flex-wrap items-center gap-2 mr-auto" data-testid="rotation-confirm-panel">
              <label className="flex items-center gap-2 text-xs text-zinc-300 cursor-pointer min-h-[44px]">
                <input
                  type="checkbox"
                  checked={revokeExisting}
                  onChange={(e) => setRevokeExisting(e.target.checked)}
                  className="h-4 w-4 accent-sky-500"
                  data-testid="rotation-revoke-existing"
                />
                Revoke previous token immediately
              </label>
              <Button
                variant="ghost"
                size="sm"
                className="min-h-[44px]"
                onClick={() => setPhase('idle')}
                data-testid="rotation-cancel"
              >
                Cancel
              </Button>
              <Button
                variant="primary"
                size="sm"
                className="min-h-[44px]"
                isLoading={rotateMutation.isPending}
                onClick={handleRotate}
                data-testid="rotation-confirm"
              >
                Confirm Rotation
              </Button>
            </div>
          ) : (
            <Button
              variant="primary"
              size="sm"
              className="min-h-[44px] gap-1.5"
              disabled={phase === 'rotated'}
              onClick={() => {
                setActionError(null)
                setRevokeMessage(null)
                setPhase('confirm-rotate')
              }}
              data-testid="rotate-token-button"
            >
              <KeyRound className="h-3.5 w-3.5" />
              {phase === 'rotated' ? 'Token Rotated' : 'Rotate Token'}
            </Button>
          )}

          <div className="flex items-center gap-2">
            {confirmingReAdopt ? (
              <>
                <Button
                  variant="ghost"
                  size="sm"
                  className="min-h-[44px]"
                  onClick={() => setConfirmingReAdopt(false)}
                  data-testid="readopt-cancel"
                >
                  Cancel
                </Button>
                <Button
                  variant="outline"
                  size="sm"
                  className="min-h-[44px] gap-1.5 border-sky-800/60 text-sky-300 hover:bg-sky-950/40"
                  isLoading={reAdoptMutation.isPending}
                  onClick={handleReAdopt}
                  data-testid="readopt-confirm"
                >
                  <RefreshCcw className="h-3.5 w-3.5" />
                  Confirm Re-adopt
                </Button>
              </>
            ) : (
              <Button
                variant="outline"
                size="sm"
                className="min-h-[44px] gap-1.5"
                onClick={() => {
                  setActionError(null)
                  setConfirmingReAdopt(true)
                }}
                title="Re-run host adoption to repair a stale or revoked agent identity"
                data-testid="readopt-button"
              >
                <RefreshCcw className="h-3.5 w-3.5" />
                Re-adopt Host Now
              </Button>
            )}

            {confirmingRevoke ? (
              <>
                <Button
                  variant="ghost"
                  size="sm"
                  className="min-h-[44px]"
                  onClick={() => setConfirmingRevoke(false)}
                  data-testid="revoke-cancel"
                >
                  Cancel
                </Button>
                <Button
                  variant="destructive"
                  size="sm"
                  className="min-h-[44px] gap-1.5"
                  isLoading={revokeMutation.isPending}
                  onClick={handleRevoke}
                  data-testid="revoke-confirm"
                >
                  <X className="h-3.5 w-3.5" />
                  Confirm Revoke
                </Button>
              </>
            ) : (
              <Button
                variant="outline"
                size="sm"
                className="min-h-[44px] gap-1.5 border-rose-800/60 text-rose-300 hover:bg-rose-950/40"
                onClick={() => {
                  setActionError(null)
                  setConfirmingRevoke(true)
                }}
                title="Revoke the current host token (the agent must re-adopt afterwards)"
                data-testid="revoke-token-button"
              >
                Revoke Token
              </Button>
            )}
          </div>
        </RoleGate>

        <Button variant="ghost" size="sm" className="min-h-[44px]" onClick={handleClose} data-testid="auth-dialog-close">
          Close
        </Button>
      </DialogFooter>
    </Dialog>
  )
}