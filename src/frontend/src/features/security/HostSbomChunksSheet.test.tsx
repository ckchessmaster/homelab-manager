import { render, screen, fireEvent, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AuthContext } from '../auth/AuthContext'
import type { AuthState } from '../auth/AuthTypes'
import { HostSbomChunksSheet } from './HostSbomChunksSheet'
import * as securityApi from '../../api/security'
import type { HostSbomStatusDto, HostSbomChunksResponse } from '../../api/security'

vi.mock('../../api/security', async () => {
  const actual = await vi.importActual<typeof import('../../api/security')>('../../api/security')
  return {
    ...actual,
    fetchHostSbomChunks: vi.fn(),
    collectHostSbom: vi.fn(),
  }
})

function createMockAuth(roles: AuthState['roles'] = ['Admin']): AuthState {
  return {
    authMode: 'oidc',
    isAuthenticated: true,
    isLoading: false,
    isBypass: true,
    user: {
      id: 'user-1',
      name: 'Test Admin',
      email: 'admin@example.com',
      roles,
    },
    token: 'jwt-token',
    roles,
    activeRole: roles[0] ?? 'Viewer',
    login: vi.fn(),
    logout: vi.fn(),
    hasRole: (role) => roles.includes(role) || roles.includes('Admin'),
    isAdmin: roles.includes('Admin'),
    isOperator: roles.includes('Admin') || roles.includes('Operator'),
    isViewer: true,
  }
}

function renderSheet(roles: AuthState['roles'] = ['Admin']) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  })
  return render(
    <QueryClientProvider client={queryClient}>
      <AuthContext.Provider value={createMockAuth(roles)}>
        <HostSbomChunksSheet host={HOST} onClose={vi.fn()} />
      </AuthContext.Provider>
    </QueryClientProvider>
  )
}

const HOST: HostSbomStatusDto = {
  hostId: 'host-1',
  hostname: 'kube-host-01',
  friendlyName: 'kube-host-01',
  sbomScanEnabled: true,
  syftVersion: '1.58.0',
  hasSbom: true,
  packageCount: 812,
  compressedBytes: 204800,
  uncompressedBytes: 1048576,
  uploadedAt: new Date().toISOString(),
  lastScannedAt: new Date().toISOString(),
  sha256: 'abc',
  lastCollectStatus: 'Succeeded',
  lastCollectError: null,
}

const CHUNKS_RESPONSE: HostSbomChunksResponse = {
  hostId: 'host-1',
  hostname: 'kube-host-01',
  runId: 'run-9',
  overallStatus: 'Partial',
  chunksCompleted: 1,
  chunksFailed: 1,
  chunksTotal: 2,
  defenderTempExclusionStatus: 'Absent',
  chunks: [
    {
      chunkId: 'chunk-1',
      rootPath: '/',
      status: 'Completed',
      startedAt: new Date(Date.now() - 120_000).toISOString(),
      completedAt: new Date().toISOString(),
      durationMs: 65000,
      compressedBytes: 204800,
      uncompressedBytes: 1048576,
      componentCount: 812,
      skippedPathsCount: 3,
      warningCount: 1,
      sampleWarnings: ['skipped symlink loop in /tmp'],
      errorSummary: null,
      syftVersion: '1.58.0',
    },
    {
      chunkId: 'chunk-2',
      rootPath: '/var',
      status: 'TimedOut',
      startedAt: new Date(Date.now() - 900_000).toISOString(),
      completedAt: null,
      durationMs: 900000,
      compressedBytes: 0,
      uncompressedBytes: 0,
      componentCount: 0,
      skippedPathsCount: 0,
      warningCount: 0,
      // The backend returns sampleWarnings: null when the chunk has no
      // warnings (SampleWarningsJson null/empty) — must not crash rendering.
      sampleWarnings: null,
      errorSummary: 'syft exceeded the per-chunk timeout',
      syftVersion: '1.58.0',
    },
  ],
}

describe('HostSbomChunksSheet', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.mocked(securityApi.fetchHostSbomChunks).mockResolvedValue(CHUNKS_RESPONSE)
    vi.mocked(securityApi.collectHostSbom).mockResolvedValue({
      dispatched: true,
      message: 'Chunk retry dispatched.',
    })
  })

  it('requests the chunk rollup for the host and renders the summary badges', async () => {
    renderSheet()

    await waitFor(() => expect(securityApi.fetchHostSbomChunks).toHaveBeenCalledWith('host-1', undefined))

    expect(await screen.findByTestId('sbom-chunks-overall-status')).toHaveTextContent('Partial')
    expect(screen.getByTestId('sbom-chunks-rollup')).toHaveTextContent('1 completed · 1 failed · 2 total')
    // Defender temp-dir exclusion is a read-only diagnostic badge.
    expect(screen.getByTestId('sbom-chunks-defender-badge')).toHaveTextContent(
      'Defender exclusion absent'
    )
  })

  it('renders the per-chunk desktop table with status pills and metrics', async () => {
    renderSheet()

    const rows = await screen.findAllByTestId('sbom-chunk-row')
    expect(rows).toHaveLength(2)

    expect(within(rows[0]).getByTestId('sbom-chunk-status-chunk-1')).toHaveTextContent('Completed')
    // 65000 ms renders as '1m 5s'.
    expect(within(rows[0]).getByText('1m 5s')).toBeInTheDocument()
    expect(within(rows[0]).getByText('200.0 KB')).toBeInTheDocument()
    expect(within(rows[0]).getByText('812')).toBeInTheDocument()
    expect(within(rows[0]).getByText('3')).toBeInTheDocument()

    expect(within(rows[1]).getByTestId('sbom-chunk-status-chunk-2')).toHaveTextContent('TimedOut')
  })

  it('expands sample warnings and the error summary on demand', async () => {
    renderSheet()

    const rows = await screen.findAllByTestId('sbom-chunk-row')

    // chunk-1: sample warning only.
    fireEvent.click(within(rows[0]).getByTestId('sbom-chunk-warnings-toggle-chunk-1'))
    expect(screen.getByTestId('sbom-chunk-warnings-chunk-1')).toHaveTextContent(
      'skipped symlink loop in /tmp'
    )

    // chunk-2: error summary (expanding it collapses chunk-1 — one at a time).
    fireEvent.click(within(rows[1]).getByTestId('sbom-chunk-warnings-toggle-chunk-2'))
    expect(screen.getByTestId('sbom-chunk-error-chunk-2')).toHaveTextContent(
      'syft exceeded the per-chunk timeout'
    )
    expect(screen.queryByTestId('sbom-chunk-warnings-chunk-1')).not.toBeInTheDocument()

    // Toggling the same chunk again collapses it.
    fireEvent.click(within(rows[1]).getByTestId('sbom-chunk-warnings-toggle-chunk-2'))
    expect(screen.queryByTestId('sbom-chunk-error-chunk-2')).not.toBeInTheDocument()
  })

  it('retries a single chunk via POST collect with { chunkIds, roots }', async () => {
    renderSheet()

    const rows = await screen.findAllByTestId('sbom-chunk-row')
    fireEvent.click(within(rows[1]).getByTestId('retry-chunk-chunk-2'))

    await waitFor(() =>
      expect(securityApi.collectHostSbom).toHaveBeenCalledWith('host-1', {
        chunkIds: ['chunk-2'],
        roots: ['/var'],
      })
    )
    expect(await screen.findByTestId('sbom-chunks-notice')).toHaveTextContent('Chunk retry dispatched.')
  })

  it('hides the per-chunk retry action for Viewer role', async () => {
    renderSheet(['Viewer'])

    await screen.findAllByTestId('sbom-chunk-row')
    expect(screen.queryByTestId('retry-chunk-chunk-1')).not.toBeInTheDocument()
    expect(screen.queryByTestId('retry-chunk-chunk-2')).not.toBeInTheDocument()
    // Read-only diagnostics stay visible.
    expect(screen.getByTestId('sbom-chunks-defender-badge')).toBeInTheDocument()
  })

  it('renders a clean chunk with sampleWarnings: null without crashing', async () => {
    vi.mocked(securityApi.fetchHostSbomChunks).mockResolvedValue({
      ...CHUNKS_RESPONSE,
      chunks: [
        {
          chunkId: 'chunk-clean',
          rootPath: '/opt',
          status: 'Completed',
          startedAt: new Date(Date.now() - 60_000).toISOString(),
          completedAt: new Date().toISOString(),
          durationMs: 42000,
          compressedBytes: 1024,
          uncompressedBytes: 4096,
          componentCount: 12,
          skippedPathsCount: 0,
          warningCount: 0,
          sampleWarnings: null,
          errorSummary: null,
          syftVersion: '1.58.0',
        },
      ],
    })

    renderSheet()

    const rows = await screen.findAllByTestId('sbom-chunk-row')
    expect(rows).toHaveLength(1)
    expect(within(rows[0]).getByTestId('sbom-chunk-status-chunk-clean')).toHaveTextContent('Completed')
    // Clean chunk: no warnings toggle is offered (hidden empty state).
    expect(
      within(rows[0]).queryByTestId('sbom-chunk-warnings-toggle-chunk-clean')
    ).not.toBeInTheDocument()
  })

  it('renders the empty state when no run is recorded', async () => {
    vi.mocked(securityApi.fetchHostSbomChunks).mockResolvedValue({
      ...CHUNKS_RESPONSE,
      chunks: [],
      overallStatus: null,
      chunksCompleted: 0,
      chunksFailed: 0,
      chunksTotal: 0,
      defenderTempExclusionStatus: null,
    })

    renderSheet()

    expect(
      await screen.findByText(/No chunked collection run recorded for this host yet/i)
    ).toBeInTheDocument()
    expect(screen.queryByTestId('sbom-chunks-defender-badge')).not.toBeInTheDocument()
  })
})