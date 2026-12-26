import { render, screen, fireEvent, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { CloudflareSnapshotsDrawer } from './CloudflareSnapshotsDrawer'
import * as cloudflareApi from '../../api/cloudflare'

vi.mock('../auth/useAuthUser', () => ({
  useAuthUser: () => ({
    isAuthenticated: true,
    isAdmin: true,
    isOperator: true,
    isViewer: true,
    authMode: 'api_key',
  }),
}))

vi.mock('../../api/cloudflare', async () => {
  const actual = await vi.importActual<typeof cloudflareApi>('../../api/cloudflare')
  return {
    ...actual,
    fetchCloudflareSnapshots: vi.fn(),
    previewCloudflareRestore: vi.fn(),
    restoreCloudflareSnapshot: vi.fn(),
    diffCloudflareSnapshots: vi.fn(),
  }
})

describe('CloudflareSnapshotsDrawer', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(cloudflareApi.fetchCloudflareSnapshots).mockResolvedValue([
      {
        id: 'snap-1',
        zoneId: 'zone-1',
        trigger: 'scheduled',
        capturedAt: '2026-12-26T10:00:00Z',
        recordCount: 2,
        contentHash: 'abcdef1234567890',
        sslMode: 'strict',
      },
    ])
    vi.mocked(cloudflareApi.previewCloudflareRestore).mockResolvedValue({
      zoneId: 'zone-1',
      snapshotId: 'snap-1',
      snapshotCapturedAt: '2026-12-26T10:00:00Z',
      totalOperations: 1,
      diff: {
        zoneId: 'zone-1',
        fromLabel: 'live',
        toLabel: 'snapshot',
        added: [
          {
            recordKey: 'A|app.example.com',
            name: 'app.example.com',
            type: 'A',
            after: {
              id: 'r1',
              name: 'app.example.com',
              type: 'A',
              content: '203.0.113.10',
              ttl: 1,
              proxied: true,
              proxiable: true,
            },
            changes: [],
          },
        ],
        removed: [],
        modified: [],
        zoneStateDiff: { sslModeBefore: 'strict', sslModeAfter: 'strict' },
      },
    })
    vi.mocked(cloudflareApi.restoreCloudflareSnapshot).mockResolvedValue({
      zoneId: 'zone-1',
      snapshotId: 'snap-1',
      createdCount: 1,
      updatedCount: 0,
      deletedCount: 0,
      errors: [],
      initiatedBy: 'admin',
    })
  })

  it('loads restore preview with checkboxes and applies DNS-only restore', async () => {
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    render(
      <QueryClientProvider client={qc}>
        <CloudflareSnapshotsDrawer open zoneId="zone-1" zoneName="example.com" onClose={() => {}} />
      </QueryClientProvider>
    )

    await waitFor(() => {
      expect(screen.getByText('Preview Restore')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('button', { name: /Preview Restore/i }))
    await waitFor(() => {
      expect(screen.getByText(/Restore Preview/i)).toBeInTheDocument()
    })
    expect(screen.getByText(/app\.example\.com/)).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: /Apply Restore/i }))
    await waitFor(() => {
      expect(cloudflareApi.restoreCloudflareSnapshot).toHaveBeenCalledWith(
        'zone-1',
        'snap-1',
        { includeRecordKeys: ['A|app.example.com'], deleteAdditions: true }
      )
    })
  })
})
