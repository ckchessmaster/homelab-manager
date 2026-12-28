import { fireEvent, render, screen } from '@testing-library/react'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { ClusterEventsDock } from './ClusterEventsDock'

const mockUseClusterEvents = vi.fn()

vi.mock('./useWorkloads', () => ({
  useClusterEvents: (...args: unknown[]) => mockUseClusterEvents(...args),
}))

describe('ClusterEventsDock', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    mockUseClusterEvents.mockReturnValue({
      data: [],
      isLoading: false,
      isFetching: false,
      refetch: vi.fn(),
    })
  })

  it('uses slow polling when collapsed, fast 5s polling when expanded, and disables when inactive', () => {
    const { rerender } = render(<ClusterEventsDock clusterId="c1" isActive={true} />)

    // Collapsed + active => 30s polling
    expect(mockUseClusterEvents).toHaveBeenLastCalledWith('c1', undefined, undefined, true, 30000)

    // Expand => 5s polling
    fireEvent.click(screen.getByText('Cluster Events Stream'))
    expect(mockUseClusterEvents).toHaveBeenLastCalledWith('c1', undefined, undefined, true, 5000)

    // Inactive => disabled & no polling
    rerender(<ClusterEventsDock clusterId="c1" isActive={false} />)
    expect(mockUseClusterEvents).toHaveBeenLastCalledWith('c1', undefined, undefined, false, false)
  })
})
