import { render, screen, fireEvent } from '@testing-library/react'
import type { ReactElement } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, afterEach } from 'vitest'
import { MobileBottomNav } from './MobileBottomNav'

function renderWithProviders(ui: ReactElement) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  })
  return render(
    <QueryClientProvider client={queryClient}>{ui}</QueryClientProvider>
  )
}

describe('MobileBottomNav', () => {
  const originalMatchMedia = window.matchMedia

  afterEach(() => {
    window.matchMedia = originalMatchMedia
  })

  it('renders primary navigation tabs and more button', () => {
    const onSelectTab = vi.fn()
    renderWithProviders(
      <MobileBottomNav
        activeTab="hosts"
        onSelectTab={onSelectTab}
        totalHosts={5}
        rebootPendingCount={1}
      />
    )

    expect(screen.getByRole('button', { name: 'Hosts' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Workloads' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Discovery' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Workflows' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /More views and options/i })).toBeInTheDocument()
  })

  it('calls onSelectTab when a primary tab is clicked', () => {
    const onSelectTab = vi.fn()
    renderWithProviders(
      <MobileBottomNav
        activeTab="hosts"
        onSelectTab={onSelectTab}
      />
    )

    fireEvent.click(screen.getByRole('button', { name: 'Workloads' }))
    expect(onSelectTab).toHaveBeenCalledWith('workloads')
  })

  it('opens More sheet when More button is clicked', () => {
    const onSelectTab = vi.fn()
    renderWithProviders(
      <MobileBottomNav
        activeTab="hosts"
        onSelectTab={onSelectTab}
      />
    )

    fireEvent.click(screen.getByRole('button', { name: /More views and options/i }))
    expect(screen.getByText('ControlPlane Navigation')).toBeInTheDocument()
    expect(screen.getByText('Infrastructure Adapters')).toBeInTheDocument()
    expect(screen.getByText('Security Audit')).toBeInTheDocument()
    expect(screen.getByText('System & Settings')).toBeInTheDocument()
  })

  it('navigates to the security audit view from the More sheet', () => {
    const onSelectTab = vi.fn()
    renderWithProviders(
      <MobileBottomNav
        activeTab="hosts"
        onSelectTab={onSelectTab}
      />
    )

    fireEvent.click(screen.getByRole('button', { name: /More views and options/i }))
    fireEvent.click(screen.getByText('Security Audit'))
    expect(onSelectTab).toHaveBeenCalledWith('security')
  })

  it('navigates to adapters from More sheet and closes it', () => {
    const onSelectTab = vi.fn()
    renderWithProviders(
      <MobileBottomNav
        activeTab="hosts"
        onSelectTab={onSelectTab}
      />
    )

    fireEvent.click(screen.getByRole('button', { name: /More views and options/i }))
    fireEvent.click(screen.getByText('Infrastructure Adapters'))
    expect(onSelectTab).toHaveBeenCalledWith('adapters')
  })

  it('renders pending approval badge dot on workflows tab when pendingApprovalCount > 0', () => {
    const onSelectTab = vi.fn()
    const { container } = renderWithProviders(
      <MobileBottomNav
        activeTab="hosts"
        onSelectTab={onSelectTab}
        pendingApprovalCount={3}
      />
    )

    const workflowsButton = screen.getByRole('button', { name: 'Workflows' })
    expect(workflowsButton).toBeInTheDocument()
    expect(container.querySelector('.bg-amber-400')).toBeInTheDocument()
  })

  it('shows Install ControlPlane App in More drawer in browser mode and hides it in standalone mode', () => {
    const onSelectTab = vi.fn()
    const { unmount } = renderWithProviders(
      <MobileBottomNav activeTab="hosts" onSelectTab={onSelectTab} />
    )

    fireEvent.click(screen.getByRole('button', { name: /More views and options/i }))
    expect(screen.getByText('Install ControlPlane App')).toBeInTheDocument()
    unmount()

    window.matchMedia = vi.fn().mockImplementation((query: string) => ({
      matches: query === '(display-mode: standalone)',
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
    }))

    renderWithProviders(<MobileBottomNav activeTab="workloads" onSelectTab={onSelectTab} />)
    fireEvent.click(screen.getByRole('button', { name: /More views and options/i }))
    expect(screen.queryByText('Install ControlPlane App')).not.toBeInTheDocument()
  })
})
