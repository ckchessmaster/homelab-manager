import { render, screen } from '@testing-library/react'
import { describe, it, expect } from 'vitest'
import {
  SecuritySeverityBadge,
  AssetSecurityBadges,
} from './SecuritySeverityBadge'
import type { SecurityAssetSummaryDto, SecuritySeverity } from '../../api/security'

const SEVERITIES: SecuritySeverity[] = ['Critical', 'High', 'Medium', 'Low', 'Unknown']

function makeSummary(overrides: Partial<SecurityAssetSummaryDto> = {}): SecurityAssetSummaryDto {
  return {
    assetType: 'host',
    assetId: 'host-1',
    assetName: 'node-01',
    criticalCount: 0,
    highCount: 0,
    mediumCount: 0,
    lowCount: 0,
    totalOpen: 0,
    fixAvailableCount: 0,
    lastScanAt: null,
    ...overrides,
  }
}

describe('SecuritySeverityBadge', () => {
  it('renders the full severity label in standalone size', () => {
    render(<SecuritySeverityBadge severity="Critical" />)
    const badge = screen.getByLabelText(/Critical severity/i)
    expect(badge).toBeInTheDocument()
    expect(badge).toHaveTextContent('Critical')
    expect(badge).toHaveAttribute('data-severity', 'Critical')
  })

  it('renders an accessible label for every severity level', () => {
    for (const severity of SEVERITIES) {
      const { unmount } = render(<SecuritySeverityBadge severity={severity} />)
      expect(screen.getByLabelText(new RegExp(`${severity} severity`, 'i'))).toBeInTheDocument()
      unmount()
    }
  })

  it('includes the count in the accessible label when provided', () => {
    render(<SecuritySeverityBadge severity="High" count={7} />)
    expect(screen.getByLabelText(/High severity, count 7/i)).toBeInTheDocument()
  })

  it('applies semantic severity color classes', () => {
    const { container: criticalContainer } = render(<SecuritySeverityBadge severity="Critical" />)
    expect(criticalContainer.querySelector('.border-rose-800\\/60')).toBeInTheDocument()

    const { container: highContainer } = render(<SecuritySeverityBadge severity="High" />)
    expect(highContainer.querySelector('.border-orange-800\\/60')).toBeInTheDocument()

    const { container: unknownContainer } = render(<SecuritySeverityBadge severity="Unknown" />)
    expect(unknownContainer.querySelector('.border-zinc-700\\/60')).toBeInTheDocument()
  })

  it('inline size renders the compact abbreviation chip', () => {
    render(<SecuritySeverityBadge severity="Critical" size="inline" />)
    const badge = screen.getByLabelText(/Critical severity/i)
    expect(badge).toHaveTextContent('C')
    expect(badge.className).toContain('text-[10px]')
  })
})

describe('AssetSecurityBadges', () => {
  it('renders nothing when the summary is missing or has no open findings', () => {
    const { container } = render(
      <>
        <AssetSecurityBadges summary={undefined} />
        <AssetSecurityBadges summary={makeSummary()} />
      </>
    )
    expect(container.querySelector('[data-testid="asset-security-badges"]')).toBeNull()
  })

  it('renders critical and high count badges', () => {
    render(
      <AssetSecurityBadges
        summary={makeSummary({ criticalCount: 2, highCount: 3, totalOpen: 5 })}
      />
    )
    expect(screen.getByLabelText('2 critical security findings')).toHaveTextContent('2')
    expect(screen.getByLabelText('3 high security findings')).toHaveTextContent('3')
  })

  it('falls back to a single total badge when only medium/low findings exist', () => {
    render(
      <AssetSecurityBadges
        summary={makeSummary({ mediumCount: 2, lowCount: 1, totalOpen: 3 })}
      />
    )
    expect(screen.getByLabelText('3 open security findings')).toBeInTheDocument()
    expect(screen.queryByLabelText(/critical security findings/i)).not.toBeInTheDocument()
  })
})