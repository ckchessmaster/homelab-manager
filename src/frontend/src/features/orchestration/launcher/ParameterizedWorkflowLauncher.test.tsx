import { render, screen, fireEvent, waitFor } from '@testing-library/react'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { ParameterizedWorkflowLauncher } from './ParameterizedWorkflowLauncher'
import { startTemporalWorkflow } from '../../../api/temporal'
import { createJob } from '../../../api/jobs'
import type { Host } from '../../../api/hosts'

vi.mock('@tanstack/react-query', () => ({
  useQueryClient: () => ({ invalidateQueries: vi.fn() }),
}))

vi.mock('../../../api/temporal', () => ({
  startTemporalWorkflow: vi.fn(),
}))

vi.mock('../../../api/jobs', () => ({
  createJob: vi.fn(),
}))

vi.mock('../useJobs', () => ({
  useActiveJobsByHost: () => new Map(),
}))

const host: Host = {
  id: 'host-1',
  hostname: 'node-alpha',
  ipAddress: '192.168.1.50',
  osFamily: 'ubuntu',
  targetType: 'generic',
  agent: {
    installed: true,
    pendingReboot: false,
    upgradablePackagesCount: 0,
    isOnline: true,
  },
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
}

function renderLauncher(onWorkflowLaunched = vi.fn(), onClose = vi.fn()) {
  const result = render(
    <ParameterizedWorkflowLauncher
      isOpen
      onClose={onClose}
      initialHost={host}
      availableHosts={[host]}
      onWorkflowLaunched={onWorkflowLaunched}
    />
  )
  return { ...result, onWorkflowLaunched, onClose }
}

describe('ParameterizedWorkflowLauncher health probe wiring', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(startTemporalWorkflow).mockResolvedValue({
      workflowId: 'wf-1',
      jobId: 'job-1',
      hostId: 'host-1',
    })
    vi.mocked(createJob).mockResolvedValue({
      id: 'job-legacy',
      targetHostId: 'host-1',
      status: 'Pending',
      initiatedBy: 'Operator',
    })
  })

  it('renders the editable synthetic probe editor in Full OS Upgrade mode', () => {
    renderLauncher()

    expect(screen.getByText('Post-Upgrade Synthetic Health Probes')).toBeInTheDocument()
    // SSH probe is seeded from the selected host IP.
    expect(screen.getByText('tcp://192.168.1.50:22')).toBeInTheDocument()
  })

  it('hides the probe editor and explains why in Safe Reboot mode', () => {
    renderLauncher()

    fireEvent.click(screen.getByRole('button', { name: /Safe Reboot/ }))

    // The editor (and its quick-add presets) must not be offered in reboot mode,
    // because probeUrls are silently ignored by the legacy safe-reboot launch path.
    expect(screen.queryByText('Post-Upgrade Synthetic Health Probes')).not.toBeInTheDocument()
    expect(screen.queryByText('Quick-Add Presets')).not.toBeInTheDocument()
    expect(screen.getByText(/probe configuration is not used in this mode/i)).toBeInTheDocument()
  })

  it('restores the probe editor when switching back to upgrade mode', () => {
    renderLauncher()

    fireEvent.click(screen.getByRole('button', { name: /Safe Reboot/ }))
    expect(screen.queryByText('Post-Upgrade Synthetic Health Probes')).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: /Full OS Upgrade/ }))
    expect(screen.getByText('Post-Upgrade Synthetic Health Probes')).toBeInTheDocument()
  })

  it('passes probeUrls to the Temporal workflow on upgrade launch', async () => {
    const { onWorkflowLaunched } = renderLauncher()

    fireEvent.click(screen.getByRole('button', { name: /Execute Workflow DAG/ }))

    await waitFor(() => expect(onWorkflowLaunched).toHaveBeenCalled())
    expect(startTemporalWorkflow).toHaveBeenCalledWith(
      expect.objectContaining({
        hostId: 'host-1',
        probeUrls: ['tcp://192.168.1.50:22'],
      })
    )
    expect(createJob).not.toHaveBeenCalled()
  })

  it('launches the legacy safe-reboot pipeline in reboot mode without probe URLs', async () => {
    const { onWorkflowLaunched } = renderLauncher()

    fireEvent.click(screen.getByRole('button', { name: /Safe Reboot/ }))
    fireEvent.click(screen.getByRole('button', { name: /Execute Workflow DAG/ }))

    await waitFor(() => expect(onWorkflowLaunched).toHaveBeenCalled())
    expect(createJob).toHaveBeenCalledWith('host-1', 'safe-reboot-verify')
    expect(startTemporalWorkflow).not.toHaveBeenCalled()
  })
})