import { render, screen } from '@testing-library/react'
import { describe, it, expect } from 'vitest'
import { OsBadge, AgentStatusBadge, RebootBadge, UpdatesBadge, TargetTypeBadge, HardwareHealthBadge, WindowsLicenseBadge } from './HostStatusBadge'
import type { WindowsLicenseSummary } from '../../api/hosts'

describe('HostStatusBadge Primitives', () => {
  it('renders OsBadge for different OS families', () => {
    const { rerender } = render(<OsBadge osFamily="linux_debian" />)
    expect(screen.getByText('Debian')).toBeInTheDocument()

    rerender(<OsBadge osFamily="linux_ubuntu" />)
    expect(screen.getByText('Ubuntu')).toBeInTheDocument()

    rerender(<OsBadge osFamily="windows" />)
    expect(screen.getByText('Windows')).toBeInTheDocument()
  })

  it('renders TargetTypeBadge correctly', () => {
    const { rerender } = render(<TargetTypeBadge type="baremetal" />)
    expect(screen.getByText('Bare-Metal')).toBeInTheDocument()

    rerender(<TargetTypeBadge type="proxmox_qemu" />)
    expect(screen.getByText('Proxmox VM')).toBeInTheDocument()

    rerender(<TargetTypeBadge type="proxmox_lxc" />)
    expect(screen.getByText('Proxmox LXC')).toBeInTheDocument()
  })

  it('renders AgentStatusBadge online with version and outdated notification', () => {
    render(
      <AgentStatusBadge
        agent={{
          installed: true,
          version: '1.2.0',
          lastSeenAt: new Date().toISOString(),
          pendingReboot: false,
          upgradablePackagesCount: 0,
        }}
        targetVersion="1.4.1"
      />
    )

    expect(screen.getByText(/Online/i)).toBeInTheDocument()
    expect(screen.getByText(/v1\.4\.1 avail/i)).toBeInTheDocument()
  })

  it('renders RebootBadge only when pending is true', () => {
    const { rerender } = render(<RebootBadge pending={false} />)
    expect(screen.queryByText(/Reboot Pending/i)).not.toBeInTheDocument()

    rerender(<RebootBadge pending={true} />)
    expect(screen.getByText(/Reboot Pending/i)).toBeInTheDocument()
  })

  it('renders UpdatesBadge with proper pluralization', () => {
    const { rerender } = render(<UpdatesBadge count={1} />)
    expect(screen.getByText('1 update')).toBeInTheDocument()

    rerender(<UpdatesBadge count={4} />)
    expect(screen.getByText('4 updates')).toBeInTheDocument()

    rerender(<UpdatesBadge count={0} />)
    expect(screen.queryByText(/update/i)).not.toBeInTheDocument()
  })

  it('renders HardwareHealthBadge for Ok, Warning, and Critical', () => {
    const { rerender } = render(<HardwareHealthBadge status="Ok" />)
    expect(screen.getByText('Hardware OK')).toBeInTheDocument()

    rerender(<HardwareHealthBadge status="Warning" alerts={['Disk /dev/sda elevated temp: 58°C']} />)
    expect(screen.getByText(/Hardware Warning/i)).toBeInTheDocument()
    expect(screen.getByText(/1/i)).toBeInTheDocument()

    rerender(<HardwareHealthBadge status="Critical" alerts={['Disk /dev/sda SMART failed', 'PSU redundancy lost']} />)
    expect(screen.getByText(/Hardware Critical/i)).toBeInTheDocument()
    expect(screen.getByText(/2/i)).toBeInTheDocument()

    rerender(<HardwareHealthBadge status={null} />)
    expect(screen.queryByText(/Hardware/i)).not.toBeInTheDocument()
  })

  it('renders WindowsLicenseBadge across evaluation states', () => {
    const healthyLicense: WindowsLicenseSummary = {
      isEvaluation: true,
      edition: 'Windows Server 2022 Standard Evaluation',
      licenseStatus: 'OOBGrace',
      gracePeriodMinutes: 259200,
      daysRemaining: 180,
      hoursRemaining: 4320,
      expirationDate: new Date(Date.now() + 180 * 86400000).toISOString(),
      rearmsRemaining: 5,
      isExpiringSoon: false,
      isCritical: false,
      collectedAt: new Date().toISOString(),
    }

    const { rerender } = render(<WindowsLicenseBadge license={healthyLicense} />)
    expect(screen.getByText(/180d eval \(5 rearms left\)/i)).toBeInTheDocument()

    const warningLicense: WindowsLicenseSummary = {
      ...healthyLicense,
      daysRemaining: 10,
      hoursRemaining: 240,
      rearmsRemaining: 2,
      isExpiringSoon: true,
    }
    rerender(<WindowsLicenseBadge license={warningLicense} />)
    expect(screen.getByText(/License Expiring \(10d, 2 rearms left\)/i)).toBeInTheDocument()

    const criticalLicense: WindowsLicenseSummary = {
      ...healthyLicense,
      daysRemaining: 2,
      hoursRemaining: 48,
      rearmsRemaining: 1,
      isExpiringSoon: true,
      isCritical: true,
    }
    rerender(<WindowsLicenseBadge license={criticalLicense} />)
    expect(screen.getByText(/License Expiring \(2d, 1 rearms left\)/i)).toBeInTheDocument()

    const expiredLicense: WindowsLicenseSummary = {
      ...healthyLicense,
      daysRemaining: 0,
      hoursRemaining: 0,
      rearmsRemaining: 0,
      isExpiringSoon: true,
      isCritical: true,
    }
    rerender(<WindowsLicenseBadge license={expiredLicense} />)
    expect(screen.getByText(/License Expired \(0 rearms left\)/i)).toBeInTheDocument()

    rerender(<WindowsLicenseBadge license={null} />)
    expect(screen.queryByText(/rearm/i)).not.toBeInTheDocument()
  })

  const evalBase: WindowsLicenseSummary = {
    isEvaluation: true,
    edition: 'Windows Server 2022 Standard Evaluation',
    licenseStatus: 'OOBGrace',
    gracePeriodMinutes: 146880,
    daysRemaining: 102,
    hoursRemaining: 2448,
    expirationDate: new Date(Date.now() + 102 * 86400000).toISOString(),
    rearmsRemaining: 0,
    isExpiringSoon: false,
    isCritical: false,
    collectedAt: new Date().toISOString(),
  }

  // The WIN-TITA-SERVER false alarm: a verified 0 rearms 102 days from expiry is
  // NOT critical. Only 0 rearms near expiry burns the remaining grace period.
  it('renders a neutral badge for an eval host far from expiry with verified 0 rearms', () => {
    render(<WindowsLicenseBadge license={evalBase} />)
    expect(screen.getByText(/102d eval \(0 rearms left\)/i)).toBeInTheDocument()
    expect(screen.queryByText(/License Expiring/i)).not.toBeInTheDocument()
    expect(screen.queryByText(/License Expired/i)).not.toBeInTheDocument()
  })

  it('renders a critical badge for an eval host near expiry with verified 0 rearms', () => {
    render(<WindowsLicenseBadge license={{ ...evalBase, daysRemaining: 10, hoursRemaining: 240 }} />)
    expect(screen.getByText(/License Expiring \(10d, 0 rearms left\)/i)).toBeInTheDocument()
  })

  it('renders an unknown-rearms badge and surfaces the CIM error in the tooltip', () => {
    render(
      <WindowsLicenseBadge
        license={{ ...evalBase, rearmsRemaining: null, error: 'SoftwareLicensingService query failed: Access is denied.' }}
      />
    )
    expect(screen.getByText(/102d eval \(rearms unknown\)/i)).toBeInTheDocument()

    const badge = screen.getByText(/rearms unknown/i).closest('span[title]')
    expect(badge).not.toBeNull()
    expect(badge!.getAttribute('title')).toContain('SoftwareLicensingService')
  })

  it('renders nothing for a non-evaluation host with 0 rearms', () => {
    render(
      <WindowsLicenseBadge
        license={{ ...evalBase, isEvaluation: false, licenseStatus: 'Licensed', rearmsRemaining: 0 }}
      />
    )
    expect(screen.queryByText(/rearm/i)).not.toBeInTheDocument()
  })

  // An evaluation license whose grace period has fully run out (gracePeriodMinutes 0,
  // daysRemaining 0) is EXPIRED. Gating the alert purely on gracePeriodMinutes > 0 used
  // to render a dead eval license as a neutral badge.
  it('renders a critical badge for an expired evaluation license with zero grace minutes', () => {
    render(
      <WindowsLicenseBadge
        license={{
          ...evalBase,
          gracePeriodMinutes: 0,
          daysRemaining: 0,
          hoursRemaining: 0,
          expirationDate: null,
          rearmsRemaining: 3,
          isExpiringSoon: false,
          isCritical: false,
        }}
      />
    )
    expect(screen.getByText(/License Expired/i)).toBeInTheDocument()
  })

  // The same zero-grace shape on a permanent license stays neutral.
  it('stays neutral for a non-evaluation host with zero grace minutes', () => {
    render(
      <WindowsLicenseBadge
        license={{
          ...evalBase,
          isEvaluation: false,
          licenseStatus: 'Licensed',
          gracePeriodMinutes: 0,
          daysRemaining: 0,
          hoursRemaining: 0,
          expirationDate: null,
          rearmsRemaining: 0,
          isExpiringSoon: false,
          isCritical: false,
        }}
      />
    )
    expect(screen.queryByText(/License Expired/i)).not.toBeInTheDocument()
  })
})
