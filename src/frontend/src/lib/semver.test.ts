import { describe, expect, it } from 'vitest'
import { compareSemver, isNewerVersion } from './semver'

describe('semver', () => {
  it('compares standard versions and strips v prefix and build metadata', () => {
    expect(compareSemver('1.17.11', '1.13.1')).toBe(1)
    expect(compareSemver('1.13.1', '1.17.11')).toBe(-1)
    expect(compareSemver('v1.17.11', '1.17.11')).toBe(0)
    expect(compareSemver('1.17.15+build.1', '1.17.15+build.2')).toBe(0)
  })

  it('handles prerelease precedence', () => {
    expect(compareSemver('1.17.15-rc.1', '1.17.15')).toBe(-1)
    expect(compareSemver('1.17.15-alpha.2', '1.17.15-alpha.10')).toBe(-1)
  })

  it('orders by the 4th segment (revision) instead of discarding it', () => {
    expect(compareSemver('1.2.3.1', '1.2.3.2')).toBe(-1)
    expect(compareSemver('1.2.3.2', '1.2.3.1')).toBe(1)
    expect(compareSemver('1.2.3.10', '1.2.3.9')).toBe(1)
    expect(compareSemver('1.2.3', '1.2.3.0')).toBe(0)
    expect(compareSemver('1.2.3.1', '1.2.3')).toBe(1)
    expect(compareSemver('1.2.3.1-rc.1', '1.2.3.2')).toBe(-1)
  })

  it('returns null for invalid versions', () => {
    expect(compareSemver('dev', '1.17.15')).toBeNull()
    expect(compareSemver('1.2', '1.2.0')).toBeNull()
    expect(compareSemver('1.2.3.x', '1.2.3.1')).toBeNull()
  })

  it('enforces strict newer check in isNewerVersion', () => {
    expect(isNewerVersion('1.17.15', '1.17.11')).toBe(true)
    expect(isNewerVersion('1.13.1', '1.17.11')).toBe(false)
    expect(isNewerVersion('1.17.11', '1.17.11')).toBe(false)
    expect(isNewerVersion(null, '1.17.11')).toBe(false)
  })
})
