import { render, screen, fireEvent } from '@testing-library/react'
import { describe, it, expect, vi } from 'vitest'
import { HostMobileCardList } from './HostMobileCardList'
import type { Host, ProxmoxPowerAction } from '../../api/hosts'

describe('HostMobileCardList', () => {
  const mockHost: Host = {
    id: 'host-1',
    hostname: 'k8s-node-01',
    friendlyName: 'Kubernetes Worker',
    ipAddress: '192.168.1.100',
    osFamily: 'linux_ubuntu',
    targetType: 'baremetal',
    agent: {
      installed: true,
      version: '1.2.0',
      lastSeenAt: new Date().toISOString(),
      pendingReboot: true,
      upgradablePackagesCount: 5,
    },
    createdAt: '2026-01-01',
    updatedAt: '2026-01-01',
  }

  it('renders host cards with hostname, friendly name, IP and badges', () => {
    const onInspect = vi.fn()
    const onToggleSelect = vi.fn()

    render(
      <HostMobileCardList
        hosts={[mockHost]}
        selectedHostIds={new Set()}
        onToggleSelect={onToggleSelect}
        onInspect={onInspect}
        onEdit={vi.fn()}
        onDelete={vi.fn()}
        onReboot={vi.fn()}
        onOpenTerminal={vi.fn()}
        onTriggerUpdate={vi.fn()}
        onOpenSnapshots={vi.fn()}
        onViewDag={vi.fn()}
        activeJobsByHost={new Map()}
        copiedIp={null}
        onCopyIp={vi.fn()}
        isAdmin={true}
        isOperator={true}
      />
    )

    expect(screen.getByText('k8s-node-01')).toBeInTheDocument()
    expect(screen.getByText('Kubernetes Worker')).toBeInTheDocument()
    expect(screen.getByText('192.168.1.100')).toBeInTheDocument()
    expect(screen.getByText(/Ubuntu/i)).toBeInTheDocument()
    expect(screen.getByText(/Reboot/i)).toBeInTheDocument()
  })

  it('triggers onInspect when card is clicked', () => {
    const onInspect = vi.fn()

    render(
      <HostMobileCardList
        hosts={[mockHost]}
        selectedHostIds={new Set()}
        onToggleSelect={vi.fn()}
        onInspect={onInspect}
        onEdit={vi.fn()}
        onDelete={vi.fn()}
        onReboot={vi.fn()}
        onOpenTerminal={vi.fn()}
        onTriggerUpdate={vi.fn()}
        onOpenSnapshots={vi.fn()}
        onViewDag={vi.fn()}
        activeJobsByHost={new Map()}
        copiedIp={null}
        onCopyIp={vi.fn()}
        isAdmin={true}
        isOperator={true}
      />
    )

    fireEvent.click(screen.getByText('k8s-node-01'))
    expect(onInspect).toHaveBeenCalledWith(mockHost)
  })

  it('toggles selection when checkbox is clicked without triggering card inspect', () => {
    const onInspect = vi.fn()
    const onToggleSelect = vi.fn()

    render(
      <HostMobileCardList
        hosts={[mockHost]}
        selectedHostIds={new Set()}
        onToggleSelect={onToggleSelect}
        onInspect={onInspect}
        onEdit={vi.fn()}
        onDelete={vi.fn()}
        onReboot={vi.fn()}
        onOpenTerminal={vi.fn()}
        onTriggerUpdate={vi.fn()}
        onOpenSnapshots={vi.fn()}
        onViewDag={vi.fn()}
        activeJobsByHost={new Map()}
        copiedIp={null}
        onCopyIp={vi.fn()}
        isAdmin={true}
        isOperator={true}
      />
    )

    const checkbox = screen.getByRole('checkbox', { name: /Select k8s-node-01/i })
    fireEvent.click(checkbox)
    expect(onToggleSelect).toHaveBeenCalledWith('host-1')
    expect(onInspect).not.toHaveBeenCalled()
  })

  // ---------- Proxmox guest power management ----------

  const stoppedProxmoxVm: Host = {
    id: 'host-px-vm',
    hostname: 'lab-worker-offline',
    ipAddress: '192.168.1.109',
    osFamily: 'linux_debian',
    targetType: 'proxmox_qemu',
    proxmox: { node: 'proxmox', vmid: 109, status: 'stopped' },
    agent: { installed: false, pendingReboot: false, upgradablePackagesCount: 0 },
    createdAt: '2026-01-01',
    updatedAt: '2026-01-01',
  }

  const runningProxmoxLxc: Host = {
    id: 'host-px-lxc',
    hostname: 'pihole-dns',
    ipAddress: '192.168.1.201',
    osFamily: 'linux_alpine',
    targetType: 'proxmox_lxc',
    proxmox: { node: 'proxmox', vmid: 201, status: 'running' },
    agent: { installed: true, pendingReboot: false, upgradablePackagesCount: 0 },
    createdAt: '2026-01-01',
    updatedAt: '2026-01-01',
  }

  function renderCards(
    hosts: Host[],
    overrides: {
      isOperator?: boolean
      onProxmoxPower?: (host: Host, action: ProxmoxPowerAction) => void
    } = {}
  ) {
    const { isOperator = true, onProxmoxPower } = overrides
    return render(
      <HostMobileCardList
        hosts={hosts}
        selectedHostIds={new Set()}
        onToggleSelect={vi.fn()}
        onInspect={vi.fn()}
        onEdit={vi.fn()}
        onDelete={vi.fn()}
        onReboot={vi.fn()}
        onOpenTerminal={vi.fn()}
        onTriggerUpdate={vi.fn()}
        onOpenSnapshots={vi.fn()}
        onViewDag={vi.fn()}
        activeJobsByHost={new Map()}
        copiedIp={null}
        onCopyIp={vi.fn()}
        isAdmin={isOperator}
        isOperator={isOperator}
        onProxmoxPower={onProxmoxPower}
      />
    )
  }

  it('shows the Stopped badge and a Start VM action for stopped Proxmox guests (Operator)', () => {
    const onProxmoxPower = vi.fn()
    const onInspect = vi.fn()
    render(
      <HostMobileCardList
        hosts={[stoppedProxmoxVm]}
        selectedHostIds={new Set()}
        onToggleSelect={vi.fn()}
        onInspect={onInspect}
        onEdit={vi.fn()}
        onDelete={vi.fn()}
        onReboot={vi.fn()}
        onOpenTerminal={vi.fn()}
        onTriggerUpdate={vi.fn()}
        onOpenSnapshots={vi.fn()}
        onViewDag={vi.fn()}
        activeJobsByHost={new Map()}
        copiedIp={null}
        onCopyIp={vi.fn()}
        isAdmin={true}
        isOperator={true}
        onProxmoxPower={onProxmoxPower}
      />
    )

    // Stopped badge renders even though vitals are null for the offline guest.
    expect(screen.getByText('Stopped')).toBeInTheDocument()

    const startButton = screen.getByTestId(`start-proxmox-${stoppedProxmoxVm.id}`)
    expect(startButton).toHaveTextContent('Start VM')
    fireEvent.click(startButton)
    expect(onProxmoxPower).toHaveBeenCalledWith(stoppedProxmoxVm, 'start')
    // Power-on must not bubble into the card's inspect handler.
    expect(onInspect).not.toHaveBeenCalled()
  })

  it('hides the Start VM action from non-Operator viewers', () => {
    renderCards([stoppedProxmoxVm], { isOperator: false, onProxmoxPower: vi.fn() })
    expect(screen.getByText('Stopped')).toBeInTheDocument()
    expect(
      screen.queryByTestId(`start-proxmox-${stoppedProxmoxVm.id}`)
    ).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Start VM/i })).not.toBeInTheDocument()
  })

  it('omits Hard Reset from the Proxmox power menu for LXC containers', () => {
    renderCards([runningProxmoxLxc], { onProxmoxPower: vi.fn() })

    fireEvent.click(screen.getByLabelText('Actions for pihole-dns'))

    expect(screen.getByRole('menuitem', { name: /Start Guest/i })).toBeInTheDocument()
    expect(screen.getByRole('menuitem', { name: /Graceful Shutdown/i })).toBeInTheDocument()
    expect(screen.getByRole('menuitem', { name: /Graceful Reboot/i })).toBeInTheDocument()
    expect(screen.getByRole('menuitem', { name: /Force Stop/i })).toBeInTheDocument()
    // Hard reset is QEMU-only — never offered for LXC.
    expect(screen.queryByRole('menuitem', { name: /Hard Reset/i })).not.toBeInTheDocument()
  })

  it('offers Hard Reset in the Proxmox power menu for QEMU guests', () => {
    renderCards([{ ...stoppedProxmoxVm, proxmox: { node: 'proxmox', vmid: 109, status: 'running' } }], {
      onProxmoxPower: vi.fn(),
    })

    fireEvent.click(screen.getByLabelText('Actions for lab-worker-offline'))

    expect(screen.getByRole('menuitem', { name: /Hard Reset \(QEMU\)/i })).toBeInTheDocument()
  })
})
