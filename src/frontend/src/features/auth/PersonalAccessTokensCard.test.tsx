import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { PersonalAccessTokensCard } from './PersonalAccessTokensCard'
import * as tokensApi from '../../api/tokens'
import type { ApiTokenSummaryDto } from '../../api/tokens'

vi.mock('../../api/tokens', () => ({
  fetchApiTokens: vi.fn(),
  createApiToken: vi.fn(),
  updateApiToken: vi.fn(),
  revokeApiToken: vi.fn(),
}))

function makeToken(overrides: Partial<ApiTokenSummaryDto> = {}): ApiTokenSummaryDto {
  return {
    id: 'token-1',
    name: 'Claude Desktop MCP',
    tokenPrefix: 'cp_pat_ab12cd34...',
    role: 'Admin',
    createdAt: '2026-01-15T10:00:00Z',
    expiresAt: null,
    lastUsedAt: null,
    isRevoked: false,
    isExpired: false,
    ...overrides,
  }
}

function renderCard() {
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false } },
  })
  return render(
    <QueryClientProvider client={qc}>
      <PersonalAccessTokensCard />
    </QueryClientProvider>
  )
}

describe('PersonalAccessTokensCard', () => {
  beforeEach(() => {
    vi.mocked(tokensApi.fetchApiTokens).mockResolvedValue([makeToken()])
  })

  afterEach(() => {
    vi.clearAllMocks()
  })

  it('renders token rows with role badge and Edit/Revoke actions', async () => {
    renderCard()

    expect(await screen.findByText('Claude Desktop MCP')).toBeInTheDocument()
    expect(screen.getByText('Admin')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Edit/i })).toBeEnabled()
    expect(screen.getByRole('button', { name: /Revoke/i })).toBeEnabled()
  })

  it('disables the Edit button on revoked tokens', async () => {
    vi.mocked(tokensApi.fetchApiTokens).mockResolvedValue([
      makeToken({ id: 'token-revoked', name: 'Old Key', role: 'Viewer', isRevoked: true }),
    ])

    renderCard()

    const editButton = await screen.findByRole('button', { name: /Edit/i })
    expect(editButton).toBeDisabled()
    expect(editButton).toHaveAttribute('title', expect.stringContaining('revoked'))
  })

  it('opens edit modal pre-selected to current role and submits role change via PATCH', async () => {
    const updated = makeToken({ role: 'Viewer' })
    vi.mocked(tokensApi.fetchApiTokens)
      .mockResolvedValueOnce([makeToken()])
      .mockResolvedValue([updated])
    vi.mocked(tokensApi.updateApiToken).mockResolvedValue(updated)

    renderCard()
    await screen.findByText('Claude Desktop MCP')
    fireEvent.click(screen.getByRole('button', { name: /Edit/i }))

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText('Edit Token Permissions')).toBeInTheDocument()
    // Token name and prefix are shown in the modal
    expect(within(dialog).getByText('Claude Desktop MCP')).toBeInTheDocument()
    expect(within(dialog).getByText(/cp_pat_ab12cd34/)).toBeInTheDocument()
    // Current role (Admin) is pre-selected, so Save Changes starts disabled
    const saveButton = within(dialog).getByRole('button', { name: /Save Changes/i })
    expect(saveButton).toBeDisabled()

    // Select a different role -> Save becomes enabled
    fireEvent.click(within(dialog).getByRole('button', { name: /Viewer/i }))
    expect(saveButton).toBeEnabled()
    fireEvent.click(saveButton)

    await waitFor(() => {
      expect(tokensApi.updateApiToken).toHaveBeenCalledWith('token-1', { role: 'Viewer' })
    })
    // Dialog closes and refreshed role badge is shown
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(await screen.findByText('Viewer')).toBeInTheDocument()
  })

  it('cancel closes the modal without calling PATCH', async () => {
    renderCard()
    await screen.findByText('Claude Desktop MCP')
    fireEvent.click(screen.getByRole('button', { name: /Edit/i }))

    const dialog = await screen.findByRole('dialog')
    fireEvent.click(within(dialog).getByRole('button', { name: /Operator/i }))
    fireEvent.click(within(dialog).getByRole('button', { name: /Cancel/i }))

    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(tokensApi.updateApiToken).not.toHaveBeenCalled()
  })

  it('displays an inline error banner when the update request fails', async () => {
    vi.mocked(tokensApi.updateApiToken).mockRejectedValue(
      new Error('Cannot modify permissions on a revoked token.')
    )

    renderCard()
    await screen.findByText('Claude Desktop MCP')
    fireEvent.click(screen.getByRole('button', { name: /Edit/i }))

    const dialog = await screen.findByRole('dialog')
    fireEvent.click(within(dialog).getByRole('button', { name: /Viewer/i }))
    fireEvent.click(within(dialog).getByRole('button', { name: /Save Changes/i }))

    expect(await within(dialog).findByText('Cannot modify permissions on a revoked token.')).toBeInTheDocument()
    // Modal stays open on error
    expect(screen.getByRole('dialog')).toBeInTheDocument()
  })
})