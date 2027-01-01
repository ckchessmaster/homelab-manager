import { render, screen, fireEvent, waitFor } from '@testing-library/react'
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import type { ComponentProps } from 'react'
import { ConfirmProxmoxPowerModal } from './ConfirmProxmoxPowerModal'
import * as hostsApi from '../../api/hosts'
import type { ProxmoxPowerActionResponse } from '../../api/hosts'

vi.mock('../../api/hosts', async () => {
  const actual = await vi.importActual<typeof import('../../api/hosts')>(
    '../../api/hosts'
  )
  return {
    ...actual,
    executeProxmoxPowerAction: vi.fn(),
  }
})

const powerResponse: ProxmoxPowerActionResponse = {
  hostId: 'host-1',
  hostname: 'lab-worker-offline',
  node: 'pve1',
  vmid: 109,
  vmType: 'qemu',
  action: 'start',
  upid: 'UPID:pve1:00000001:00000001:00000001:qmstart:109:root@pam:',
  initiatedBy: 'operator@test',
  message: 'Proxmox start action accepted.',
}

function baseProps(overrides: Partial<ComponentProps<typeof ConfirmProxmoxPowerModal>> = {}) {
  return {
    open: true,
    onClose: vi.fn(),
    hostId: 'host-1',
    hostname: 'lab-worker-offline',
    node: 'pve1',
    vmid: 109,
    isLxc: false,
    action: 'start' as const,
    onConfirmed: vi.fn(),
    ...overrides,
  }
}

describe('ConfirmProxmoxPowerModal', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('renders nothing when closed', () => {
    render(<ConfirmProxmoxPowerModal {...baseProps({ open: false })} />)
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('shows action-specific copy for start (QEMU)', () => {
    render(<ConfirmProxmoxPowerModal {...baseProps()} />)
    expect(screen.getByRole('dialog')).toBeInTheDocument()
    expect(screen.getByText('Power On Guest')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Start VM/i })).toBeEnabled()
    expect(screen.getByText('lab-worker-offline')).toBeInTheDocument()
    expect(screen.getByText('Node: pve1')).toBeInTheDocument()
    expect(screen.getByText('109')).toBeInTheDocument()
    expect(screen.getByText('QEMU VM')).toBeInTheDocument()
  })

  it('shows action-specific copy for force stop and hard reset', () => {
    const { unmount } = render(<ConfirmProxmoxPowerModal {...baseProps({ action: 'stop' })} />)
    expect(screen.getByText('Immediate Force-Off Warning')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Force Stop/i })).toBeInTheDocument()
    unmount()

    render(<ConfirmProxmoxPowerModal {...baseProps({ action: 'reset' })} />)
    expect(screen.getByText('Hard Reset Warning')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Hard Reset/i })).toBeInTheDocument()
  })

  it('labels the guest as LXC and offers "Start LXC"', () => {
    render(<ConfirmProxmoxPowerModal {...baseProps({ isLxc: true, action: 'start' })} />)
    expect(screen.getByText('LXC')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Start LXC/i })).toBeEnabled()
    expect(screen.queryByText('QEMU VM')).not.toBeInTheDocument()
  })

  it('blocks hard reset for LXC containers (QEMU-only action)', () => {
    render(<ConfirmProxmoxPowerModal {...baseProps({ isLxc: true, action: 'reset' })} />)
    expect(
      screen.getByText(/Hard reset is only supported for QEMU virtual machines/i)
    ).toBeInTheDocument()
    expect(screen.getByTestId('confirm-proxmox-power-submit')).toBeDisabled()
  })

  it('dispatches the power action and reports the 202 response to the caller', async () => {
    vi.mocked(hostsApi.executeProxmoxPowerAction).mockResolvedValue(powerResponse)
    const props = baseProps()
    render(<ConfirmProxmoxPowerModal {...props} />)

    fireEvent.click(screen.getByTestId('confirm-proxmox-power-submit'))

    await waitFor(() => {
      expect(hostsApi.executeProxmoxPowerAction).toHaveBeenCalledWith('host-1', 'start')
      expect(props.onConfirmed).toHaveBeenCalledWith(powerResponse)
      expect(props.onClose).toHaveBeenCalled()
    })
  })

  it('keeps the modal open and surfaces 403 errors visibly', async () => {
    vi.mocked(hostsApi.executeProxmoxPowerAction).mockRejectedValue(
      new Error('403: Operator role required for power actions')
    )
    const props = baseProps()
    render(<ConfirmProxmoxPowerModal {...props} />)

    fireEvent.click(screen.getByTestId('confirm-proxmox-power-submit'))

    await waitFor(() => {
      expect(screen.getByRole('alert')).toHaveTextContent('403: Operator role required')
    })
    expect(props.onClose).not.toHaveBeenCalled()
    expect(props.onConfirmed).not.toHaveBeenCalled()
    // Spinner cleared — the button is actionable again.
    expect(screen.getByTestId('confirm-proxmox-power-submit')).toBeEnabled()
    expect(screen.getByRole('dialog')).toBeInTheDocument()
  })

  it.each([
    ['409', '409: VM 109 is locked (qmlock)'],
    ['502', '502: Proxmox VE upstream unreachable'],
    ['network', 'Failed to fetch'],
  ])('surfaces %s failures without closing the modal', async (_label, message) => {
    vi.mocked(hostsApi.executeProxmoxPowerAction).mockRejectedValue(new Error(message))
    const props = baseProps({ action: 'shutdown' })
    render(<ConfirmProxmoxPowerModal {...props} />)

    fireEvent.click(screen.getByTestId('confirm-proxmox-power-submit'))

    await waitFor(() => {
      expect(screen.getByRole('alert')).toHaveTextContent(message)
    })
    expect(props.onClose).not.toHaveBeenCalled()
  })

  it('resets the error when the action changes but keeps it across host object identity changes', async () => {
    vi.mocked(hostsApi.executeProxmoxPowerAction).mockRejectedValue(new Error('boom-409'))
    const props = baseProps()
    const { rerender } = render(<ConfirmProxmoxPowerModal {...props} />)

    fireEvent.click(screen.getByTestId('confirm-proxmox-power-submit'))
    await waitFor(() => {
      expect(screen.getByRole('alert')).toHaveTextContent('boom-409')
    })

    // Same hostId/action, new hostname string (simulates a 10s list refetch
    // producing a fresh host object) → error must NOT be wiped.
    rerender(<ConfirmProxmoxPowerModal {...props} hostname="lab-worker-offline-2" />)
    expect(screen.getByRole('alert')).toHaveTextContent('boom-409')

    // Action change → transient error resets (keyed on primitives, not refs).
    rerender(<ConfirmProxmoxPowerModal {...props} action="stop" />)
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('disables buttons while submitting', async () => {
    let resolveDispatch: (value: ProxmoxPowerActionResponse) => void = () => {}
    vi.mocked(hostsApi.executeProxmoxPowerAction).mockReturnValue(
      new Promise((resolve) => {
        resolveDispatch = resolve
      })
    )
    const props = baseProps()
    render(<ConfirmProxmoxPowerModal {...props} />)

    fireEvent.click(screen.getByTestId('confirm-proxmox-power-submit'))
    await waitFor(() => {
      expect(screen.getByText(/Dispatching.../i)).toBeInTheDocument()
    })
    expect(screen.getByTestId('confirm-proxmox-power-submit')).toBeDisabled()
    // Cancel is locked while the dispatch is in flight.
    expect(screen.getByRole('button', { name: /^Cancel$/i })).toBeDisabled()

    resolveDispatch(powerResponse)
    await waitFor(() => {
      expect(props.onConfirmed).toHaveBeenCalledWith(powerResponse)
      expect(props.onClose).toHaveBeenCalled()
    })
  })
})