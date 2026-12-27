import { render, screen, fireEvent, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { ReactElement } from 'react'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AuthContext } from '../auth/AuthContext'
import type { AuthState } from '../auth/AuthTypes'
import { OrchestrationSettingsCard } from './OrchestrationSettingsCard'
import * as orchestrationApi from '../../api/orchestration'
import type { OrchestrationSettingsDto } from '../../api/orchestration'

vi.mock('../../api/orchestration', async () => {
  const actual = await vi.importActual<typeof import('../../api/orchestration')>('../../api/orchestration')
  return {
    ...actual,
    fetchOrchestrationSettings: vi.fn(),
    updateOrchestrationSettings: vi.fn(),
  }
})

const DEFAULT_SETTINGS: OrchestrationSettingsDto = {
  upgradeTimeoutMinutes: 90,
  minUpgradeTimeoutMinutes: 10,
  maxUpgradeTimeoutMinutes: 360,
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

function renderCard(roles: AuthState['roles'] = ['Admin']) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  })
  const ui: ReactElement = <OrchestrationSettingsCard />
  return render(
    <QueryClientProvider client={queryClient}>
      <AuthContext.Provider value={createMockAuth(roles)}>{ui}</AuthContext.Provider>
    </QueryClientProvider>
  )
}

describe('OrchestrationSettingsCard', () => {
  beforeEach(() => {
    vi.mocked(orchestrationApi.fetchOrchestrationSettings).mockResolvedValue(DEFAULT_SETTINGS)
    vi.mocked(orchestrationApi.updateOrchestrationSettings).mockResolvedValue({
      ...DEFAULT_SETTINGS,
      upgradeTimeoutMinutes: 120,
    })
  })

  it('loads and displays the saved upgrade timeout', async () => {
    renderCard()

    expect(screen.getByText('Loading orchestration settings...')).toBeInTheDocument()
    const input = await screen.findByLabelText('Package upgrade timeout in minutes')
    await waitFor(() => expect(input).toHaveValue(90))
  })

  it('saves an updated timeout and shows a success notice', async () => {
    renderCard()
    const input = await screen.findByLabelText('Package upgrade timeout in minutes')
    await waitFor(() => expect(input).toHaveValue(90))

    fireEvent.change(input, { target: { value: '120' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save Settings' }))

    await waitFor(() =>
      expect(orchestrationApi.updateOrchestrationSettings).toHaveBeenCalledWith({
        upgradeTimeoutMinutes: 120,
      })
    )
    expect(await screen.findByText('Orchestration settings saved.')).toBeInTheDocument()
  })

  it.each(['5', '500', ''])('blocks out-of-range value "%s" without calling the API', async (value) => {
    renderCard()
    const input = await screen.findByLabelText('Package upgrade timeout in minutes')
    await waitFor(() => expect(input).toHaveValue(90))

    fireEvent.change(input, { target: { value } })
    fireEvent.click(screen.getByRole('button', { name: 'Save Settings' }))

    expect(await screen.findByText('Timeout must be between 10 and 360 minutes.')).toBeInTheDocument()
    expect(orchestrationApi.updateOrchestrationSettings).not.toHaveBeenCalled()
  })

  it('surfaces backend validation errors', async () => {
    vi.mocked(orchestrationApi.updateOrchestrationSettings).mockRejectedValueOnce(
      new Error('Upgrade timeout must be between 10 and 360 minutes.')
    )
    renderCard()
    const input = await screen.findByLabelText('Package upgrade timeout in minutes')
    await waitFor(() => expect(input).toHaveValue(90))

    fireEvent.change(input, { target: { value: '120' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save Settings' }))

    expect(
      await screen.findByText('Upgrade timeout must be between 10 and 360 minutes.')
    ).toBeInTheDocument()
  })

  it('renders the save control behind an Admin role gate for non-admins', async () => {
    renderCard(['Viewer'])

    await screen.findByLabelText('Package upgrade timeout in minutes')
    expect(screen.getByRole('button', { name: 'Save Settings' })).toBeInTheDocument()
    expect(screen.getByTitle('Requires Admin permission or higher')).toBeInTheDocument()
  })
})