import { useState, useRef, useEffect } from 'react'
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
import { enrollHostTokenViaAgent, fetchHostAuthHealth } from '../../api/hosts'
import type { HostAuthHealthDetailDto, RotateHostAuthTokenResponse } from '../../api/hosts'
import { Check, Copy, KeyRound, RefreshCcw, ShieldAlert, TriangleAlert, X } from 'lucide-react'

export interface HostAuthTarget {
  hostId: string
  hostname: string
  friendlyName?: string | null
  ipAddress?: string | null
  osFamily?: string | null
  agentInstalled?: boolean
}

export interface HostAuthRotationDialogProps {
  host: HostAuthTarget | HostSbomStatusDto
  onClose: () => void
}

type DialogPhase = 'idle' | 'confirm-rotate' | 'rotated' | 'confirm-enroll' | 'enrolling' | 'enrolled'

/** Shared input styling: >=44px touch targets, zinc-950 field on zinc-800 border. */
const FIELD_CLASS =
  'w-full min-h-[44px] px-3 py-2 text-sm bg-zinc-950 border border-zinc-800 rounded-lg text-zinc-100 placeholder-zinc-600 focus:outline-none focus:border-sky-500'
const FIELD_LABEL_CLASS = 'block text-xs font-medium text-zinc-300 mb-1.5'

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
  onCopied,
}: {
  label: string
  command: string
  testId: string
  onCopied?: () => void
}) {
  const [copied, setCopied] = useState(false)

  const handleCopy = () => {
    copyToClipboard(command)
    setCopied(true)
    onCopied?.()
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
 * True when the agent's LIVE session identity has advanced past the
 * pre-enrollment snapshot — proving an actual reconnect instead of a stale
 * snapshot that already read HostToken. The Go agent mints a fresh sessionId
 * per WebSocket session and ConnectedAt strictly increases on reconnect, so
 * either signal advancing is sufficient. Only compares when BOTH values are
 * known (a null snapshot can never prove a change).
 */
function sessionIdentityAdvanced(
  health: HostAuthHealthDetailDto,
  preSessionId: string | null,
  preConnectedAt: string | null
): boolean {
  const currentSessionId = health.agentSessionId ?? null
  if (currentSessionId !== null && preSessionId !== null && currentSessionId !== preSessionId) {
    return true
  }
  const currentConnectedAt = health.agentConnectedAt ?? null
  if (currentConnectedAt !== null && preConnectedAt !== null) {
    const currentMs = Date.parse(currentConnectedAt)
    const preMs = Date.parse(preConnectedAt)
    if (!Number.isNaN(currentMs) && !Number.isNaN(preMs) && currentMs > preMs) {
      return true
    }
  }
  return false
}

/**
 * Admin-only agent auth token lifecycle dialog: displays the WS/HTTP auth
 * modes, token prefix/issuance, and last upload diagnostics from
 * GET /api/v1/hosts/{hostId}/auth-health, then offers:
 *  - Token rotation (one-time confirmation + optional "revoke previous
 *    token"), revealing the ONE-TIME Windows/Linux installer commands;
 *  - "Re-adopt Host Now" (collect target host + SSH/WinRM credentials ->
 *    client-side validation -> POST re-adopt -> step-by-step result). The
 *    backend requires a reachable TargetHost and credentials, so the form
 *    validates both before dispatching;
 *  - Destructive "Revoke Token" with an explicit confirmation guard.
 * The raw token never persists past the dialog's lifetime: closing it clears
 * the rotation result and the entered re-adoption credentials from component
 * state.
 */
export function HostAuthRotationDialog({ host, onClose }: HostAuthRotationDialogProps) {
  const healthQuery = useHostAuthHealth(host.hostId)
  const rotateMutation = useRotateHostAuthToken()
  const revokeMutation = useRevokeHostAuthToken()
  const reAdoptMutation = useReAdoptHost()

  const [phase, setPhase] = useState<DialogPhase>('idle')
  // Default TRUE: rotation revokes the previous token immediately (zero-downtime
  // retention is opt-in via the checkbox; see IssueHostTokenAsync semantics).
  const [revokeExisting, setRevokeExisting] = useState(true)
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

  // "Migrate via Agent" flow state (phase covers idle/enrolling/enrolled;
  // enrollError surfaces failures in a dedicated banner — review #6).
  const [acknowledgeLegacyWsRisk, setAcknowledgeLegacyWsRisk] = useState(false)
  const [enrollError, setEnrollError] = useState<string | null>(null)
  // Post-enrollment verification polling handle. Always cleared on close,
  // unmount, and host switch so background refetches never leak intervals.
  const enrollPollRef = useRef<ReturnType<typeof setInterval> | null>(null)
  // Aborts the in-flight auth-health poll request on close/unmount/host
  // switch, and prevents overlapping poll ticks on slow networks.
  const enrollAbortRef = useRef<AbortController | null>(null)
  const enrollPollInFlightRef = useRef(false)

  // Uncopied-secret close guard
  const [hasCopiedRotationSecret, setHasCopiedRotationSecret] = useState(false)
  const [confirmingClose, setConfirmingClose] = useState(false)

  // Scroll-to-top ref for mobile
  const dialogBodyRef = useRef<HTMLDivElement>(null)

  // Re-adopt credentials form (the backend AdoptNodeRequest requires a
  // reachable target host + SSH credentials; prefill from ipAddress when available).
  const [reAdoptTarget, setReAdoptTarget] = useState('')
  const [reAdoptPort, setReAdoptPort] = useState('22')
  const [reAdoptUsername, setReAdoptUsername] = useState('root')
  const [reAdoptPassword, setReAdoptPassword] = useState('')
  const [reAdoptPrivateKey, setReAdoptPrivateKey] = useState('')
  const [reAdoptHubUrl, setReAdoptHubUrl] = useState('')
  const [reAdoptInsecure, setReAdoptInsecure] = useState(false)
  const [reAdoptValidationErrors, setReAdoptValidationErrors] = useState<string[]>([])

  const health = healthQuery.data

  // Mirror of the backend's legacy-GUID precondition (AgentAuthEndpoints.cs):
  // acknowledgeLegacyWsRisk is REQUIRED for HostGuidLegacy hosts AND for hosts
  // whose WS auth mode is unknown/unrecorded (the backend treats a null mode
  // with no token hash as legacy). Gating the checkbox on 'HostGuidLegacy'
  // alone permanently 400-ed unknown-state hosts (review #5). This condition
  // is a deliberate SUPERSET of the backend's: over-acknowledging is always
  // accepted, under-acknowledging 400s.
  const requiresLegacyRiskAck =
    health?.wsAuthMode === 'HostGuidLegacy' || health?.wsAuthMode == null

  // Prefill the re-adopt target ONCE per host (review #4): keyed on
  // host.hostId via a ref — never on reAdoptTarget — so (a) clearing the
  // Target Host input no longer snaps back to health.ipAddress and (b)
  // switching hosts re-prefills from the new host's ipAddress.
  const reAdoptPrefillHostRef = useRef<string | null>(null)
  useEffect(() => {
    if (reAdoptPrefillHostRef.current === host.hostId) return
    if (!health || health.hostId !== host.hostId) return // wait for this host's health
    reAdoptPrefillHostRef.current = host.hostId
    setReAdoptTarget(health.ipAddress ?? '')
  }, [host.hostId, health])

  // Guards for async continuations: the dialog can unmount or be re-keyed to
  // another host while a request is in flight (review note: handleEnrollViaAgent
  // had no mounted/hostId guard after its await and could poll a stale host).
  const mountedRef = useRef(true)
  const currentHostIdRef = useRef(host.hostId)
  useEffect(() => {
    currentHostIdRef.current = host.hostId
  }, [host.hostId])
  useEffect(() => {
    mountedRef.current = true
    return () => {
      mountedRef.current = false
    }
  }, [])

  /** Scrolls the dialog body to the top (jsdom in tests lacks Element.scrollTo). */
  const scrollTopDialogBody = () => {
    const body = dialogBodyRef.current
    if (typeof body?.scrollTo === 'function') {
      body.scrollTo({ top: 0, behavior: 'smooth' })
    }
  }

  // Auto-scroll to top when entering a new phase
  useEffect(() => {
    if (phase === 'rotated' || phase === 'enrolled' || phase === 'enrolling' || confirmingReAdopt) {
      scrollTopDialogBody()
    }
  }, [phase, confirmingReAdopt])

  /** Stops the enroll-verification polling interval, aborts any in-flight
   *  poll request, and resets the overlap guard. */
  const stopEnrollPolling = () => {
    if (enrollPollRef.current !== null) {
      clearInterval(enrollPollRef.current)
      enrollPollRef.current = null
    }
    enrollAbortRef.current?.abort()
    enrollAbortRef.current = null
    enrollPollInFlightRef.current = false
  }

  // Clear enrollment polling on unmount AND when the dialog is re-keyed to a
  // different host (review #6: leaked intervals kept polling the old host).
  // Refs only — safe to inline without re-creating on every render.
  useEffect(() => {
    return () => {
      if (enrollPollRef.current !== null) {
        clearInterval(enrollPollRef.current)
        enrollPollRef.current = null
      }
      enrollAbortRef.current?.abort()
      enrollAbortRef.current = null
      enrollPollInFlightRef.current = false
    }
  }, [host.hostId])

  /** Resets every re-adopt form field (including entered credentials). */
  const resetReAdoptForm = () => {
    setReAdoptTarget('')
    setReAdoptPort('22')
    setReAdoptUsername('root')
    setReAdoptPassword('')
    setReAdoptPrivateKey('')
    setReAdoptHubUrl('')
    setReAdoptInsecure(false)
    setReAdoptValidationErrors([])
  }

  // Host switch (the dialog can stay mounted while the operator moves between
  // hosts — review note: phase/enrollError/confirmingClose were never reset):
  // wipe every transient flow state so nothing from the previous host leaks
  // into the new one, and let the prefill effect run again for the new host.
  useEffect(() => {
    setPhase('idle')
    setRotationResult(null)
    setReAdoptResult(null)
    setConfirmingRevoke(false)
    setConfirmingReAdopt(false)
    setConfirmingClose(false)
    setActionError(null)
    setEnrollError(null)
    setRevokeMessage(null)
    setAcknowledgeLegacyWsRisk(false)
    setHasCopiedRotationSecret(false)
    resetReAdoptForm()
    reAdoptPrefillHostRef.current = null
  }, [host.hostId])

  /** Clears the one-time secret, entered credentials, and transient state before closing. */
  const performClose = () => {
    stopEnrollPolling()
    setRotationResult(null)
    setReAdoptResult(null)
    setPhase('idle')
    setConfirmingRevoke(false)
    setConfirmingReAdopt(false)
    setConfirmingClose(false)
    setActionError(null)
    setEnrollError(null)
    setAcknowledgeLegacyWsRisk(false)
    setHasCopiedRotationSecret(false)
    resetReAdoptForm()
    onClose()
  }

  /** Close with the uncopied-secret guard: warn once before discarding. */
  const handleClose = () => {
    if (phase === 'rotated' && !hasCopiedRotationSecret) {
      setConfirmingClose(true)
      return
    }
    performClose()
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

  const handleEnrollViaAgent = async () => {
    setActionError(null)
    setEnrollError(null)
    setPhase('enrolling')

    // Capture the host this request targets: the dialog can be unmounted or
    // re-keyed to another host while the POST is in flight (review note).
    const requestHostId = host.hostId

    // Snapshot the pre-enrollment connection identity BEFORE dispatching:
    // re-migrating a host that is ALREADY on HostToken must not report success
    // from the unchanged wsAuthMode alone — verification additionally requires
    // the agent's live session identity (sessionId / connectedAt) to advance,
    // proving it actually restarted and reconnected with the staged token.
    const preEnrollWsAuthMode = health?.wsAuthMode ?? null
    const preEnrollConnectedAt = health?.agentConnectedAt ?? null
    const preEnrollSessionId = health?.agentSessionId ?? null

    try {
      // enrollHostTokenViaAgent goes through apiClient, so the request carries
      // the Authorization Bearer / X-ControlPlane-Key headers (review #6: a
      // raw fetch() here would 401 against a protected deployment).
      await enrollHostTokenViaAgent(requestHostId, {
        revokeExisting: false, // Keep previous token during transition
        acknowledgeLegacyWsRisk,
      })

      // Stale-continuation guard: never start polling for a host the dialog
      // no longer represents (unmounted or switched mid-request).
      if (!mountedRef.current || currentHostIdRef.current !== requestHostId) {
        return
      }

      // Verify out-of-band: poll auth-health (also via apiClient) with a
      // bounded deadline until the agent reconnects with the HostToken
      // credential. The interval handle lives in a ref and is cleared on
      // close/unmount/host-switch (review #6: no leaked intervals); each tick
      // carries an AbortSignal and skips overlapping requests on slow networks.
      const maxAttempts = 22 // 2s interval => ~44s bounded deadline
      let attempts = 0
      stopEnrollPolling()
      enrollPollRef.current = setInterval(async () => {
        attempts++
        if (attempts >= maxAttempts) {
          stopEnrollPolling()
          if (!mountedRef.current || currentHostIdRef.current !== requestHostId) return
          setPhase('idle')
          setEnrollError(
            'Agent did not reconnect within 45 seconds. Check agent logs or use manual rotation.'
          )
          return
        }

        // Overlap guard: never stack a second health request while the
        // previous tick's is still in flight.
        if (enrollPollInFlightRef.current) return

        const controller = new AbortController()
        enrollAbortRef.current = controller
        enrollPollInFlightRef.current = true
        try {
          const healthDetail = await fetchHostAuthHealth(requestHostId, controller.signal)
          if (!mountedRef.current || currentHostIdRef.current !== requestHostId) return

          const modeConverged = healthDetail.wsAuthMode === 'HostToken'
          const sessionAdvanced =
            preEnrollWsAuthMode !== 'HostToken' ||
            sessionIdentityAdvanced(healthDetail, preEnrollSessionId, preEnrollConnectedAt)

          if (modeConverged && sessionAdvanced) {
            stopEnrollPolling()
            if (!mountedRef.current || currentHostIdRef.current !== requestHostId) return
            setPhase('enrolled')
            // Refresh the health query so the banner/token rows update.
            void healthQuery.refetch()
          }
        } catch (err) {
          // Aborts from stopEnrollPolling/unmount/host-switch end the loop
          // cleanly; other transient polling errors are ignored and the next
          // tick retries until the bounded deadline expires.
          if (err instanceof DOMException && err.name === 'AbortError') return
        } finally {
          enrollPollInFlightRef.current = false
        }
      }, 2000)
    } catch (err) {
      stopEnrollPolling()
      if (!mountedRef.current || currentHostIdRef.current !== requestHostId) {
        return
      }
      setPhase('idle')
      setEnrollError(
        err instanceof Error ? err.message : 'Failed to enroll token via agent'
      )
    }
  }

  const handleReAdopt = () => {
    setActionError(null)

    // Client-side validation mirroring the backend contract: a reachable
    // TargetHost plus at least one credential are required, otherwise the
    // API answers 400 ("Re-adoption requires a reachable TargetHost ...").
    const errors: string[] = []
    const target = reAdoptTarget.trim()
    const password = reAdoptPassword
    const privateKey = reAdoptPrivateKey.trim()
    if (!target) {
      errors.push('Target Host (IP or hostname) is required.')
    }
    if (!password && !privateKey) {
      errors.push('Provide a Password or a Private Key — at least one credential is required.')
    }
    if (errors.length > 0) {
      setReAdoptValidationErrors(errors)
      return
    }
    setReAdoptValidationErrors([])

    const parsedPort = Number.parseInt(reAdoptPort, 10)
    reAdoptMutation.mutate(
      {
        hostId: host.hostId,
        request: {
          hostId: host.hostId,
          hostname: host.friendlyName || host.hostname,
          targetHost: target,
          port: Number.isFinite(parsedPort) && parsedPort > 0 ? parsedPort : 22,
          username: reAdoptUsername.trim() || 'root',
          password: password || null,
          privateKey: privateKey || null,
          hubUrl: reAdoptHubUrl.trim() || null,
          insecure: reAdoptInsecure,
        },
      },
      {
        onSuccess: (result) => {
          setReAdoptResult(result)
          setConfirmingReAdopt(false)
          // Wipe the entered credentials as soon as the run is dispatched.
          setReAdoptPassword('')
          setReAdoptPrivateKey('')
        },
        onError: (err) => {
          setActionError(
            err instanceof Error ? err.message : 'Failed to re-adopt the host.'
          )
        },
      }
    )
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

      <DialogBody className="space-y-4" ref={dialogBodyRef}>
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

        {/* Migrate-via-Agent status banners (review #6: the enrolling /
            enrolled / failed states were previously rendered nowhere). */}
        {phase === 'enrolling' && (
          <div
            className="p-3.5 bg-sky-950/40 border border-sky-800/60 rounded-xl"
            data-testid="enroll-status-panel"
            role="status"
          >
            <div className="flex items-center gap-2 text-sm text-sky-200">
              <RefreshCcw className="h-4 w-4 animate-spin shrink-0" />
              Token staged on the agent — waiting for it to restart and reconnect
              with the new credential…
            </div>
            <p className="mt-1.5 text-xs text-sky-300/80">
              This usually completes within 30 seconds. The dialog verifies
              automatically and the previous token stays valid until then.
            </p>
          </div>
        )}
        {phase === 'enrolled' && (
          <div
            className="p-3.5 bg-emerald-950/40 border border-emerald-800/60 rounded-xl"
            data-testid="enroll-success-panel"
            role="status"
          >
            <div className="flex items-center gap-2 text-sm text-emerald-200">
              <Check className="h-4 w-4 shrink-0" />
              Agent reconnected with its per-host token. Migration complete.
            </div>
          </div>
        )}
        {enrollError && (
          <div
            className="p-3.5 bg-rose-950/40 border border-rose-800/60 rounded-xl"
            data-testid="enroll-error-panel"
            role="alert"
          >
            <div className="flex items-start gap-2 text-sm text-rose-200">
              <TriangleAlert className="h-4 w-4 mt-0.5 shrink-0" />
              <span>{enrollError}</span>
            </div>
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
              onCopied={() => setHasCopiedRotationSecret(true)}
            />
            <CommandBlock
              label="Linux command"
              command={rotationResult.linuxCommand}
              testId="rotation-linux-command"
              onCopied={() => setHasCopiedRotationSecret(true)}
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

        {/* Re-adopt credentials form (AdoptNodeRequest body) */}
        {confirmingReAdopt && (
          <div
            className="p-3.5 bg-zinc-950/60 border border-zinc-800 rounded-xl space-y-3"
            data-testid="readopt-form"
          >
            <div>
              <h4 className="text-xs font-semibold uppercase tracking-wider text-zinc-300">
                Re-adoption target &amp; credentials
              </h4>
              <p className="text-[11px] text-zinc-500 mt-0.5">
                ControlPlane SSHes/WinRMs into this host to inject a freshly minted
                per-host token. Credentials are sent once and never stored.
              </p>
            </div>

            {reAdoptValidationErrors.length > 0 && (
              <div
                className="p-2.5 bg-rose-950/40 border border-rose-800/60 rounded-lg text-[11px] text-rose-300 space-y-0.5"
                data-testid="readopt-validation-error"
                role="alert"
              >
                {reAdoptValidationErrors.map((message) => (
                  <p key={message}>{message}</p>
                ))}
              </div>
            )}

            <div className="grid gap-3 md:grid-cols-3">
              <div className="md:col-span-1">
                <label htmlFor="readopt-target-host" className={FIELD_LABEL_CLASS}>
                  Target Host (IP or hostname) <span className="text-rose-400">*</span>
                </label>
                <input
                  id="readopt-target-host"
                  type="text"
                  value={reAdoptTarget}
                  onChange={(e) => setReAdoptTarget(e.target.value)}
                  placeholder="192.168.1.50"
                  autoComplete="off"
                  className={`${FIELD_CLASS} font-mono`}
                  data-testid="readopt-target-host"
                />
              </div>
              <div>
                <label htmlFor="readopt-port" className={FIELD_LABEL_CLASS}>
                  Port
                </label>
                <input
                  id="readopt-port"
                  type="number"
                  min={1}
                  value={reAdoptPort}
                  onChange={(e) => setReAdoptPort(e.target.value)}
                  className={FIELD_CLASS}
                  data-testid="readopt-port"
                />
              </div>
              <div>
                <label htmlFor="readopt-username" className={FIELD_LABEL_CLASS}>
                  Username
                </label>
                <input
                  id="readopt-username"
                  type="text"
                  value={reAdoptUsername}
                  onChange={(e) => setReAdoptUsername(e.target.value)}
                  placeholder="root"
                  autoComplete="off"
                  className={FIELD_CLASS}
                  data-testid="readopt-username"
                />
              </div>
            </div>

            <div className="grid gap-3 md:grid-cols-2">
              <div>
                <label htmlFor="readopt-password" className={FIELD_LABEL_CLASS}>
                  Password{' '}
                  <span className="text-zinc-500 font-normal">(password or private key required)</span>
                </label>
                <input
                  id="readopt-password"
                  type="password"
                  value={reAdoptPassword}
                  onChange={(e) => setReAdoptPassword(e.target.value)}
                  placeholder="••••••••"
                  autoComplete="new-password"
                  className={FIELD_CLASS}
                  data-testid="readopt-password"
                />
              </div>
              <div>
                <label htmlFor="readopt-private-key" className={FIELD_LABEL_CLASS}>
                  Private Key PEM{' '}
                  <span className="text-zinc-500 font-normal">(optional if password set)</span>
                </label>
                <textarea
                  id="readopt-private-key"
                  rows={2}
                  value={reAdoptPrivateKey}
                  onChange={(e) => setReAdoptPrivateKey(e.target.value)}
                  placeholder="-----BEGIN OPENSSH PRIVATE KEY-----"
                  autoComplete="off"
                  className="w-full px-3 py-2 text-xs font-mono bg-zinc-950 border border-zinc-800 rounded-lg text-zinc-100 placeholder-zinc-600 focus:outline-none focus:border-sky-500 resize-none"
                  data-testid="readopt-private-key"
                />
              </div>
            </div>

            <div>
              <label htmlFor="readopt-hub-url" className={FIELD_LABEL_CLASS}>
                Hub URL{' '}
                <span className="text-zinc-500 font-normal">(optional — agent --hub-url)</span>
              </label>
              <input
                id="readopt-hub-url"
                type="text"
                value={reAdoptHubUrl}
                onChange={(e) => setReAdoptHubUrl(e.target.value)}
                placeholder="wss://controlplane.example.com/agent-hub"
                autoComplete="off"
                className={`${FIELD_CLASS} font-mono text-xs`}
                data-testid="readopt-hub-url"
              />
            </div>

            <label className="flex items-center gap-2 text-xs text-zinc-300 cursor-pointer min-h-[44px]">
              <input
                type="checkbox"
                checked={reAdoptInsecure}
                onChange={(e) => setReAdoptInsecure(e.target.checked)}
                className="h-4 w-4 accent-sky-500"
                data-testid="readopt-insecure"
              />
              Insecure (self-signed certs)
            </label>
          </div>
        )}
      </DialogBody>

      <DialogFooter className="flex flex-col sm:flex-row gap-2 sm:gap-0 sm:flex-wrap">
        <RoleGate requiredRole="Admin" mode="hide">
          {/* Migrate via Agent - Primary action when agent supports remote enrollment */}
          {health?.supportsRemoteEnroll && phase === 'idle' && (
            <Button
              variant="primary"
              size="sm"
              className="min-h-[44px] gap-1.5 w-full sm:w-auto"
              onClick={() => {
                setActionError(null)
                setRevokeMessage(null)
                setPhase('confirm-enroll')
              }}
              data-testid="migrate-via-agent-button"
            >
              <KeyRound className="h-3.5 w-3.5" />
              Migrate via Agent
            </Button>
          )}

          {/* Legacy GUID risk acknowledgment for enroll flow */}
          {phase === 'confirm-enroll' && (
            <div className="flex flex-col sm:flex-row items-start sm:items-center gap-2 mr-auto" data-testid="enroll-confirm-panel">
              <div className="flex-1">
                {/* Shown for BOTH legacy-GUID and unknown auth-state hosts —
                    the backend requires the acknowledgement in either case
                    (review #5). */}
                {requiresLegacyRiskAck && (
                  <label className="flex items-start gap-2 text-xs text-amber-300 cursor-pointer min-h-[44px]">
                    <input
                      type="checkbox"
                      checked={acknowledgeLegacyWsRisk}
                      onChange={(e) => setAcknowledgeLegacyWsRisk(e.target.checked)}
                      className="h-4 w-4 accent-amber-500 mt-0.5"
                      data-testid="enroll-acknowledge-risk"
                    />
                    <span>
                      I understand this host's WebSocket auth is legacy GUID or not yet recorded,
                      and I want to enroll a per-host token remotely (raw token will be sent over
                      this session).
                    </span>
                  </label>
                )}
              </div>
              <Button
                variant="ghost"
                size="sm"
                className="min-h-[44px] w-full sm:w-auto"
                onClick={() => setPhase('idle')}
                data-testid="enroll-cancel"
              >
                Cancel
              </Button>
              <Button
                variant="primary"
                size="sm"
                className="min-h-[44px] w-full sm:w-auto"
                disabled={requiresLegacyRiskAck && !acknowledgeLegacyWsRisk}
                onClick={handleEnrollViaAgent}
                data-testid="enroll-confirm"
              >
                Confirm Remote Enroll
              </Button>
            </div>
          )}

          {/* Rotation confirm panel */}
          {phase === 'confirm-rotate' ? (
            <div className="flex flex-col sm:flex-row flex-wrap items-start sm:items-center gap-2 mr-auto" data-testid="rotation-confirm-panel">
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
              <div className="flex gap-2 w-full sm:w-auto">
                <Button
                  variant="ghost"
                  size="sm"
                  className="min-h-[44px] flex-1 sm:flex-none"
                  onClick={() => setPhase('idle')}
                  data-testid="rotation-cancel"
                >
                  Cancel
                </Button>
                <Button
                  variant="primary"
                  size="sm"
                  className="min-h-[44px] flex-1 sm:flex-none"
                  isLoading={rotateMutation.isPending}
                  onClick={handleRotate}
                  data-testid="rotation-confirm"
                >
                  Confirm Rotation
                </Button>
              </div>
            </div>
          ) : (
            // Manual rotation stays available EVEN when remote enrollment is
            // supported (review #6): the multi-replica conflict and ACK-timeout
            // errors explicitly direct operators to manual rotation, so hiding
            // this button behind "Migrate via Agent" trapped them without a
            // documented fallback. It is DEMOTED to outline whenever
            // "Migrate via Agent" is offered so exactly one primary action is
            // visible in the idle footer.
            phase === 'idle' && (
              <Button
                variant={health?.supportsRemoteEnroll ? 'outline' : 'primary'}
                size="sm"
                className="min-h-[44px] gap-1.5 w-full sm:w-auto"
                onClick={() => {
                  setActionError(null)
                  setRevokeMessage(null)
                  setPhase('confirm-rotate')
                }}
                data-testid="rotate-token-button"
              >
                <KeyRound className="h-3.5 w-3.5" />
                Rotate Token
              </Button>
            )
          )}

          <div className="flex items-center gap-2">
            {confirmingReAdopt ? (
              <>
                <Button
                  variant="ghost"
                  size="sm"
                  className="min-h-[44px]"
                  onClick={() => {
                    setConfirmingReAdopt(false)
                    setReAdoptValidationErrors([])
                  }}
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
                  setReAdoptValidationErrors([])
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

        {/* Uncopied-secret close guard */}
        {confirmingClose && (
          <div
            className="flex w-full items-center justify-between gap-2 p-2 bg-amber-950/40 border border-amber-800/60 rounded-lg"
            data-testid="close-confirm-bar"
          >
            <span className="text-[11px] text-amber-200">
              You haven't copied the token yet — it won't be shown again. Close anyway?
            </span>
            <div className="flex items-center gap-2 shrink-0">
              <Button
                variant="ghost"
                size="sm"
                className="min-h-[36px]"
                onClick={() => setConfirmingClose(false)}
                data-testid="close-stay"
              >
                Stay
              </Button>
              <Button
                variant="destructive"
                size="sm"
                className="min-h-[36px]"
                // performClose (not handleClose): the guard state setter above
                // wouldn't be visible in handleClose's closure within the same
                // tick, which would re-trigger the confirmation instead.
                onClick={performClose}
                data-testid="close-discard"
              >
                Close &amp; Discard
              </Button>
            </div>
          </div>
        )}
      </DialogFooter>
    </Dialog>
  )
}