import { render, screen, fireEvent, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AuthContext } from '../auth/AuthContext'
import type { AuthState } from '../auth/AuthTypes'
import { AuthentikIdentityPanel } from './AuthentikIdentityPanel'
import * as authentikApi from '../../api/authentik'
import { ApiError } from '../../api/client'
import type {
  AuthentikAppDto,
  AuthentikConfigDto,
  AuthentikHealthDto,
  AuthentikProviderDto,
} from '../../api/authentik'

vi.mock('../../api/authentik', async () => {
  const actual = await vi.importActual<typeof import('../../api/authentik')>('../../api/authentik')
  return {
    ...actual,
    fetchAuthentikConfig: vi.fn(),
    saveAuthentikConfig: vi.fn(),
    patchAuthentikDefaults: vi.fn(),
    deleteAuthentikConfig: vi.fn(),
    testAuthentikReadToken: vi.fn(),
    testAuthentikWriteToken: vi.fn(),
    fetchAuthentikDefaultsOptions: vi.fn(),
    fetchAuthentikHealth: vi.fn(),
    syncAuthentik: vi.fn(),
    fetchAuthentikApps: vi.fn(),
    fetchAuthentikProviders: vi.fn(),
    fetchAuthentikGroups: vi.fn(),
    fetchAuthentikDriftFindings: vi.fn(),
    fetchAuthentikDriftRules: vi.fn(),
    createAuthentikDriftRule: vi.fn(),
    deleteAuthentikDriftRule: vi.fn(),
    previewOidcApp: vi.fn(),
    createOidcApp: vi.fn(),
    updateProviderRedirectUris: vi.fn(),
  }
})

const NOW = new Date().toISOString()
const HOUR_AGO = new Date(Date.now() - 3600_000).toISOString()

const HEALTH: AuthentikHealthDto = {
  configured: true,
  lastSyncAt: HOUR_AGO,
  lastSyncStatus: 'ok',
  lastError: null,
  appCount: 2,
  providerCount: 2,
  outposts: [
    { pk: 'outpost-1', name: 'authentik Outpost', type: 'authentik_outpost', status: 'healthy' },
  ],
  certificates: [
    {
      pk: 'cert-1',
      name: 'authentik Self-signed Certificate',
      certExpiry: new Date(Date.now() + 3 * 86400_000).toISOString(),
      daysRemaining: 3,
      severity: 'critical',
    },
    {
      pk: 'cert-2',
      name: 'wildcard.example.com',
      certExpiry: new Date(Date.now() + 90 * 86400_000).toISOString(),
      daysRemaining: 90,
      severity: 'ok',
    },
  ],
  events: {
    failedLogins24h: 42,
    threshold: 25,
    spikeDetected: true,
    windowStart: new Date(Date.now() - 24 * 3600_000).toISOString(),
  },
  driftCount: 1,
}

const APP_GRAFANA: AuthentikAppDto = {
  appSlug: 'grafana',
  appPk: 'app-pk-1',
  name: 'Grafana',
  launchUrl: 'https://grafana.example.com',
  description: 'Dashboards',
  iconUrl: null,
  providerPk: '10',
  providerType: 'oauth2',
  clientId: 'client-grafana',
  clientType: 'confidential',
  redirectUris: [
    {
      url: 'https://grafana.example.com/login/generic_oauth',
      matching_mode: 'strict',
      redirect_uri_type: 'authorization',
    },
  ],
  signingKeyName: null,
  scopeNames: ['openid', 'profile', 'email'],
  boundGroups: ['Grafana Editors'],
  isProtected: true,
  syncedAt: HOUR_AGO,
}

const APP_ARGO: AuthentikAppDto = {
  ...APP_GRAFANA,
  appSlug: 'argo',
  appPk: 'app-pk-2',
  name: 'Argo CD',
  launchUrl: 'https://argo.example.com',
  providerPk: '11',
  providerType: 'proxy',
  clientId: null,
  clientType: null,
  redirectUris: [],
  boundGroups: [],
  isProtected: false,
}

const PROVIDER_GRAFANA: AuthentikProviderDto = {
  providerPk: '10',
  providerType: 'oauth2',
  appSlug: 'grafana',
  appName: 'Grafana',
  clientId: 'client-grafana',
  clientType: 'confidential',
  redirectUris: APP_GRAFANA.redirectUris,
  signingKeyName: null,
  isProtected: true,
}

const PROVIDER_ARGO: AuthentikProviderDto = {
  providerPk: '11',
  providerType: 'proxy',
  appSlug: 'argo',
  appName: 'Argo CD',
  clientId: null,
  clientType: null,
  redirectUris: [],
  signingKeyName: null,
  isProtected: false,
}

const CONFIG: AuthentikConfigDto = {
  configured: true,
  baseUrl: 'https://auth.example.com',
  issuerUrlTemplate: 'https://auth.example.com/application/o/{slug}/',
  allowSelfSignedCert: true,
  allowWildcardRedirectUris: false,
  hasReadToken: true,
  hasWriteToken: false,
  readTokenMasked: '••••••••',
  writeTokenMasked: null,
  defaultAuthFlowId: null,
  defaultInvalFlowId: null,
  defaultSigningKeyId: null,
  defaultScopeMappings: [],
  syncIntervalMinutes: 60,
  certWarnDays: 30,
  certCriticalDays: 7,
  failedLoginThreshold: 25,
  lastReadTokenCheckAt: null,
  lastWriteTokenCheckAt: null,
  updatedAt: HOUR_AGO,
}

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

function renderPanel(roles: AuthState['roles'] = ['Admin']) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  })
  return render(
    <QueryClientProvider client={queryClient}>
      <AuthContext.Provider value={createMockAuth(roles)}>
        <AuthentikIdentityPanel />
      </AuthContext.Provider>
    </QueryClientProvider>
  )
}

/** Waits until the health query has resolved (the not-configured banner is gone). */
async function waitForHealthData() {
  await waitFor(() =>
    expect(screen.queryByTestId('authentik-not-configured-banner')).not.toBeInTheDocument()
  )
}

describe('AuthentikIdentityPanel', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(authentikApi.fetchAuthentikHealth).mockResolvedValue(HEALTH)
    vi.mocked(authentikApi.fetchAuthentikConfig).mockResolvedValue(CONFIG)
    vi.mocked(authentikApi.fetchAuthentikApps).mockResolvedValue([APP_GRAFANA, APP_ARGO])
    vi.mocked(authentikApi.fetchAuthentikProviders).mockResolvedValue([
      PROVIDER_GRAFANA,
      PROVIDER_ARGO,
    ])
    vi.mocked(authentikApi.fetchAuthentikGroups).mockResolvedValue([
      { pk: 'g1', name: 'Grafana Editors', is_superuser: false },
      { pk: 'g2', name: 'admins', is_superuser: true },
    ])
    vi.mocked(authentikApi.fetchAuthentikDriftFindings).mockResolvedValue([
      {
        id: 'f1',
        source: 'authentik',
        category: 'redirect_uri_mismatch',
        severity: 'critical',
        hostname: null,
        zoneId: null,
        zoneName: null,
        appSlug: 'grafana',
        providerPk: '10',
        recordType: null,
        currentTarget: 'https://stale.example.com/callback',
        expectedTarget: 'https://grafana.example.com/login/generic_oauth',
        proxied: null,
        evidence: 'Provider redirect URIs contain a stale hostname.',
        recommendation: 'Update the provider redirect URIs to match the client.',
        firstSeenAt: HOUR_AGO,
        lastSeenAt: HOUR_AGO,
      },
    ])
    vi.mocked(authentikApi.fetchAuthentikDriftRules).mockResolvedValue([])
    vi.mocked(authentikApi.fetchAuthentikDefaultsOptions).mockResolvedValue({
      flows: [
        { pk: 'flow-1', slug: 'default-provider-authorization-explicit-consent', name: 'Default Consent', designation: null },
      ],
      signingKeys: [{ pk: 'key-1', name: 'authentik Self-signed Certificate', cert_expiry: null, cert_subject: null, fingerprint_sha256: null }],
      scopeMappings: [{ pk: 'sm-1', name: 'authentik default OAuth Mapping', scope_name: 'openid profile email' }],
    })
    vi.mocked(authentikApi.syncAuthentik).mockResolvedValue({
      status: 'started',
      workflowId: 'authentik-sync-manual-123',
    })
    vi.mocked(authentikApi.createAuthentikDriftRule).mockImplementation(async (req) => ({
      id: 1,
      ruleType: req.ruleType,
      matchPattern: req.matchPattern,
      reason: req.reason ?? null,
      createdBy: 'tester',
      createdAt: NOW,
    }))
    vi.mocked(authentikApi.deleteAuthentikDriftRule).mockResolvedValue({ deleted: true })
    vi.mocked(authentikApi.saveAuthentikConfig).mockResolvedValue({ saved: true })
    vi.mocked(authentikApi.patchAuthentikDefaults).mockResolvedValue({ saved: true })
    vi.mocked(authentikApi.deleteAuthentikConfig).mockResolvedValue({ removed: true })
    vi.mocked(authentikApi.testAuthentikReadToken).mockResolvedValue({ ok: true, message: 'Read token OK', appCount: 2 })
    vi.mocked(authentikApi.testAuthentikWriteToken).mockResolvedValue({ ok: true, message: 'Write token OK' })
    vi.mocked(authentikApi.previewOidcApp).mockResolvedValue({
      valid: true,
      errors: [],
      warnings: [],
      slug: 'grafana',
      providerName: 'Grafana OIDC',
      issuerUrl: 'https://auth.example.com/application/o/grafana/',
      providerPayload: { name: 'Grafana OIDC' },
      applicationPayload: { name: 'Grafana', slug: 'grafana' },
      policyBindingPayloads: [],
    })
    vi.mocked(authentikApi.createOidcApp).mockResolvedValue({
      success: true,
      appSlug: 'grafana',
      providerPk: 10,
      clientId: 'client-grafana',
      clientSecret: 'one-time-secret-abc123',
      issuerUrl: 'https://auth.example.com/application/o/grafana/',
      orphanedResources: [],
    })
    vi.mocked(authentikApi.updateProviderRedirectUris).mockResolvedValue({
      success: true,
      requiresProtectedConfirmation: false,
      errors: [],
      redirectUris: [],
    })
  })

  it('renders health metric tiles, certificates, and outposts from GET /health', async () => {
    renderPanel()

    await waitFor(() => expect(screen.getByText('Apps:')).toBeInTheDocument())
    await waitForHealthData()
    expect(screen.getByText('Providers:')).toBeInTheDocument()
    expect(screen.getByText('Drift Findings:')).toBeInTheDocument()
    expect(screen.getByText('Failed Logins 24h:')).toBeInTheDocument()
    expect(screen.getByText('Last Sync:')).toBeInTheDocument()

    // Failed-login spike badge + value
    expect(screen.getByText('42')).toBeInTheDocument()
    expect(screen.getByText('Spike')).toBeInTheDocument()

    // Certificate expiry list with severity coloring
    expect(screen.getByTestId('authentik-cert-cert-1')).toHaveTextContent('3d')
    expect(screen.getAllByText('CRITICAL').length).toBeGreaterThan(0)
    expect(screen.getAllByText('OK').length).toBeGreaterThan(0)

    // Outpost list
    expect(screen.getAllByText('authentik Outpost').length).toBeGreaterThan(0)

    expect(authentikApi.fetchAuthentikHealth).toHaveBeenCalled()
  })

  it('renders the applications table with protected badge and opens the inspector on row click', async () => {
    renderPanel()

    const row = await screen.findByTestId('authentik-app-row-grafana')
    expect(within(row).getByText('Grafana')).toBeInTheDocument()
    expect(within(row).getByText('PROTECTED')).toBeInTheDocument()
    expect(screen.getByTestId('authentik-app-row-argo')).toBeInTheDocument()

    fireEvent.click(row)
    const sheet = await screen.findByRole('dialog')
    expect(within(sheet).getByText('Dashboards')).toBeInTheDocument()
    expect(
      within(sheet).getByText('https://grafana.example.com/login/generic_oauth')
    ).toBeInTheDocument()
    expect(within(sheet).getByText('Grafana Editors')).toBeInTheDocument()
  })

  it('Sync Now calls POST /sync, shows the workflow notice, and refreshes health', async () => {
    renderPanel()
    await waitFor(() => expect(screen.getByText('Apps:')).toBeInTheDocument())
    await waitForHealthData()

    const healthCallsBefore = vi.mocked(authentikApi.fetchAuthentikHealth).mock.calls.length

    fireEvent.click(screen.getByTestId('authentik-sync-now'))

    await waitFor(() => expect(authentikApi.syncAuthentik).toHaveBeenCalled())
    expect(
      await screen.findByText(/Sync workflow started \(authentik-sync-manual-123\)/)
    ).toBeInTheDocument()

    // The mutation invalidates the health/apps/providers queries -> refetch.
    await waitFor(() =>
      expect(vi.mocked(authentikApi.fetchAuthentikHealth).mock.calls.length).toBeGreaterThan(
        healthCallsBefore
      )
    )
  })

  it('creates a drift rule with trimmed values and surfaces 400/409 API errors', async () => {
    renderPanel()
    await waitFor(() => expect(screen.getByText('Drift Rules')).toBeInTheDocument())
    await waitForHealthData()

    fireEvent.click(screen.getByTestId('authentik-new-rule-button'))
    fireEvent.change(screen.getByTestId('authentik-rule-match-pattern'), {
      target: { value: '  Grafana  ' },
    })
    fireEvent.change(screen.getByTestId('authentik-rule-reason'), {
      target: { value: '  intentionally drifting  ' },
    })
    fireEvent.click(screen.getByTestId('authentik-rule-save'))

    await waitFor(() =>
      expect(authentikApi.createAuthentikDriftRule).toHaveBeenCalledWith({
        ruleType: 'public_allowlist',
        matchPattern: 'Grafana',
        reason: 'intentionally drifting',
      })
    )

    // 409 duplicate
    vi.mocked(authentikApi.createAuthentikDriftRule).mockRejectedValueOnce(
      new ApiError('Rule already exists.', 409)
    )
    fireEvent.click(screen.getByTestId('authentik-new-rule-button'))
    fireEvent.change(screen.getByTestId('authentik-rule-match-pattern'), {
      target: { value: 'grafana' },
    })
    fireEvent.click(screen.getByTestId('authentik-rule-save'))
    expect(await screen.findByText('Rule already exists.')).toBeInTheDocument()

    // 400 validation — the form stays open after an error, so reuse it.
    vi.mocked(authentikApi.createAuthentikDriftRule).mockRejectedValueOnce(
      new ApiError('RuleType and MatchPattern are required.', 400)
    )
    fireEvent.change(screen.getByTestId('authentik-rule-match-pattern'), {
      target: { value: 'other' },
    })
    fireEvent.click(screen.getByTestId('authentik-rule-save'))
    expect(
      await screen.findByText('RuleType and MatchPattern are required.')
    ).toBeInTheDocument()
  })

  it('requires explicit confirmation before deleting a protected_app drift rule', async () => {
    vi.mocked(authentikApi.fetchAuthentikDriftRules).mockResolvedValue([
      {
        id: 7,
        ruleType: 'protected_app',
        matchPattern: 'grafana',
        reason: 'self-lockout guard',
        createdBy: 'admin',
        createdAt: NOW,
      },
    ])

    renderPanel()
    await waitForHealthData()

    const deleteButton = await screen.findByTestId('authentik-delete-rule-7')
    fireEvent.click(deleteButton)

    const dialog = await screen.findByTestId('authentik-delete-rule-dialog')
    expect(within(dialog).getByText(/self-lockout protection/)).toBeInTheDocument()

    const confirmButton = within(dialog).getByTestId('authentik-confirm-delete-rule')
    expect(confirmButton).toBeDisabled()

    fireEvent.click(within(dialog).getByTestId('authentik-confirm-protected-rule'))
    expect(confirmButton).not.toBeDisabled()

    fireEvent.click(confirmButton)
    await waitFor(() =>
      expect(authentikApi.deleteAuthentikDriftRule).toHaveBeenCalledWith(7, true)
    )
  })

  it('deletes a non-protected drift rule without the protected acknowledgement', async () => {
    vi.mocked(authentikApi.fetchAuthentikDriftRules).mockResolvedValue([
      {
        id: 3,
        ruleType: 'public_allowlist',
        matchPattern: 'status.example.com',
        reason: null,
        createdBy: 'admin',
        createdAt: NOW,
      },
    ])

    renderPanel()
    await waitForHealthData()

    const deleteButton = await screen.findByTestId('authentik-delete-rule-3')
    fireEvent.click(deleteButton)

    const dialog = await screen.findByTestId('authentik-delete-rule-dialog')
    expect(
      within(dialog).queryByTestId('authentik-confirm-protected-rule')
    ).not.toBeInTheDocument()

    const confirmButton = within(dialog).getByTestId('authentik-confirm-delete-rule')
    expect(confirmButton).not.toBeDisabled()
    fireEvent.click(confirmButton)

    await waitFor(() =>
      expect(authentikApi.deleteAuthentikDriftRule).toHaveBeenCalledWith(3, false)
    )
  })

  it('redirect URI editor validates https client-side and re-submits protected apps with confirmProtectedApp=true', async () => {
    renderPanel()
    await waitForHealthData()
    await screen.findByTestId('authentik-provider-row-10')

    fireEvent.click(screen.getByTestId('authentik-edit-redirect-uris-10'))
    const textarea = await screen.findByTestId('authentik-redirect-uris-textarea')
    expect(textarea).toHaveValue('https://grafana.example.com/login/generic_oauth')

    // Client-side https validation blocks non-https URIs without any API call.
    fireEvent.change(textarea, { target: { value: 'http://insecure.example.com/callback' } })
    const saveButton = screen.getByTestId('authentik-save-redirect-uris')
    expect(saveButton).toBeDisabled()
    fireEvent.click(saveButton)
    expect(authentikApi.updateProviderRedirectUris).not.toHaveBeenCalled()

    // Valid URI -> first submit without confirmation.
    fireEvent.change(textarea, {
      target: { value: 'https://grafana.example.com/new/callback' },
    })
    vi.mocked(authentikApi.updateProviderRedirectUris)
      .mockRejectedValueOnce(
        new ApiError('Protected app confirmation required', 409, undefined, {
          requiresProtectedConfirmation: true,
          appSlug: 'grafana',
          warning: null,
          errors: [],
          redirectUris: [],
          success: false,
        })
      )
      .mockResolvedValueOnce({
        success: true,
        requiresProtectedConfirmation: false,
        appSlug: 'grafana',
        errors: [],
        redirectUris: [],
      })

    fireEvent.click(saveButton)

    // Protected-app soft warning banner appears with the app name.
    const warning = await screen.findByTestId('authentik-protected-app-warning')
    expect(warning).toHaveTextContent(/Application grafana is protected/)
    expect(warning).toHaveTextContent(/may lock you out/)

    // Confirm checkbox gates the re-submit.
    const confirmSubmit = screen.getByTestId('authentik-confirm-protected-submit')
    expect(confirmSubmit).toBeDisabled()
    fireEvent.click(screen.getByTestId('authentik-confirm-protected-app'))
    expect(confirmSubmit).not.toBeDisabled()
    fireEvent.click(confirmSubmit)

    await waitFor(() =>
      expect(authentikApi.updateProviderRedirectUris).toHaveBeenLastCalledWith('10', {
        redirectUris: ['https://grafana.example.com/new/callback'],
        confirmProtectedApp: true,
      })
    )
  })

  it('offers Edit URIs only for OAuth2 providers (proxy/other types cannot be patched)', async () => {
    renderPanel()
    await waitForHealthData()
    await screen.findByTestId('authentik-provider-row-10')

    // OAuth2 provider (pk 10) -> Edit URIs available.
    expect(screen.getByTestId('authentik-edit-redirect-uris-10')).toBeInTheDocument()

    // Proxy provider (pk 11) -> row renders but no Edit URIs action: the backend only
    // patches /api/v3/providers/oauth2/{pk}/, so offering the editor would always fail.
    expect(screen.getByTestId('authentik-provider-row-11')).toBeInTheDocument()
    expect(screen.queryByTestId('authentik-edit-redirect-uris-11')).not.toBeInTheDocument()
  })

  it('wizard previews, creates, and shows the one-time client secret with copy affordance', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText },
      configurable: true,
    })

    renderPanel()
    await waitForHealthData()
    await screen.findByTestId('authentik-app-row-grafana')

    fireEvent.click(screen.getByTestId('authentik-new-oidc-app'))

    fireEvent.change(screen.getByTestId('wizard-name'), { target: { value: 'Grafana' } })
    fireEvent.change(screen.getByTestId('wizard-redirect-uris'), {
      target: { value: 'https://grafana.example.com/login/generic_oauth' },
    })
    // Groups load live when the wizard opens; wait for the list before selecting.
    fireEvent.click(await screen.findByTestId('wizard-group-g1'))

    fireEvent.click(screen.getByTestId('wizard-preview-button'))
    expect(await screen.findByTestId('wizard-preview-slug')).toHaveTextContent('grafana')
    expect(screen.getByTestId('wizard-preview-issuer')).toHaveTextContent(
      'https://auth.example.com/application/o/grafana/'
    )

    fireEvent.click(screen.getByTestId('wizard-create-button'))

    const secretPanel = await screen.findByTestId('oidc-secret-panel')
    expect(within(secretPanel).getByTestId('oidc-client-secret')).toHaveTextContent(
      'one-time-secret-abc123'
    )
    expect(secretPanel).toHaveTextContent(
      /This client secret is shown once and never stored by ControlPlane/
    )
    expect(secretPanel).toHaveTextContent(/cannot be retrieved later/)

    // Copy affordance writes the secret to the clipboard.
    fireEvent.click(within(secretPanel).getByRole('button', { name: /Copy client secret/i }))
    await waitFor(() => expect(writeText).toHaveBeenCalledWith('one-time-secret-abc123'))

    // Issuer + client ID handoff rows are present (scoped to the dialog: the
    // apps table behind it also renders the client id).
    const dialog = screen.getByRole('dialog')
    expect(within(dialog).getByText('https://auth.example.com/application/o/grafana/')).toBeInTheDocument()
    expect(within(dialog).getAllByText('client-grafana').length).toBeGreaterThan(0)
  })

  it('wizard surfaces non-400 creation failures on the result step instead of sticking on Preview', async () => {
    // Regression: 403/500/network errors set createError without transitioning
    // to the result step — and createError is only rendered there — so the user
    // got no feedback and stayed stuck on Preview.
    vi.mocked(authentikApi.createOidcApp).mockRejectedValueOnce(
      new ApiError('Internal server error', 500)
    )

    renderPanel()
    await waitForHealthData()
    await screen.findByTestId('authentik-app-row-grafana')

    fireEvent.click(screen.getByTestId('authentik-new-oidc-app'))
    fireEvent.change(screen.getByTestId('wizard-name'), { target: { value: 'Grafana' } })
    fireEvent.change(screen.getByTestId('wizard-redirect-uris'), {
      target: { value: 'https://grafana.example.com/login/generic_oauth' },
    })
    fireEvent.click(screen.getByTestId('wizard-preview-button'))
    await screen.findByTestId('wizard-preview-slug')

    fireEvent.click(screen.getByTestId('wizard-create-button'))

    // The failure alert now renders (scoped to the dialog) and the wizard moved
    // off Preview: the Create button is gone, replaced by the result-step Done.
    const dialog = screen.getByRole('dialog')
    const alert = await within(dialog).findByRole('alert')
    expect(alert).toHaveTextContent('Internal server error')
    expect(screen.getByTestId('wizard-done-button')).toBeInTheDocument()
    expect(screen.queryByTestId('wizard-create-button')).not.toBeInTheDocument()
    expect(screen.queryByTestId('wizard-back-button')).not.toBeInTheDocument()
  })

  it('wizard surfaces duplicate-slug 409 conflicts from the preview endpoint', async () => {
    vi.mocked(authentikApi.previewOidcApp).mockRejectedValueOnce(
      new ApiError('Conflict', 409, undefined, {
        valid: false,
        errors: ["CONFLICT: An Authentik application with slug 'grafana' already exists."],
        warnings: [],
        slug: 'grafana',
        providerName: 'Grafana OIDC',
        issuerUrl: 'https://auth.example.com/application/o/grafana/',
        providerPayload: {},
        applicationPayload: {},
        policyBindingPayloads: [],
      })
    )

    renderPanel()
    await waitForHealthData()
    await screen.findByTestId('authentik-app-row-grafana')

    fireEvent.click(screen.getByTestId('authentik-new-oidc-app'))
    fireEvent.change(screen.getByTestId('wizard-name'), { target: { value: 'Grafana' } })
    fireEvent.change(screen.getByTestId('wizard-redirect-uris'), {
      target: { value: 'https://grafana.example.com/login/generic_oauth' },
    })
    fireEvent.click(screen.getByTestId('wizard-preview-button'))

    expect(await screen.findByTestId('wizard-conflict-banner')).toBeInTheDocument()
    expect(
      screen.getByTestId('wizard-preview-errors')
    ).toHaveTextContent(/CONFLICT: An Authentik application with slug 'grafana' already exists/)
    // Create stays disabled while the preview is invalid.
    expect(screen.getByTestId('wizard-create-button')).toBeDisabled()
  })

  // -------------------------------------------------------------------------
  // Scope mappings persist Authentik PKs, not display names
  // -------------------------------------------------------------------------

  it('submits scope mapping PKs (not display names) in the PATCH /config/defaults payload', async () => {
    renderPanel()
    await waitForHealthData()

    // The checkbox list renders once the (Admin-only) defaults options load.
    const list = await screen.findByTestId('authentik-scope-mappings-list')
    expect(within(list).getByText('authentik default OAuth Mapping')).toBeInTheDocument()
    expect(within(list).getByText('openid profile email')).toBeInTheDocument()

    const checkbox = within(list).getByTestId('authentik-scope-mapping-sm-1')
    expect(checkbox).not.toBeChecked()

    fireEvent.click(checkbox)
    expect(checkbox).toBeChecked()

    fireEvent.click(screen.getByTestId('authentik-save-defaults'))

    await waitFor(() => expect(authentikApi.patchAuthentikDefaults).toHaveBeenCalledTimes(1))
    const payload = vi.mocked(authentikApi.patchAuthentikDefaults).mock.calls[0][0]
    // The pk goes on the wire verbatim — the backend forwards it as
    // `property_mappings` to Authentik's provider create endpoint.
    expect(payload.defaultScopeMappings).toEqual(['sm-1'])
    expect(payload.defaultScopeMappings).not.toContain('authentik default OAuth Mapping')

    // Toggling off again filters by pk, not by name.
    fireEvent.click(checkbox)
    expect(checkbox).not.toBeChecked()
    fireEvent.click(screen.getByTestId('authentik-save-defaults'))
    await waitFor(() => expect(authentikApi.patchAuthentikDefaults).toHaveBeenCalledTimes(2))
    expect(
      vi.mocked(authentikApi.patchAuthentikDefaults).mock.calls[1][0].defaultScopeMappings
    ).toEqual([])
  })

  // -------------------------------------------------------------------------
  // Clearing saved defaults must send '' (not omit the field)
  // -------------------------------------------------------------------------

  it('sends "" when a saved default is cleared so the backend can clear it', async () => {
    renderPanel()
    await waitForHealthData()

    // The defaults selects render once the (Admin-only) options load.
    await screen.findByTestId('authentik-scope-mappings-list')
    const flowSelect = screen.getByTestId('authentik-default-auth-flow')
    expect(flowSelect).toHaveValue('')

    // Pick a flow -> payload carries the pk.
    fireEvent.change(flowSelect, { target: { value: 'flow-1' } })
    fireEvent.click(screen.getByTestId('authentik-save-defaults'))
    await waitFor(() => expect(authentikApi.patchAuthentikDefaults).toHaveBeenCalledTimes(1))
    expect(
      vi.mocked(authentikApi.patchAuthentikDefaults).mock.calls[0][0].defaultAuthFlowId
    ).toBe('flow-1')

    // Back to "Not set" -> the payload must carry '' verbatim. Omitting the
    // field (undefined) would mean "keep existing" on the backend and make
    // saved defaults impossible to clear.
    fireEvent.change(flowSelect, { target: { value: '' } })
    fireEvent.click(screen.getByTestId('authentik-save-defaults'))
    await waitFor(() => expect(authentikApi.patchAuthentikDefaults).toHaveBeenCalledTimes(2))
    const clearedPayload = vi.mocked(authentikApi.patchAuthentikDefaults).mock.calls[1][0]
    expect(clearedPayload.defaultAuthFlowId).toBe('')
    expect(clearedPayload.defaultAuthFlowId).toBeDefined()
  })

  // -------------------------------------------------------------------------
  // Role gating (Viewer / Operator / Admin)
  // -------------------------------------------------------------------------

  it('never fires the Admin-only defaults/options query and hides Admin controls for Viewer', async () => {
    renderPanel(['Viewer'])

    await waitFor(() => expect(screen.getByText('Apps:')).toBeInTheDocument())
    await waitForHealthData()
    // Wait for a Viewer-accessible query to settle so a stray Admin-only
    // fetch would have had time to fire.
    await screen.findByTestId('authentik-app-row-grafana')

    expect(authentikApi.fetchAuthentikDefaultsOptions).not.toHaveBeenCalled()

    // The settings card header stays visible but its Admin-only body is hidden.
    expect(screen.getByTestId('authentik-settings-card')).toBeInTheDocument()
    expect(screen.getByTestId('authentik-settings-admin-only')).toBeInTheDocument()
    expect(screen.queryByTestId('authentik-save-connection')).not.toBeInTheDocument()
    expect(screen.queryByTestId('authentik-save-defaults')).not.toBeInTheDocument()
    expect(screen.queryByTestId('authentik-remove-config')).not.toBeInTheDocument()

    // Operator-gated triggers render but are inert (RoleGate mode="disable").
    expect(
      screen.getByTestId('authentik-sync-now').closest('[title*="Requires Operator"]')
    ).toBeInTheDocument()
    expect(
      screen.getByTestId('authentik-new-oidc-app').closest('[title*="Requires Operator"]')
    ).toBeInTheDocument()

    // Operator-gated provider action is hidden for Viewer.
    expect(screen.queryByTestId('authentik-edit-redirect-uris-10')).not.toBeInTheDocument()

    // Admin-only drift rule mutations are gated too.
    expect(
      screen.getByTestId('authentik-new-rule-button').closest('[title*="Requires Admin"]')
    ).toBeInTheDocument()
  })

  it('loads defaults options and keeps Admin controls enabled for Admin', async () => {
    renderPanel(['Admin'])

    await waitForHealthData()
    await screen.findByTestId('authentik-app-row-grafana')

    // Configured + Admin -> the Admin-only options query fires.
    await waitFor(() => expect(authentikApi.fetchAuthentikDefaultsOptions).toHaveBeenCalled())

    // Settings body renders with enabled Admin controls (no fallback notice).
    expect(screen.queryByTestId('authentik-settings-admin-only')).not.toBeInTheDocument()
    expect(screen.getByTestId('authentik-save-connection')).toBeEnabled()
    expect(screen.getByTestId('authentik-save-defaults')).toBeEnabled()
    expect(screen.getByTestId('authentik-remove-config')).toBeInTheDocument()

    // Operator/Admin-gated controls are not wrapped in a disabled gate.
    expect(screen.getByTestId('authentik-sync-now').closest('[title*="Requires"]')).toBeNull()
    expect(screen.getByTestId('authentik-new-oidc-app').closest('[title*="Requires"]')).toBeNull()
    expect(screen.getByTestId('authentik-new-rule-button').closest('[title*="Requires"]')).toBeNull()
    expect(screen.getByTestId('authentik-edit-redirect-uris-10')).toBeInTheDocument()
  })

  it('gates drift rule create/delete for Operator (Admin-only endpoints)', async () => {
    vi.mocked(authentikApi.fetchAuthentikDriftRules).mockResolvedValue([
      {
        id: 5,
        ruleType: 'public_allowlist',
        matchPattern: 'grafana',
        reason: null,
        createdBy: 'admin',
        createdAt: NOW,
      },
    ])

    renderPanel(['Operator'])
    await waitForHealthData()

    // GET /rules is readable by Operator...
    await screen.findByTestId('authentik-drift-rule-row')

    // ...but POST/DELETE /rules are Admin-only: creation is disabled and the
    // delete actions are hidden.
    expect(
      screen.getByTestId('authentik-new-rule-button').closest('[title*="Requires Admin"]')
    ).toBeInTheDocument()
    expect(screen.queryByTestId('authentik-delete-rule-5')).not.toBeInTheDocument()
  })
})