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

  it('surfaces partial restore errors as an alert and notifies parent with error variant', async () => {
    vi.mocked(cloudflareApi.restoreCloudflareSnapshot).mockResolvedValueOnce({
      zoneId: 'zone-1',
      snapshotId: 'snap-1',
      createdCount: 1,
      updatedCount: 0,
      deletedCount: 0,
      errors: ['Delete A stale.example.com: HTTP 403 Forbidden'],
      initiatedBy: 'admin',
    })
    const onRestored = vi.fn()
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    render(
      <QueryClientProvider client={qc}>
        <CloudflareSnapshotsDrawer
          open
          zoneId="zone-1"
          zoneName="example.com"
          onClose={() => {}}
          onRestored={onRestored}
        />
      </QueryClientProvider>
    )

    await waitFor(() => {
      expect(screen.getByText('Preview Restore')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('button', { name: /Preview Restore/i }))
    await waitFor(() => {
      expect(screen.getByText(/Restore Preview/i)).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('button', { name: /Apply Restore/i }))
    await waitFor(() => {
      const alert = screen.getByRole('alert')
      expect(alert).toHaveTextContent('1 error(s)')
      expect(alert).toHaveTextContent('Delete A stale.example.com: HTTP 403 Forbidden')
    })
    expect(screen.queryByRole('status')).not.toBeInTheDocument()
    expect(onRestored).toHaveBeenCalledWith(
      expect.stringContaining('Delete A stale.example.com: HTTP 403 Forbidden'),
      'error'
    )
  })

  it('resets diff, preview, and status state when zoneId changes or drawer reopens', async () => {
    vi.mocked(cloudflareApi.diffCloudflareSnapshots).mockResolvedValue({
      zoneId: 'zone-1',
      fromLabel: 'snap-1',
      toLabel: 'live',
      added: [
        {
          recordKey: 'A|old-zone.example.com',
          name: 'old-zone.example.com',
          type: 'A',
          after: {
            id: 'r-old',
            name: 'old-zone.example.com',
            type: 'A',
            content: '203.0.113.55',
            ttl: 1,
            proxied: false,
            proxiable: true,
          },
          changes: [],
        },
      ],
      removed: [],
      modified: [],
      zoneStateDiff: { sslModeBefore: 'strict', sslModeAfter: 'strict' },
    })

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const { rerender } = render(
      <QueryClientProvider client={qc}>
        <CloudflareSnapshotsDrawer open zoneId="zone-1" zoneName="example.com" onClose={() => {}} />
      </QueryClientProvider>
    )

    await waitFor(() => {
      expect(screen.getByRole('button', { name: 'Compare with Live' })).toBeInTheDocument()
    })

    // Populate diff state in zone-1
    fireEvent.click(screen.getByRole('button', { name: 'Compare with Live' }))
    await waitFor(() => {
      expect(screen.getByText(/old-zone\.example\.com/)).toBeInTheDocument()
    })

    // Switch to zone-2 -> stale diff must be cleared
    vi.mocked(cloudflareApi.fetchCloudflareSnapshots).mockResolvedValueOnce([])
    rerender(
      <QueryClientProvider client={qc}>
        <CloudflareSnapshotsDrawer open zoneId="zone-2" zoneName="other.example.org" onClose={() => {}} />
      </QueryClientProvider>
    )
    await waitFor(() => {
      expect(screen.getByText(/other\.example\.org/)).toBeInTheDocument()
    })
    expect(screen.queryByText(/old-zone\.example\.com/)).not.toBeInTheDocument()

    // Load restore preview & close/reopen -> stale preview must be cleared
    vi.mocked(cloudflareApi.fetchCloudflareSnapshots).mockResolvedValue([
      {
        id: 'snap-2',
        zoneId: 'zone-2',
        trigger: 'manual',
        capturedAt: '2026-12-26T11:00:00Z',
        recordCount: 1,
        contentHash: 'fedcba0987654321',
        sslMode: 'full',
      },
    ])
    rerender(
      <QueryClientProvider client={qc}>
        <CloudflareSnapshotsDrawer open={false} zoneId="zone-2" zoneName="other.example.org" onClose={() => {}} />
      </QueryClientProvider>
    )
    rerender(
      <QueryClientProvider client={qc}>
        <CloudflareSnapshotsDrawer open zoneId="zone-2" zoneName="other.example.org" onClose={() => {}} />
      </QueryClientProvider>
    )
    await waitFor(() => {
      expect(screen.getByRole('button', { name: /Preview Restore/i })).toBeInTheDocument()
    })
    fireEvent.click(screen.getByRole('button', { name: /Preview Restore/i }))
    await waitFor(() => {
      expect(screen.getByText(/Restore Preview/i)).toBeInTheDocument()
    })

    rerender(
      <QueryClientProvider client={qc}>
        <CloudflareSnapshotsDrawer open={false} zoneId="zone-2" zoneName="other.example.org" onClose={() => {}} />
      </QueryClientProvider>
    )
    rerender(
      <QueryClientProvider client={qc}>
        <CloudflareSnapshotsDrawer open zoneId="zone-2" zoneName="other.example.org" onClose={() => {}} />
      </QueryClientProvider>
    )
    await waitFor(() => {
      expect(screen.queryByText(/Restore Preview/i)).not.toBeInTheDocument()
    })
  })
})
