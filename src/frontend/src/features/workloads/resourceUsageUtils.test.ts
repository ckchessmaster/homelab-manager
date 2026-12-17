import { describe, expect, it } from 'vitest'
import {
  formatCpuMillis,
  formatMemoryBytes,
  getUtilizationPercent,
  getUtilizationTone,
  hasAnyResourceData,
} from './resourceUsageUtils'

describe('resourceUsageUtils', () => {
  it('formats CPU millicores and whole cores with graceful null fallback', () => {
    expect(formatCpuMillis(null)).toBe('—')
    expect(formatCpuMillis(undefined)).toBe('—')
    expect(formatCpuMillis(0)).toBe('0m')
    expect(formatCpuMillis(45)).toBe('45m')
    expect(formatCpuMillis(999)).toBe('999m')
    expect(formatCpuMillis(1000)).toBe('1.00 cores')
    expect(formatCpuMillis(1550)).toBe('1.55 cores')
  })

  it('formats memory bytes across units with graceful null fallback', () => {
    expect(formatMemoryBytes(null)).toBe('—')
    expect(formatMemoryBytes(undefined)).toBe('—')
    expect(formatMemoryBytes(0)).toBe('0 MiB')
    expect(formatMemoryBytes(512 * 1024)).toBe('512 KiB')
    expect(formatMemoryBytes(64 * 1024 * 1024)).toBe('64.0 MiB')
    expect(formatMemoryBytes(256 * 1024 * 1024)).toBe('256 MiB')
    expect(formatMemoryBytes(2 * 1024 * 1024 * 1024)).toBe('2.00 GiB')
  })

  it('computes clamped utilization percentages and semantic tones', () => {
    expect(getUtilizationPercent(null, 500)).toBeNull()
    expect(getUtilizationPercent(100, null)).toBeNull()
    expect(getUtilizationPercent(100, 0)).toBeNull()
    expect(getUtilizationPercent(250, 500)).toBe(50)
    expect(getUtilizationPercent(750, 500)).toBe(100)

    expect(getUtilizationTone(50, 'cpu').barClass).toContain('sky')
    expect(getUtilizationTone(50, 'memory').barClass).toContain('emerald')
    expect(getUtilizationTone(75, 'cpu').barClass).toContain('amber')
    expect(getUtilizationTone(95, 'memory').barClass).toContain('rose')
  })

  it('detects whether any resource usage or limit data is present', () => {
    expect(hasAnyResourceData({})).toBe(false)
    expect(hasAnyResourceData({ cpuUsageMillis: null, memoryUsageBytes: null })).toBe(false)
    expect(hasAnyResourceData({ cpuUsageMillis: 0 })).toBe(true)
    expect(hasAnyResourceData({ memoryLimitBytes: 1024 })).toBe(true)
  })
})
