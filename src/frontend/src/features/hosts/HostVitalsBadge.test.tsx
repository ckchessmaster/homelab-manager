import { render, screen } from '@testing-library/react'
import { describe, it, expect } from 'vitest'
import { HostVitalsBadge } from './HostVitalsBadge'

describe('HostVitalsBadge', () => {
  it('renders compact GPU utilization when present', () => {
    render(
      <HostVitalsBadge
        mode="compact"
        vitals={{
          cpuUsagePct: 24.5,
          memoryUsagePct: 51.2,
          gpuUsagePct: 68.0,
          gpuMemoryUsagePct: 40.0,
          gpuTemperatureCelsius: 55.0,
          gpus: [
            {
              index: 0,
              name: 'GRID T4-2Q',
              utilizationPct: 68.0,
            },
          ],
        }}
      />
    )

    expect(screen.getByText('CPU')).toBeInTheDocument()
    expect(screen.getByText('25%')).toBeInTheDocument()
    expect(screen.getByText('GPU')).toBeInTheDocument()
    expect(screen.getByText('68%')).toBeInTheDocument()
  })

  it('renders compact VRAM percentage when GPU only reports memory usage', () => {
    render(
      <HostVitalsBadge
        mode="compact"
        vitals={{
          cpuUsagePct: 10.4,
          memoryUsagePct: 24.7,
          gpuMemoryUsagePct: 34.2,
          gpus: [
            {
              index: 0,
              name: 'GRID T4-2Q',
              memoryUsedMB: 1269,
              memoryTotalMB: 3712,
            },
          ],
        }}
      />
    )

    expect(screen.getByText('VRAM')).toBeInTheDocument()
    expect(screen.getByText('34%')).toBeInTheDocument()
  })

  it('renders detailed GPU vitals with VRAM, temp, and power', () => {
    render(
      <HostVitalsBadge
        mode="detailed"
        vitals={{
          cpuUsagePct: 12.3,
          memoryUsagePct: 40.0,
          diskFreePct: 72.5,
          gpuUsagePct: 42.0,
          gpus: [
            {
              index: 0,
              name: 'NVIDIA GeForce RTX 3090',
              vendor: 'NVIDIA',
              utilizationPct: 42,
              memoryUsedMB: 8192,
              memoryTotalMB: 24576,
              temperatureCelsius: 58,
              powerDrawWatts: 185,
            },
          ],
        }}
      />
    )

    expect(screen.getByText('GPU (1)')).toBeInTheDocument()
    expect(screen.getByText('NVIDIA GeForce RTX 3090')).toBeInTheDocument()
    expect(screen.getByText('42%')).toBeInTheDocument()
    expect(screen.getByText('8.0 / 24.0 GB')).toBeInTheDocument()
    expect(screen.getByText('58°C')).toBeInTheDocument()
    expect(screen.getByText('185W')).toBeInTheDocument()
  })
})
