import { act, render, screen, fireEvent, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AuthContext } from '../auth/AuthContext'
import type { AuthState } from '../auth/AuthTypes'
import { HostAuthRotationDialog } from './HostAuthRotationDialog'
import * as hostsApi from '../../api/hosts'
import type { HostSbomStatusDto } from '../../api/security'

vi.mock('../../api/hosts', async () => {
  const actual = await vi.importActual<typeof import('../../api/hosts')>('../../api/hosts')
  return {
    ...actual,
    fetchHostAuthHealth: vi.fn(),
    rotateHostAuthToken: vi.fn(),
    revokeHostAuthToken: vi.fn(),
    reAdoptHost: vi.fn(),
    enrollHostTokenViaAgent: vi.fn(),
  }
})

function createMockAuth(roles: AuthState['roles'] = ['Admin']): AuthState {
  return {
    authMode: 'oidc',
    isAuthenticated: true,
    isLoading: false,
    isBypass: true,
    user: {
      id: 'user-1',
      name: 'Test Admin',
      email: 'admin@example.com',
      roles,
    },
    token: 'jwt-token',
    roles,
    activeRole: roles[0] ?? 'Viewer',
    login: vi.fn(),
    logout: vi.fn(),
    hasRole: (role) => roles.includes(role) || roles.includes('Admin'),
    isAdmin: roles.includes('Admin'),
    isOperator: roles.includes('Admin') || roles.includes('Operator'),
    isViewer: true,
  }
}

function renderDialog(
  roles: AuthState['roles'] = ['Admin'],
  onClose = vi.fn(),
  host: HostSbomStatusDto = HOST
) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  })
  const tree = (h: HostSbomStatusDto) => (
    <QueryClientProvider client={queryClient}>
      <AuthContext.Provider value={createMockAuth(roles)}>
        <HostAuthRotationDialog host={h} onClose={onClose} />
      </AuthContext.Provider>
    </QueryClientProvider>
  )
  const result = render(tree(host))
  return {
    ...result,
    onClose,
    /** Re-keys the dialog to another host WITHOUT unmounting (simulates the
     *  parent swapping authDialogHost in place). */
    rerenderWithHost: (h: HostSbomStatusDto) => result.rerender(tree(h)),
  }
}

const HOST: HostSbomStatusDto = {
  hostId: 'host-1',
  hostname: 'kube-host-01',
  friendlyName: 'kube-host-01',
  sbomScanEnabled: true,
  syftVersion: '1.58.0',
  hasSbom: false,
  packageCount: 0,
  compressedBytes: 0,
  uncompressedBytes: 0,
  uploadedAt: null,
  lastScannedAt: null,
  sha256: null,
  authMismatchDetected: true,
  wsAuthMode: 'HostToken',
  httpAuthMode: 'Rejected',
  lastHttpUploadStatus: 401,
}

const HEALTH: hostsApi.HostAuthHealthDetailDto = {
  hostId: 'host-1',
  hostname: 'kube-host-01',
  friendlyName: 'kube-host-01',
  wsAuthMode: 'HostToken',
  httpAuthMode: 'Rejected',
  authMismatchDetected: true,
  tokenPrefix: 'cp_ht_abc123',
  tokenIssuedAt: new Date(Date.now() - 86400_000).toISOString(),
  tokenRevokedAt: null,
  lastHttpUploadStatus: 401,
  lastHttpUploadAt: new Date(Date.now() - 3600_000).toISOString(),
  lastHttpUploadError: 'HTTP 401: agent token rejected',
  defenderTempExclusionStatus: 'NotApplicable',
  remediation: 'Rotate the agent token, then re-adopt the host.',
}

// A legacy-GUID host whose agent is online and advertises "enroll_token":
// gates the "Migrate via Agent" action (review #5/#6 wiring).
const HEALTH_REMOTE_LEGACY: hostsApi.HostAuthHealthDetailDto = {
  ...HEALTH,
  wsAuthMode: 'HostGuidLegacy',
  agentOnline: true,
  supportsRemoteEnroll: true,
  ipAddress: '10.0.0.55',
  osFamily: 'linux_ubuntu',
  agentVersion: '1.4.0',
}

const ENROLL_STAGED = {
  enrolled: true,
  staged: true,
  tokenPrefix: 'cpat_newprefix',
  issuedAt: new Date().toISOString(),
  previousTokenRetained: true,
  message: 'Token staged on agent.',
}

const ROTATION = {
  token: 'one-time-secret-token-xyz',
  tokenPrefix: 'cp_ht_new456',
  issuedAt: new Date().toISOString(),
  windowsCommand: 'controlplane-agent.exe install --token one-time-secret-token-xyz',
  linuxCommand: 'sudo controlplane-agent install --token one-time-secret-token-xyz',
}

describe('HostAuthRotationDialog', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue(HEALTH)
    vi.mocked(hostsApi.rotateHostAuthToken).mockResolvedValue(ROTATION)
    vi.mocked(hostsApi.revokeHostAuthToken).mockResolvedValue({
      revoked: true,
      message: 'Token revoked.',
    })
    vi.mocked(hostsApi.reAdoptHost).mockResolvedValue({
      hostId: 'host-1',
      reAdopted: true,
      steps: ['Verified host identity', 'Reissued agent token', 'Agent reconnect pending'],
      message: 'Host re-adopted.',
    })
    vi.mocked(hostsApi.enrollHostTokenViaAgent).mockResolvedValue(ENROLL_STAGED)
  })

  it('loads and displays the auth health snapshot with the mismatch banner', async () => {
    renderDialog()

    await waitFor(() => expect(hostsApi.fetchHostAuthHealth).toHaveBeenCalledWith('host-1'))

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByTestId('auth-mismatch-banner')).toBeInTheDocument()
    expect(within(dialog).getByTestId('auth-remediation')).toHaveTextContent(
      'Rotate the agent token, then re-adopt the host.'
    )
    expect(within(dialog).getByTestId('auth-token-prefix')).toHaveTextContent('cp_ht_abc123')
    expect(within(dialog).getByTestId('auth-last-upload')).toHaveTextContent('HTTP 401')
    expect(within(dialog).getByTestId('auth-last-upload-error')).toHaveTextContent(
      'agent token rejected'
    )
    expect(within(dialog).getByTestId('auth-http-mode')).toHaveTextContent('Rejected')
  })

  it('rotates the token with the revoke-previous option and shows the one-time commands', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText },
      configurable: true,
    })

    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    // Open the one-time rotation confirmation.
    fireEvent.click(screen.getByTestId('rotate-token-button'))
    const confirmPanel = await screen.findByTestId('rotation-confirm-panel')

    // Revoke-previous defaults to CHECKED (safe default); confirm directly.
    expect(within(confirmPanel).getByTestId('rotation-revoke-existing')).toBeChecked()
    fireEvent.click(within(confirmPanel).getByTestId('rotation-confirm'))

    await waitFor(() =>
      expect(hostsApi.rotateHostAuthToken).toHaveBeenCalledWith('host-1', true)
    )

    // The ONE-TIME result panel renders with the prefix + both commands.
    const result = await screen.findByTestId('rotation-result')
    expect(within(result).getByTestId('rotated-token-prefix')).toHaveTextContent('cp_ht_new456')
    expect(within(result).getByTestId('rotation-windows-command')).toHaveTextContent(
      ROTATION.windowsCommand
    )
    expect(within(result).getByTestId('rotation-linux-command')).toHaveTextContent(
      ROTATION.linuxCommand
    )
    expect(result).toHaveTextContent(/shown once/i)

    // Copy affordance writes the Windows command to the clipboard.
    fireEvent.click(within(result).getByRole('button', { name: /Copy Windows command/i }))
    await waitFor(() => expect(writeText).toHaveBeenCalledWith(ROTATION.windowsCommand))
  })

  it('clears the raw token from state when the dialog closes', async () => {
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    fireEvent.click(screen.getByTestId('rotate-token-button'))
    const confirmPanel = await screen.findByTestId('rotation-confirm-panel')
    fireEvent.click(within(confirmPanel).getByTestId('rotation-confirm'))
    await screen.findByTestId('rotation-result')

    // Closing without copying the secret first triggers the uncopied-secret
    // guard; confirming "Close & Discard" clears the one-time secret (the
    // component stays mounted in this test; production unmounts via parent).
    fireEvent.click(screen.getByTestId('auth-dialog-close'))
    const discardBar = await screen.findByTestId('close-confirm-bar')
    fireEvent.click(within(discardBar).getByTestId('close-discard'))
    await waitFor(() =>
      expect(screen.queryByTestId('rotation-result')).not.toBeInTheDocument()
    )
    expect(screen.queryByText(ROTATION.token)).not.toBeInTheDocument()
    expect(screen.queryByText(ROTATION.windowsCommand)).not.toBeInTheDocument()
  })

  it('re-adopts the host with the collected target + credentials body and shows the step-by-step result', async () => {
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    // Open the re-adopt confirmation form.
    fireEvent.click(screen.getByTestId('readopt-button'))
    const form = await screen.findByTestId('readopt-form')

    // Port and username are prefilled with the backend defaults.
    expect(within(form).getByTestId('readopt-port')).toHaveValue(22)
    expect(within(form).getByTestId('readopt-username')).toHaveValue('root')

    fireEvent.change(within(form).getByTestId('readopt-target-host'), {
      target: { value: '10.0.0.55' },
    })
    fireEvent.change(within(form).getByTestId('readopt-password'), {
      target: { value: 's3cr3t-pass' },
    })

    fireEvent.click(screen.getByTestId('readopt-confirm'))

    await waitFor(() =>
      expect(hostsApi.reAdoptHost).toHaveBeenCalledWith(
        'host-1',
        expect.objectContaining({
          targetHost: '10.0.0.55',
          port: 22,
          username: 'root',
          password: 's3cr3t-pass',
          privateKey: null,
          insecure: false,
        })
      )
    )

    const result = await screen.findByTestId('readopt-result')
    expect(result).toHaveTextContent('Host re-adopted.')
    const steps = within(result).getByTestId('readopt-steps')
    expect(within(steps).getAllByRole('listitem')).toHaveLength(3)
    expect(steps).toHaveTextContent('Reissued agent token')
  })

  it('blocks re-adopt submission without a target host or credential (client-side validation)', async () => {
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    fireEvent.click(screen.getByTestId('readopt-button'))
    const form = await screen.findByTestId('readopt-form')

    // Submit with everything empty — both required fields must be flagged.
    fireEvent.click(screen.getByTestId('readopt-confirm'))
    expect(hostsApi.reAdoptHost).not.toHaveBeenCalled()
    const validation = await screen.findByTestId('readopt-validation-error')
    expect(validation).toHaveTextContent(/Target Host/i)
    expect(validation).toHaveTextContent(/Password or a Private Key/i)
    // The form stays open so the operator can correct it.
    expect(screen.getByTestId('readopt-form')).toBeInTheDocument()

    // Target host supplied, but no credential — still blocked.
    fireEvent.change(within(form).getByTestId('readopt-target-host'), {
      target: { value: '10.0.0.55' },
    })
    fireEvent.click(screen.getByTestId('readopt-confirm'))
    expect(hostsApi.reAdoptHost).not.toHaveBeenCalled()
    expect(screen.getByTestId('readopt-validation-error')).toHaveTextContent(
      /Password or a Private Key/i
    )

    // Credential supplied via private key (instead of password) — now valid.
    fireEvent.change(within(form).getByTestId('readopt-private-key'), {
      target: { value: '-----BEGIN OPENSSH PRIVATE KEY-----\nabc\n-----END OPENSSH PRIVATE KEY-----' },
    })
    fireEvent.click(screen.getByTestId('readopt-confirm'))
    await waitFor(() =>
      expect(hostsApi.reAdoptHost).toHaveBeenCalledWith(
        'host-1',
        expect.objectContaining({
          targetHost: '10.0.0.55',
          privateKey: expect.stringContaining('BEGIN OPENSSH PRIVATE KEY'),
          password: null,
        })
      )
    )
  })

  it('clears the entered re-adopt credentials when the dialog closes', async () => {
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    fireEvent.click(screen.getByTestId('readopt-button'))
    const form = await screen.findByTestId('readopt-form')
    fireEvent.change(within(form).getByTestId('readopt-target-host'), {
      target: { value: '10.0.0.55' },
    })
    fireEvent.change(within(form).getByTestId('readopt-password'), {
      target: { value: 's3cr3t-pass' },
    })

    // Cancel merely collapses the confirmation panel.
    fireEvent.click(screen.getByTestId('readopt-cancel'))
    expect(screen.queryByTestId('readopt-form')).not.toBeInTheDocument()

    // Closing the dialog wipes the entered credentials from state (the
    // component stays mounted in this test; production unmounts it via the parent).
    fireEvent.click(screen.getByTestId('auth-dialog-close'))
    await waitFor(() => expect(screen.queryByTestId('readopt-form')).not.toBeInTheDocument())

    fireEvent.click(screen.getByTestId('readopt-button'))
    const reopened = await screen.findByTestId('readopt-form')
    expect(within(reopened).getByTestId('readopt-target-host')).toHaveValue('')
    expect(within(reopened).getByTestId('readopt-password')).toHaveValue('')
    expect(within(reopened).getByTestId('readopt-port')).toHaveValue(22)
    expect(within(reopened).getByTestId('readopt-username')).toHaveValue('root')
  })

  it('revokes the token behind a destructive confirmation guard', async () => {
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    // First click only arms the confirmation; nothing is dispatched yet.
    fireEvent.click(screen.getByTestId('revoke-token-button'))
    expect(hostsApi.revokeHostAuthToken).not.toHaveBeenCalled()

    fireEvent.click(screen.getByTestId('revoke-confirm'))
    await waitFor(() => expect(hostsApi.revokeHostAuthToken).toHaveBeenCalledWith('host-1'))
    expect(await screen.findByTestId('auth-revoke-message')).toHaveTextContent('Token revoked.')
  })

  it('hides all Admin mutations for Viewer role', async () => {
    renderDialog(['Viewer'])
    await screen.findByTestId('auth-mismatch-banner')

    expect(screen.queryByTestId('rotate-token-button')).not.toBeInTheDocument()
    expect(screen.queryByTestId('readopt-button')).not.toBeInTheDocument()
    expect(screen.queryByTestId('revoke-token-button')).not.toBeInTheDocument()
    // Read-only health info remains visible.
    expect(screen.getByTestId('auth-token-prefix')).toBeInTheDocument()
  })

  // --- Migrate via Agent flow (review #6: apiClient wiring, phases, banners,
  //     interval hygiene) ---

  it('migrates via agent: gates on the legacy-GUID acknowledgement, stages, and verifies reconnection', async () => {
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue(HEALTH_REMOTE_LEGACY)
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    fireEvent.click(screen.getByTestId('migrate-via-agent-button'))
    const confirmPanel = await screen.findByTestId('enroll-confirm-panel')

    // Legacy GUID host: confirm stays disabled until the risk is acknowledged.
    expect(within(confirmPanel).getByTestId('enroll-confirm')).toBeDisabled()
    fireEvent.click(within(confirmPanel).getByTestId('enroll-acknowledge-risk'))
    expect(within(confirmPanel).getByTestId('enroll-confirm')).toBeEnabled()

    fireEvent.click(within(confirmPanel).getByTestId('enroll-confirm'))

    // The enroll call goes through the API client helper (not a raw fetch).
    await waitFor(() =>
      expect(hostsApi.enrollHostTokenViaAgent).toHaveBeenCalledWith('host-1', {
        revokeExisting: false,
        acknowledgeLegacyWsRisk: true,
      })
    )

    // The enrolling status banner renders while polling for reconnection.
    expect(screen.getByTestId('enroll-status-panel')).toBeInTheDocument()

    // The agent reconnects with the new credential: the next health poll
    // reports HostToken and the success banner replaces the spinner.
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue({
      ...HEALTH_REMOTE_LEGACY,
      wsAuthMode: 'HostToken',
    })
    await waitFor(
      () => expect(screen.getByTestId('enroll-success-panel')).toBeInTheDocument(),
      { timeout: 8000 }
    )
  })

  it('surfaces enroll failures in the error banner and never enters the enrolling phase', async () => {
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue(HEALTH_REMOTE_LEGACY)
    vi.mocked(hostsApi.enrollHostTokenViaAgent).mockRejectedValue(
      new Error('Agent is not currently online. Use Upgrade Agent or wait for reconnection.')
    )
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    fireEvent.click(screen.getByTestId('migrate-via-agent-button'))
    const confirmPanel = await screen.findByTestId('enroll-confirm-panel')
    fireEvent.click(within(confirmPanel).getByTestId('enroll-acknowledge-risk'))
    fireEvent.click(within(confirmPanel).getByTestId('enroll-confirm'))

    const errorPanel = await screen.findByTestId('enroll-error-panel')
    expect(errorPanel).toHaveTextContent('Agent is not currently online.')
    expect(screen.queryByTestId('enroll-status-panel')).not.toBeInTheDocument()
    expect(screen.queryByTestId('enroll-success-panel')).not.toBeInTheDocument()
  })

  it('stops enrollment polling when the dialog unmounts', async () => {
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue(HEALTH_REMOTE_LEGACY)
    const { unmount } = renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    const clearIntervalSpy = vi.spyOn(global, 'clearInterval')
    fireEvent.click(screen.getByTestId('migrate-via-agent-button'))
    const confirmPanel = await screen.findByTestId('enroll-confirm-panel')
    fireEvent.click(within(confirmPanel).getByTestId('enroll-acknowledge-risk'))
    fireEvent.click(within(confirmPanel).getByTestId('enroll-confirm'))

    await waitFor(() => expect(hostsApi.enrollHostTokenViaAgent).toHaveBeenCalled())
    expect(screen.getByTestId('enroll-status-panel')).toBeInTheDocument()

    // Let the post-enroll continuation (which installs the interval) run.
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0))
    })

    // Unmounting mid-poll must clear the verification interval (no leaks).
    clearIntervalSpy.mockClear()
    unmount()
    expect(clearIntervalSpy).toHaveBeenCalled()
    clearIntervalSpy.mockRestore()
  })

  it('hides the Migrate via Agent action for Viewer even when remote enroll is supported', async () => {
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue(HEALTH_REMOTE_LEGACY)
    renderDialog(['Viewer'])
    await screen.findByTestId('auth-mismatch-banner')

    expect(screen.queryByTestId('migrate-via-agent-button')).not.toBeInTheDocument()
  })

  // --- Review round 2 (fix attempt 2): prefill keying, unknown-state ack,
  //     manual-rotation availability ---

  it('prefills the re-adopt target once per host and keeps a cleared input cleared (review #4)', async () => {
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue(HEALTH_REMOTE_LEGACY)
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    fireEvent.click(screen.getByTestId('readopt-button'))
    const form = await screen.findByTestId('readopt-form')
    expect(within(form).getByTestId('readopt-target-host')).toHaveValue('10.0.0.55')

    // Clearing the field must STAY cleared: the prefill effect is keyed on
    // host.hostId (via a ref), never on the field value, so input edits and
    // background health refetches cannot snap it back to health.ipAddress.
    fireEvent.change(within(form).getByTestId('readopt-target-host'), {
      target: { value: '' },
    })
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0))
    })
    expect(within(form).getByTestId('readopt-target-host')).toHaveValue('')
  })

  it('re-prefills the re-adopt target and wipes transient state when the dialog is re-keyed to another host (review #4)', async () => {
    const HOST_2: HostSbomStatusDto = { ...HOST, hostId: 'host-2', hostname: 'kube-host-02' }
    const HEALTH_2: hostsApi.HostAuthHealthDetailDto = {
      ...HEALTH_REMOTE_LEGACY,
      hostId: 'host-2',
      ipAddress: '10.0.0.99',
    }
    vi.mocked(hostsApi.fetchHostAuthHealth).mockImplementation(async (id) =>
      id === 'host-2' ? HEALTH_2 : HEALTH_REMOTE_LEGACY
    )

    const { rerenderWithHost } = renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    // Arm transient flow state on host-1, then switch hosts in place.
    fireEvent.click(screen.getByTestId('rotate-token-button'))
    await screen.findByTestId('rotation-confirm-panel')
    fireEvent.click(screen.getByTestId('readopt-button'))
    await screen.findByTestId('readopt-form')

    rerenderWithHost(HOST_2)

    // Host switch wipes the transient confirm state (both panels close)...
    await waitFor(() =>
      expect(screen.queryByTestId('rotation-confirm-panel')).not.toBeInTheDocument()
    )
    await waitFor(() =>
      expect(screen.queryByTestId('readopt-form')).not.toBeInTheDocument()
    )

    // ...and the re-adopt form re-prefills with the NEW host's ipAddress
    // instead of keeping the previous host's value.
    fireEvent.click(screen.getByTestId('readopt-button'))
    const form = await screen.findByTestId('readopt-form')
    await waitFor(() =>
      expect(within(form).getByTestId('readopt-target-host')).toHaveValue('10.0.0.99')
    )
  })

  it('requires the risk acknowledgement when the WS auth mode is unknown (review #5)', async () => {
    // The backend requires acknowledgeLegacyWsRisk for null-mode hosts with no
    // token hash — the checkbox used to be hidden for them, permanently 400-ing
    // every enroll attempt.
    const HEALTH_UNKNOWN: hostsApi.HostAuthHealthDetailDto = {
      ...HEALTH_REMOTE_LEGACY,
      wsAuthMode: null,
      tokenPrefix: null,
      tokenIssuedAt: null,
      tokenRevokedAt: null,
    }
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue(HEALTH_UNKNOWN)
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    fireEvent.click(screen.getByTestId('migrate-via-agent-button'))
    const confirmPanel = await screen.findByTestId('enroll-confirm-panel')

    expect(within(confirmPanel).getByTestId('enroll-acknowledge-risk')).toBeInTheDocument()
    expect(within(confirmPanel).getByTestId('enroll-confirm')).toBeDisabled()
    fireEvent.click(within(confirmPanel).getByTestId('enroll-acknowledge-risk'))
    expect(within(confirmPanel).getByTestId('enroll-confirm')).toBeEnabled()

    fireEvent.click(within(confirmPanel).getByTestId('enroll-confirm'))
    await waitFor(() =>
      expect(hostsApi.enrollHostTokenViaAgent).toHaveBeenCalledWith('host-1', {
        revokeExisting: false,
        acknowledgeLegacyWsRisk: true,
      })
    )
  })

  it('does not require the risk acknowledgement for a confirmed HostToken host', async () => {
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue({
      ...HEALTH_REMOTE_LEGACY,
      wsAuthMode: 'HostToken',
    })
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    fireEvent.click(screen.getByTestId('migrate-via-agent-button'))
    const confirmPanel = await screen.findByTestId('enroll-confirm-panel')

    expect(within(confirmPanel).queryByTestId('enroll-acknowledge-risk')).not.toBeInTheDocument()
    expect(within(confirmPanel).getByTestId('enroll-confirm')).toBeEnabled()
  })

  it('keeps the manual Rotate Token action available when remote enroll is supported (review #6)', async () => {
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue(HEALTH_REMOTE_LEGACY)
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    // Multi-replica conflicts and ACK timeouts explicitly direct operators to
    // manual rotation — it must not be hidden behind "Migrate via Agent".
    expect(screen.getByTestId('migrate-via-agent-button')).toBeInTheDocument()
    expect(screen.getByTestId('rotate-token-button')).toBeInTheDocument()
  })

  it('demotes Rotate Token to outline when Migrate via Agent is the primary action', async () => {
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue(HEALTH_REMOTE_LEGACY)
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    const rotateBtn = screen.getByTestId('rotate-token-button')
    // outline variant => border-zinc-700 + bg-transparent (not emerald primary).
    expect(rotateBtn.className).toContain('border-zinc-700')
    expect(rotateBtn.className).not.toContain('bg-emerald-600')
    // Migrate via Agent remains the single primary action.
    expect(screen.getByTestId('migrate-via-agent-button').className).toContain('bg-emerald-600')
  })

  it('passes an AbortSignal to health polling and aborts it on unmount', async () => {
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue(HEALTH_REMOTE_LEGACY)
    const { unmount } = renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    fireEvent.click(screen.getByTestId('migrate-via-agent-button'))
    const confirmPanel = await screen.findByTestId('enroll-confirm-panel')
    fireEvent.click(within(confirmPanel).getByTestId('enroll-acknowledge-risk'))
    fireEvent.click(within(confirmPanel).getByTestId('enroll-confirm'))

    await waitFor(() => expect(hostsApi.enrollHostTokenViaAgent).toHaveBeenCalled())
    // Let the first poll tick fire so a signal-carrying call is recorded.
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 2100))
    })

    const pollCalls = vi
      .mocked(hostsApi.fetchHostAuthHealth)
      .mock.calls.filter(([, signal]) => signal !== undefined)
    expect(pollCalls.length).toBeGreaterThan(0)
    const signal = pollCalls[0][1] as AbortSignal
    expect(signal).toBeInstanceOf(AbortSignal)
    expect(signal.aborted).toBe(false)

    // Unmounting must abort the in-flight poll request (no leaked fetch).
    unmount()
    expect(signal.aborted).toBe(true)
  })

  it('does not report success for an already-HostToken host until its session identity advances', async () => {
    // Host is ALREADY on HostToken with a known session — a plain wsAuthMode
    // check would false-positive success immediately. Success must require the
    // agent's sessionId (or connectedAt) to advance, proving a real reconnect.
    const PRE_CONNECTED_AT = new Date(Date.now() - 120_000).toISOString()
    const HEALTH_ALREADY_TOKEN: hostsApi.HostAuthHealthDetailDto = {
      ...HEALTH_REMOTE_LEGACY,
      wsAuthMode: 'HostToken',
      agentSessionId: 'sess-old',
      agentConnectedAt: PRE_CONNECTED_AT,
    }
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue(HEALTH_ALREADY_TOKEN)
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    fireEvent.click(screen.getByTestId('migrate-via-agent-button'))
    const confirmPanel = await screen.findByTestId('enroll-confirm-panel')
    fireEvent.click(within(confirmPanel).getByTestId('enroll-confirm'))

    await waitFor(() => expect(hostsApi.enrollHostTokenViaAgent).toHaveBeenCalled())

    // First ticks: still the same stale session identity => NO success yet.
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 2500))
    })
    expect(screen.queryByTestId('enroll-success-panel')).not.toBeInTheDocument()
    expect(screen.getByTestId('enroll-status-panel')).toBeInTheDocument()

    // The agent restarts and reconnects with a fresh session => success.
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue({
      ...HEALTH_ALREADY_TOKEN,
      agentSessionId: 'sess-new',
      agentConnectedAt: new Date().toISOString(),
    })
    await waitFor(
      () => expect(screen.getByTestId('enroll-success-panel')).toBeInTheDocument(),
      { timeout: 8000 }
    )
  })

  it('surfaces a non-400 enroll failure (409 replica conflict) in the error banner', async () => {
    vi.mocked(hostsApi.fetchHostAuthHealth).mockResolvedValue(HEALTH_REMOTE_LEGACY)
    vi.mocked(hostsApi.enrollHostTokenViaAgent).mockRejectedValue(
      Object.assign(
        new Error(
          "The agent's WebSocket session is hosted by a different API replica and cannot be reached via the encrypted inter-pod relay."
        ),
        { status: 409 }
      )
    )
    renderDialog()
    await screen.findByTestId('auth-mismatch-banner')

    fireEvent.click(screen.getByTestId('migrate-via-agent-button'))
    const confirmPanel = await screen.findByTestId('enroll-confirm-panel')
    fireEvent.click(within(confirmPanel).getByTestId('enroll-acknowledge-risk'))
    fireEvent.click(within(confirmPanel).getByTestId('enroll-confirm'))

    // The 409 (non-400) error must be visibly rendered, not silently swallowed.
    const errorPanel = await screen.findByTestId('enroll-error-panel')
    expect(errorPanel).toHaveTextContent('different API replica')
    expect(screen.queryByTestId('enroll-status-panel')).not.toBeInTheDocument()
  })
})