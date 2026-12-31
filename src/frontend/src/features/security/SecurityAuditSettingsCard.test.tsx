import { render, screen, fireEvent, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { ReactElement } from 'react'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AuthContext } from '../auth/AuthContext'
import type { AuthState } from '../auth/AuthTypes'
import { SecurityAuditSettingsCard } from './SecurityAuditSettingsCard'
import * as securityApi from '../../api/security'

vi.mock('../../api/security', async () => {
  const actual = await vi.importActual<typeof import('../../api/security')>('../../api/security')
  return {
    ...actual,
    fetchSecurityAuditSettings: vi.fn(),
    updateSecurityAuditSettings: vi.fn(),
    fetchSbomDefaultExcludes: vi.fn(),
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

function renderWithProviders(ui: ReactElement, roles: AuthState['roles'] = ['Admin']) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  })
  return render(
    <QueryClientProvider client={queryClient}>
      <AuthContext.Provider value={createMockAuth(roles)}>{ui}</AuthContext.Provider>
    </QueryClientProvider>
  )
}

describe('SecurityAuditSettingsCard', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(securityApi.fetchSecurityAuditSettings).mockResolvedValue({
      enabled: true,
      intervalHours: 24,
      notifyCriticalHigh: true,
      minSeverityToReport: 'Low',
      sbomScanTimeoutMinutes: 15,
    })
    vi.mocked(securityApi.updateSecurityAuditSettings).mockResolvedValue({
      enabled: false,
      intervalHours: 24,
      notifyCriticalHigh: true,
      minSeverityToReport: 'Low',
      sbomScanTimeoutMinutes: 15,
    })
    vi.mocked(securityApi.fetchSbomDefaultExcludes).mockResolvedValue({
      linux: ['./proc/**', './sys/**', './data/replicas/**'],
      windows: ['./Windows/**', './AgentMesh/**', './GitLab-Runner/**', '**/OneDrive/**'],
      dynamicMountsNote: 'Linux hosts also dynamically exclude mounts from /proc/mounts.',
    })
  })

  it('disables toggles and Save Settings for Operator role (requires Admin)', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />, ['Operator'])

    const enabledSwitch = await screen.findByRole('switch', {
      name: /Enable scheduled security audits/i,
    })
    const pushSwitch = screen.getByRole('switch', {
      name: /Push notify on critical and high findings/i,
    })
    const saveButton = screen.getByRole('button', { name: /Save Settings/i })
    const sbomTimeoutInput = screen.getByTestId('input-sbom-timeout-minutes')

    expect(enabledSwitch.closest('[title*="Requires Admin"]')).toBeInTheDocument()
    expect(pushSwitch.closest('[title*="Requires Admin"]')).toBeInTheDocument()
    expect(saveButton.closest('[title*="Requires Admin"]')).toBeInTheDocument()
    expect(sbomTimeoutInput.closest('[title*="Requires Admin"]')).toBeInTheDocument()
  })

  it('allows Admin role to toggle and save security audit settings', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const enabledSwitch = await screen.findByRole('switch', {
      name: /Enable scheduled security audits/i,
    })
    expect(enabledSwitch.closest('[title*="Requires Admin"]')).toBeNull()

    fireEvent.click(enabledSwitch)
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith({
        enabled: false,
        intervalHours: 24,
        notifyCriticalHigh: true,
        minSeverityToReport: 'Low',
        enableSbomScanning: true,
        enableK8sMisconfigScanning: true,
        enableNvdEnrichment: true,
        enableMsrcEnrichment: true,
        autoResurfaceSuppressedOnKev: true,
        sbomScanTimeoutMinutes: 15,
        sbomExtraExcludes: [],
        sbomMaxConcurrentCollections: 4,
        sbomPerHostChunkConcurrency: 1,
        sbomSplitUserDirs: false,
      })
    )
    expect(await screen.findByText('Security audit settings saved.')).toBeInTheDocument()
  })

  it('saves the enhancement toggles when flipped by an Admin', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const sbomSwitch = await screen.findByRole('switch', {
      name: /Enable host SBOM scanning/i,
    })
    fireEvent.click(sbomSwitch)
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({ enableSbomScanning: false })
      )
    )
  })

  it('allows an Admin to update the SBOM scan timeout', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const input = await screen.findByTestId('input-sbom-timeout-minutes')
    expect(input.closest('[title*="Requires Admin"]')).toBeNull()
    expect(input).toHaveValue(15)

    fireEvent.change(input, { target: { value: '30' } })
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({ sbomScanTimeoutMinutes: 30 })
      )
    )
    expect(await screen.findByText('Security audit settings saved.')).toBeInTheDocument()
  })

  it('accepts 0 as an unlimited SBOM scan timeout (no client-side clamp)', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const input = await screen.findByTestId('input-sbom-timeout-minutes')
    // The helper text must explain the 0 = unlimited semantics.
    expect(
      screen.getByText(/Unlimited — relies on the heartbeat reaper/i)
    ).toBeInTheDocument()

    fireEvent.change(input, { target: { value: '0' } })
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({ sbomScanTimeoutMinutes: 0 })
      )
    )
  })

  it('passes through large SBOM scan timeouts without a 120-minute clamp', async () => {
    // Regression: the client-side 120-minute cap was removed — the API now
    // accepts 0 (unlimited) or any integer >= 1, so 200 must reach the wire.
    renderWithProviders(<SecurityAuditSettingsCard />)

    const input = await screen.findByTestId('input-sbom-timeout-minutes')
    expect(input).not.toHaveAttribute('max')
    fireEvent.change(input, { target: { value: '200' } })
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({ sbomScanTimeoutMinutes: 200 })
      )
    )
  })

  it('falls back to the default SBOM scan timeout for invalid input', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const input = await screen.findByTestId('input-sbom-timeout-minutes')
    fireEvent.change(input, { target: { value: 'abc' } })
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({ sbomScanTimeoutMinutes: 15 })
      )
    )
  })

  it('saves the fleet + per-host chunk concurrency settings (defaults 4 / 1)', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const fleetInput = await screen.findByTestId('input-sbom-max-concurrent')
    const chunkInput = screen.getByTestId('input-sbom-chunk-concurrency')
    expect(fleetInput).toHaveValue(4)
    expect(chunkInput).toHaveValue(1)
    expect(fleetInput).toHaveAttribute('min', '1')
    expect(chunkInput).toHaveAttribute('min', '1')

    fireEvent.change(fleetInput, { target: { value: '6' } })
    fireEvent.change(chunkInput, { target: { value: '3' } })
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({
          sbomMaxConcurrentCollections: 6,
          sbomPerHostChunkConcurrency: 3,
        })
      )
    )
  })

  it('falls back to the concurrency defaults for invalid concurrency input', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const fleetInput = await screen.findByTestId('input-sbom-max-concurrent')
    fireEvent.change(fleetInput, { target: { value: '0' } })
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({ sbomMaxConcurrentCollections: 4 })
      )
    )
  })

  it('loads and saves the Split Windows User Profiles toggle', async () => {
    vi.mocked(securityApi.fetchSecurityAuditSettings).mockResolvedValue({
      enabled: true,
      intervalHours: 24,
      notifyCriticalHigh: true,
      minSeverityToReport: 'Low',
      sbomScanTimeoutMinutes: 15,
      sbomSplitUserDirs: true,
    })

    renderWithProviders(<SecurityAuditSettingsCard />)

    const toggle = await screen.findByRole('switch', {
      name: /Split Windows user profiles into separate SBOM chunks/i,
    })
    expect(toggle).toBeEnabled()
    expect(toggle).toHaveAttribute('aria-checked', 'true')

    // Flip it off and persist.
    fireEvent.click(toggle)
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({ sbomSplitUserDirs: false })
      )
    )
  })

  it('saves edited global extra SBOM exclude patterns', async () => {
    vi.mocked(securityApi.fetchSecurityAuditSettings).mockResolvedValue({
      enabled: true,
      intervalHours: 24,
      notifyCriticalHigh: true,
      minSeverityToReport: 'Low',
      sbomScanTimeoutMinutes: 15,
      sbomExtraExcludes: ['./seeded/**'],
    })

    renderWithProviders(<SecurityAuditSettingsCard />)

    const textarea = await screen.findByTestId('input-sbom-extra-excludes')
    expect(textarea).toHaveValue('./seeded/**')

    // One glob per line; blank lines and surrounding whitespace are dropped.
    fireEvent.change(textarea, { target: { value: './seeded/**\n./data/custom/**\n\n' } })
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    await waitFor(() =>
      expect(securityApi.updateSecurityAuditSettings).toHaveBeenCalledWith(
        expect.objectContaining({
          sbomExtraExcludes: ['./seeded/**', './data/custom/**'],
        })
      )
    )
    expect(await screen.findByText('Security audit settings saved.')).toBeInTheDocument()
  })

  it('blocks saving invalid global extra SBOM exclude patterns', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)

    const textarea = await screen.findByTestId('input-sbom-extra-excludes')
    fireEvent.change(textarea, { target: { value: '/abs/path/**\nC:\\foo\\**' } })
    fireEvent.click(screen.getByRole('button', { name: /Save Settings/i }))

    // Client-side validation blocks the request entirely (persisted value untouched).
    expect(securityApi.updateSecurityAuditSettings).not.toHaveBeenCalled()
    const notice = await screen.findByTestId('security-settings-notice')
    expect(notice).toHaveTextContent('Invalid SBOM exclude pattern(s)')
    expect(notice).toHaveTextContent('/abs/path/**')
    expect(notice).toHaveTextContent('C:/foo/**')
  })

  it('disables the global excludes textarea for Operator role (requires Admin)', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />, ['Operator'])

    const textarea = await screen.findByTestId('input-sbom-extra-excludes')
    expect(textarea.closest('[title*="Requires Admin"]')).toBeInTheDocument()
  })

  it('shows built-in default excludes inside SecurityAuditSettingsCard disclosure', async () => {
    renderWithProviders(<SecurityAuditSettingsCard />)
    const toggle = await screen.findByTestId('toggle-builtin-sbom-excludes')
    expect(screen.queryByTestId('builtin-sbom-excludes-panel')).not.toBeInTheDocument()

    fireEvent.click(toggle)
    const panel = await screen.findByTestId('builtin-sbom-excludes-panel')
    expect(within(panel).getByTestId('builtin-sbom-excludes-linux')).toHaveTextContent('./data/replicas/**')
    expect(within(panel).getByTestId('builtin-sbom-excludes-windows')).toHaveTextContent('./AgentMesh/**')
    expect(within(panel).getByText(/\/proc\/mounts/i)).toBeInTheDocument()
  })
})